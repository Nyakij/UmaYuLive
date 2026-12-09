using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

/// <summary>
/// Plan 1 Phase 6 shadow layer. Two things, both data-driven and both measured against the
/// installed copy:
///
/// <list type="bullet">
/// <item><b>Sun-projected silhouette shadows.</b> A copy of every body renderer (same mesh, same
/// bones) and of the start gate is drawn through <c>UmaYu/RaceProjectedShadow</c>, which marches each
/// vertex along the scene's directional light onto the ground plane that object stands on and draws
/// the result as a soft dark tint. The shadow follows the real animated pose, is sun-aligned by
/// construction, stays crisp at every lens distance and never touches the track's baked
/// lightmap.</item>
/// <item><b>Contact shadows.</b> One generated radial patch under each runner's feet, scaled to the
/// body footprint, so she reads as standing on the track even through a straight-on lens where the
/// silhouette is thin.</item>
/// </list>
///
/// A shadow-map caster was probed first and rejected on measurement, not preference: the installed
/// body shaders (`Gallop/3D/Chara/Toon*`) and the gate prop shaders carry no `ShadowCaster` pass
/// (<see cref="Summary.CharactersCasting"/> reports the count, 0 on this install), and the course
/// ground shaders never sample URP's shadow map, so a shadow map has neither a caster nor a
/// receiver. A pass cannot be added to a bundled shader at runtime; the projected path needs
/// neither half.
///
/// Nothing here is keyed on a course, track or character id: the sun comes from the scene's
/// directional light, the plane from the runner's own drawn position, and the silhouettes from the
/// body meshes that were loaded for the race.
/// </summary>
public sealed class UmaYuRaceShadows
{
    public const string ProjectedShaderName = "UmaYu/RaceProjectedShadow";
    public const string ContactShaderName = "UmaYu/RaceContactShadow";

    private const string ProjectedShaderResource = "Shaders/UmaYuRaceProjectedShadow";
    private const string ContactShaderResource = "Shaders/UmaYuRaceContactShadow";

    /// <summary>Silhouette tint, strength and the distance at which it fades out.</summary>
    private static readonly Color ProjectedColor = new Color(0.16f, 0.16f, 0.24f, 0.42f);
    private const float ProjectedFadeMetres = 200f;

    /// <summary>Height of the projected patch above the ground plane, in metres.</summary>
    private const float ProjectedLiftMetres = 0.015f;

    /// <summary>
    /// Proxy meshes below this vertex count are skipped: a ribbon or a shoe adds skinning cost to
    /// every character without changing the silhouette that reaches the ground. Measured on an
    /// 18-uma field: 448 body renderers before the filter, while the body/face/hair/skirt meshes
    /// carry the shape that lands on the track.
    /// </summary>
    private const int MinProjectedVertices = 240;

    /// <summary>
    /// Contact patch size: the body footprint and the sun-stretched length, in metres. The gate row
    /// stands 0.625 m apart, so a wider patch turned the whole field into one dark strip; at this
    /// width each pair overlaps only at its soft rim.
    /// </summary>
    private const float ContactWidthMetres = 0.55f;
    private const float ContactLengthMetres = 1.45f;
    private const float ContactLengthOffset = 0.28f;

    /// <summary>Lift above the track surface so the patch never z-fights the ground, in metres.</summary>
    private const float ContactLiftMetres = 0.035f;

    /// <summary>How far a runner must climb before her projected plane is rewritten, in metres.</summary>
    private const float PlaneUpdateMetres = 0.02f;

    private static readonly Color ContactColor = new Color(0.12f, 0.12f, 0.19f, 0.36f);
    private const float ContactFadeMetres = 220f;

    /// <summary>Resolution and falloff of the generated radial coverage texture.</summary>
    private const int ContactTextureSize = 64;
    private const float ContactTextureFalloff = 1.8f;

    /// <summary>Shader pass tag read to tell whether a body material can cast a real-time shadow.</summary>
    private static readonly ShaderTagId LightModeTag = new ShaderTagId("LightMode");

    private static readonly int ColorId = Shader.PropertyToID("_Color");
    private static readonly int FadeDistanceId = Shader.PropertyToID("_FadeDistance");
    private static readonly int PlaneHeightId = Shader.PropertyToID("_PlaneHeightWS");
    private static readonly int LightDirectionId = Shader.PropertyToID("_LightDirectionWS");
    private static readonly int LiftMetresId = Shader.PropertyToID("_LiftMetres");

    /// <summary>What the shadow layer resolved for the current race world.</summary>
    public sealed class Summary
    {
        /// <summary>Runners that received a contact patch.</summary>
        public int ContactShadows;

        /// <summary>Projected silhouette renderers drawn for the field and the props.</summary>
        public int ProjectedShadows;

        /// <summary>Sources (runners plus static props) that needed a projected silhouette.</summary>
        public int ProjectedSources;

        /// <summary>Loaded bodies whose own material carries a `ShadowCaster` pass (0 on this install).</summary>
        public int CharactersCasting;

        /// <summary>Character renderers switched to real-time shadow casting.</summary>
        public int CastingRenderers;

        /// <summary>Shaders or data the layer could not resolve, if any.</summary>
        public string Reason;

        public bool Ready => ContactShadows > 0 && ProjectedShadows > 0 && Reason == null;
    }

    private sealed class ProxyEntry
    {
        public Renderer Renderer;
        public MaterialPropertyBlock Block;
    }

    private sealed class Contact
    {
        public int Slot;
        public MeshRenderer Renderer;
        public int Frame;
        public readonly List<ProxyEntry> Proxies = new List<ProxyEntry>();
        /// <summary>Ground height the silhouette is projected onto, or NaN before the first pose.</summary>
        public float Plane = float.NaN;
    }

    private readonly List<Contact> _contacts = new List<Contact>();
    private readonly List<ProxyEntry> _bodyProxies = new List<ProxyEntry>();
    private readonly List<ProxyEntry> _staticProxies = new List<ProxyEntry>();
    private readonly List<Material> _materials = new List<Material>();
    private GameObject _root;
    private Material _projectedMaterial;
    private Material _contactMaterial;
    private Texture2D _contactTexture;
    private Mesh _contactMesh;
    private Vector3 _sunFlat = Vector3.forward;
    private Vector3 _sunDirection = new Vector3(0f, -1f, 0f);
    private Summary _summary = new Summary();

    /// <summary>Counts and reason of the last <see cref="Build"/> / attach pass.</summary>
    public Summary LastBuilt => _summary;

    /// <summary>Distance at which a shadow fades out; reported so the harness can relate it to the lenses.</summary>
    public float FadeMetres => ProjectedFadeMetres;

    /// <summary>The sun direction the silhouettes are projected along (world space, pointing down).</summary>
    public Vector3 SunDirection => _sunDirection;

    /// <summary>The horizontal part of the sun direction, the axis the contact patches stretch along.</summary>
    public Vector3 SunGroundDirection => _sunFlat;

    /// <summary>Contact patches the last field pose drew (a zero means the field never posed them).</summary>
    public int PatchesEnabled
    {
        get
        {
            int enabled = 0;
            for (int index = 0; index < _contacts.Count; index++)
            {
                if (_contacts[index].Renderer != null && _contacts[index].Renderer.enabled) enabled++;
            }
            return enabled;
        }
    }

    /// <summary>World height of the first contact patch, or NaN before the field is posed.</summary>
    public float PatchHeight
    {
        get
        {
            for (int index = 0; index < _contacts.Count; index++)
            {
                if (_contacts[index].Renderer != null) return _contacts[index].Renderer.transform.position.y;
            }
            return float.NaN;
        }
    }

    /// <summary>
    /// Builds the projected material and the contact resources for the current world. The sun
    /// direction is read from the scene's directional light, so no course, time-of-day or weather
    /// value is hard-coded here.
    /// </summary>
    public void Build(GameObject root, Light sun)
    {
        Close();
        _root = root;
        _summary = new Summary();

        _sunDirection = sun != null
            ? sun.transform.forward.normalized
            : new Vector3(0.5f, -0.8f, 0.3f).normalized;
        if (_sunDirection.y > -0.05f)
        {
            // A sun at or below the horizon cannot project a readable silhouette; clamping just short
            // of horizontal keeps the shadow finite instead of smearing it to infinity.
            _sunDirection = new Vector3(_sunDirection.x, -0.05f, _sunDirection.z).normalized;
        }
        _sunFlat = Vector3.ProjectOnPlane(_sunDirection, Vector3.up);
        if (_sunFlat.sqrMagnitude < 0.0001f) _sunFlat = Vector3.forward;
        _sunFlat.Normalize();

        Shader projectedShader = ResolveShader(ProjectedShaderResource, ProjectedShaderName);
        Shader contactShader = ResolveShader(ContactShaderResource, ContactShaderName);
        if (projectedShader == null || contactShader == null)
        {
            _summary.Reason = "shadow shader missing (projected=" + (projectedShader != null)
                + ", contact=" + (contactShader != null) + ")";
            return;
        }

        _projectedMaterial = new Material(projectedShader) { name = "race_projected_shadow" };
        _projectedMaterial.SetColor(ColorId, ProjectedColor);
        _projectedMaterial.SetFloat(FadeDistanceId, ProjectedFadeMetres);
        _projectedMaterial.SetFloat(LiftMetresId, ProjectedLiftMetres);
        _projectedMaterial.SetVector(LightDirectionId, _sunDirection);
        _materials.Add(_projectedMaterial);

        _contactMaterial = new Material(contactShader) { name = "race_contact_shadow" };
        _contactMaterial.SetColor(ColorId, ContactColor);
        _contactMaterial.SetFloat(FadeDistanceId, ContactFadeMetres);
        _contactTexture = BuildContactTexture();
        _contactMaterial.SetTexture("_MainTex", _contactTexture);
        _materials.Add(_contactMaterial);
        _contactMesh = BuildContactMesh();

        Log("shadows: sun " + _sunDirection.ToString("F2") + ", ground axis " + _sunFlat.ToString("F2"));
    }

    /// <summary>Radial coverage gradient for the contact patch: dense at the centre, airy at the rim.</summary>
    private static Texture2D BuildContactTexture()
    {
        var texture = new Texture2D(ContactTextureSize, ContactTextureSize, TextureFormat.RGBA32, false)
        {
            name = "race_contact_gradient",
            wrapMode = TextureWrapMode.Clamp,
            filterMode = FilterMode.Bilinear
        };
        var pixels = new Color32[ContactTextureSize * ContactTextureSize];
        float centre = (ContactTextureSize - 1) * 0.5f;
        for (int y = 0; y < ContactTextureSize; y++)
        {
            for (int x = 0; x < ContactTextureSize; x++)
            {
                float dx = (x - centre) / centre;
                float dy = (y - centre) / centre;
                float radius = Mathf.Sqrt(dx * dx + dy * dy);
                float coverage = Mathf.Pow(Mathf.Clamp01(1f - radius), ContactTextureFalloff);
                pixels[y * ContactTextureSize + x] = new Color32(255, 255, 255,
                    (byte)(Mathf.Clamp01(coverage) * 255f));
            }
        }
        texture.SetPixels32(pixels);
        texture.Apply(false, false);
        return texture;
    }

    /// <summary>Unit quad lying in the local XZ plane with its UVs spanning 0..1.</summary>
    private static Mesh BuildContactMesh()
    {
        var mesh = new Mesh { name = "race_contact_quad" };
        mesh.SetVertices(new List<Vector3>
        {
            new Vector3(-0.5f, 0f, -0.5f),
            new Vector3(0.5f, 0f, -0.5f),
            new Vector3(0.5f, 0f, 0.5f),
            new Vector3(-0.5f, 0f, 0.5f)
        });
        mesh.SetUVs(0, new List<Vector2>
        {
            new Vector2(0f, 0f),
            new Vector2(1f, 0f),
            new Vector2(1f, 1f),
            new Vector2(0f, 1f)
        });
        mesh.SetNormals(new List<Vector3> { Vector3.up, Vector3.up, Vector3.up, Vector3.up });
        mesh.SetTriangles(new[] { 0, 2, 1, 0, 3, 2 }, 0);
        mesh.RecalculateBounds();
        return mesh;
    }

    /// <summary>
    /// Gives one slot its contact patch and its projected silhouette, and switches the body to
    /// real-time casting when its own material carries a `ShadowCaster` pass. Called once per loaded
    /// character.
    /// </summary>
    public void AttachContact(int slot, GameObject character)
    {
        if (character == null || _root == null || _contactMaterial == null) return;
        if (FindContact(slot) != null) return;

        var patch = new GameObject("contact_shadow_" + slot.ToString("D2"));
        patch.transform.SetParent(_root.transform, false);
        patch.AddComponent<MeshFilter>().sharedMesh = _contactMesh;
        var renderer = patch.AddComponent<MeshRenderer>();
        renderer.sharedMaterial = _contactMaterial;
        renderer.shadowCastingMode = ShadowCastingMode.Off;
        renderer.receiveShadows = false;
        renderer.lightProbeUsage = LightProbeUsage.Off;
        renderer.reflectionProbeUsage = ReflectionProbeUsage.Off;
        renderer.motionVectorGenerationMode = MotionVectorGenerationMode.ForceNoMotion;
        renderer.enabled = false;

        var contact = new Contact { Slot = slot, Renderer = renderer, Frame = -1 };
        _contacts.Add(contact);
        _summary.ContactShadows = _contacts.Count;

        // A body whose own shader ships a `ShadowCaster` pass casts for free. The measured install
        // ships none, so the projected silhouette is what actually reaches the track.
        if (!EnableCasting(character))
        {
            AttachProjected(character, contact.Proxies, character.transform.position.y);
            if (contact.Proxies.Count > 0) _summary.ProjectedSources++;
            _summary.ProjectedShadows += contact.Proxies.Count;
        }
    }

    /// <summary>
    /// Gives a static prop (the start gate) the same treatment: if none of its materials can cast,
    /// its silhouette is projected onto the ground at its own base.
    /// </summary>
    public void AttachCaster(GameObject source)
    {
        if (source == null || _projectedMaterial == null) return;
        foreach (Renderer renderer in source.GetComponentsInChildren<Renderer>(true))
        {
            if (renderer != null && HasShadowCaster(renderer)) return;
        }

        var entries = new List<ProxyEntry>();
        AttachProjected(source, entries, source.transform.position.y);
        _staticProxies.AddRange(entries);
        if (entries.Count == 0) return;
        _summary.ProjectedSources++;
        _summary.ProjectedShadows += entries.Count;
    }

    /// <summary>
    /// Draws a projected silhouette of every renderer of <paramref name="source"/>. A skinned proxy
    /// shares the source's mesh, bones and bind pose, so it deforms with the same animation without
    /// touching the loaded body; a static proxy shares the mesh and transform. The ground height
    /// reaches the shader through a property block, so several runners on different elevations each
    /// keep their own plane with one shared material.
    /// </summary>
    private void AttachProjected(GameObject source, List<ProxyEntry> registry, float planeHeight)
    {
        foreach (Renderer renderer in source.GetComponentsInChildren<Renderer>(true))
        {
            if (renderer == null || !renderer.enabled) continue;
            if (renderer is ParticleSystemRenderer || renderer is TrailRenderer
                || renderer is LineRenderer)
            {
                continue;
            }

            Mesh mesh = renderer is SkinnedMeshRenderer skinnedSource
                ? skinnedSource.sharedMesh
                : (renderer.GetComponent<MeshFilter>() != null
                    ? renderer.GetComponent<MeshFilter>().sharedMesh
                    : null);
            if (mesh == null || mesh.vertexCount < MinProjectedVertices) continue;

            var proxy = new GameObject(renderer.gameObject.name + "_shadow");
            proxy.transform.SetParent(renderer.transform.parent, false);
            proxy.transform.localPosition = renderer.transform.localPosition;
            proxy.transform.localRotation = renderer.transform.localRotation;
            proxy.transform.localScale = renderer.transform.localScale;
            proxy.layer = renderer.gameObject.layer;

            Renderer copy;
            if (renderer is SkinnedMeshRenderer skinned)
            {
                var skin = proxy.AddComponent<SkinnedMeshRenderer>();
                skin.sharedMesh = skinned.sharedMesh;
                skin.bones = skinned.bones;
                skin.rootBone = skinned.rootBone;
                skin.localBounds = skinned.localBounds;
                skin.updateWhenOffscreen = true;
                copy = skin;
            }
            else
            {
                proxy.AddComponent<MeshFilter>().sharedMesh = mesh;
                copy = proxy.AddComponent<MeshRenderer>();
            }

            copy.sharedMaterial = _projectedMaterial;
            copy.shadowCastingMode = ShadowCastingMode.Off;
            copy.receiveShadows = false;
            copy.lightProbeUsage = LightProbeUsage.Off;
            copy.reflectionProbeUsage = ReflectionProbeUsage.Off;
            copy.motionVectorGenerationMode = MotionVectorGenerationMode.ForceNoMotion;

            var block = new MaterialPropertyBlock();
            block.SetFloat(PlaneHeightId, planeHeight + ProjectedLiftMetres);
            copy.SetPropertyBlock(block);
            registry.Add(new ProxyEntry { Renderer = copy, Block = block });
        }
    }

    /// <summary>
    /// Switches every renderer of the body that can cast to real-time shadow casting. A body whose
    /// material has no `ShadowCaster` pass cannot cast whatever this flag says, so it is left alone
    /// and counted as non-casting instead of silently producing an empty shadow map.
    /// </summary>
    private bool EnableCasting(GameObject character)
    {
        bool casts = false;
        foreach (Renderer renderer in character.GetComponentsInChildren<Renderer>(true))
        {
            if (renderer == null) continue;
            if (!HasShadowCaster(renderer)) continue;
            if (renderer.shadowCastingMode == ShadowCastingMode.Off)
            {
                renderer.shadowCastingMode = ShadowCastingMode.On;
                _summary.CastingRenderers++;
            }
            casts = true;
        }
        if (casts) _summary.CharactersCasting++;
        return casts;
    }

    /// <summary>True when any material slot of the renderer declares a `ShadowCaster` pass.</summary>
    private static bool HasShadowCaster(Renderer renderer)
    {
        Material[] materials = renderer.sharedMaterials;
        for (int index = 0; index < materials.Length; index++)
        {
            Material material = materials[index];
            if (material == null || material.shader == null) continue;
            Shader shader = material.shader;
            int passes = shader.passCount;
            for (int pass = 0; pass < passes; pass++)
            {
                if (shader.FindPassTagValue(pass, LightModeTag).name == "ShadowCaster")
                {
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>
    /// Places the slot's contact patch on the track surface under the drawn runner, rotated onto the
    /// sun's horizontal direction, and re-projects her silhouette onto the plane she now stands on.
    /// A slot whose runner was not posed this frame stays hidden (see <see cref="EndFrame"/>).
    /// </summary>
    public void UpdateContact(int slot, Vector3 groundPoint)
    {
        Contact contact = FindContact(slot);
        if (contact == null) return;

        Vector3 centre = groundPoint + Vector3.up * ContactLiftMetres
            + _sunFlat * (ContactLengthMetres * ContactLengthOffset);
        Quaternion rotation = Quaternion.LookRotation(_sunFlat, Vector3.up);
        contact.Renderer.transform.SetPositionAndRotation(centre, rotation);
        contact.Renderer.transform.localScale =
            new Vector3(ContactWidthMetres, 1f, ContactLengthMetres);
        contact.Renderer.enabled = true;
        contact.Frame = Time.frameCount;

        float plane = groundPoint.y + ProjectedLiftMetres;
        if (contact.Proxies.Count == 0) return;
        if (!float.IsNaN(contact.Plane) && Mathf.Abs(plane - contact.Plane) < PlaneUpdateMetres) return;
        contact.Plane = plane;
        for (int index = 0; index < contact.Proxies.Count; index++)
        {
            ProxyEntry entry = contact.Proxies[index];
            if (entry.Renderer == null) continue;
            entry.Block.SetFloat(PlaneHeightId, plane);
            entry.Renderer.SetPropertyBlock(entry.Block);
        }
    }

    /// <summary>Hides every patch that no runner claimed this frame (a paused or skipped slot).</summary>
    public void EndFrame()
    {
        int frame = Time.frameCount;
        for (int index = 0; index < _contacts.Count; index++)
        {
            Contact contact = _contacts[index];
            if (contact.Frame == frame || contact.Renderer == null) continue;
            contact.Renderer.enabled = false;
        }
    }

    /// <summary>Drops the contact patches and silhouettes of a field that is being rebuilt.</summary>
    public void DetachContacts()
    {
        for (int index = 0; index < _contacts.Count; index++)
        {
            if (_contacts[index].Renderer != null)
            {
                UnityEngine.Object.Destroy(_contacts[index].Renderer.gameObject);
            }
        }
        _contacts.Clear();
        DestroyProxies(_bodyProxies);
        _summary.ContactShadows = 0;
        _summary.ProjectedShadows = 0;
        _summary.ProjectedSources = 0;
        _summary.CharactersCasting = 0;
        _summary.CastingRenderers = 0;
    }

    private static void DestroyProxies(List<ProxyEntry> registry)
    {
        for (int index = 0; index < registry.Count; index++)
        {
            Renderer renderer = registry[index].Renderer;
            if (renderer != null) UnityEngine.Object.Destroy(renderer.gameObject);
        }
        registry.Clear();
    }

    private Contact FindContact(int slot)
    {
        for (int index = 0; index < _contacts.Count; index++)
        {
            if (_contacts[index].Slot == slot) return _contacts[index];
        }
        return null;
    }

    private static Shader ResolveShader(string resource, string shaderName)
    {
        Shader shader = Resources.Load<Shader>(resource);
        if (shader == null) shader = Shader.Find(shaderName);
        return shader;
    }

    /// <summary>Destroys every silhouette, patch, material and generated texture.</summary>
    public void Close()
    {
        DetachContacts();
        DestroyProxies(_staticProxies);

        for (int index = 0; index < _materials.Count; index++)
        {
            if (_materials[index] != null) UnityEngine.Object.Destroy(_materials[index]);
        }
        _materials.Clear();
        _projectedMaterial = null;
        _contactMaterial = null;

        if (_contactTexture != null)
        {
            UnityEngine.Object.Destroy(_contactTexture);
            _contactTexture = null;
        }
        if (_contactMesh != null)
        {
            UnityEngine.Object.Destroy(_contactMesh);
            _contactMesh = null;
        }
        _root = null;
        _summary = new Summary();
    }

    /// <summary>Writes one shadow line to the bridge log that release builds keep.</summary>
    private static void Log(string message)
    {
        UmaYuIpcServer server = UmaYuIpcServer.Instance;
        if (server != null) server.Log("[race] " + message);
        else Debug.Log("[race] " + message);
    }
}
