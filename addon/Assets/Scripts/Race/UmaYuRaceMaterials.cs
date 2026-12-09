using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Restores the authored race-course appearance on top of the instantiated environment prefab
/// (Plan 1 Phase 3B-2, extended in Phase 5). The prefab ships geometry and lightmap layers only;
/// the surface albedo lives in the separate `tex_env_race{track}_0000_{resource}_*` bundles and
/// the prefab's own materials leave `_MainTex`/`_SubTex` empty, which is why the course rendered
/// flat white.
///
/// Course material and LOD rules: the `lm00`/`lm01` materials are complementary spatial halves and are kept, the
/// `_H` renderers are depth-pass duplicates and are disabled, the `_far` LOD chunks are disabled
/// at build and exchanged by camera distance with hysteresis, and each surface material receives
/// the albedo bundle that matches its name. A surface whose albedo for the requested season is not
/// installed falls back to the same surface of the same track for another season (measured: the
/// only gap on the audited courses is the winter `412` dirt set, while `112_dirt00` is present).
/// Every material is cloned before it is edited and every clone is destroyed on teardown, so
/// bundle assets are never mutated and nothing leaks between races.
///
/// Lighting: the background shaders (`Gallop/3D/Bg/LightmapColorFog` and friends) declare nine
/// properties and read Unity's built-in fog uniforms, not the `_Global_FogColor` /
/// `_Global_LightmapColor` set the Live 3D rig uses. The measured consequence is that a lightmap-only
/// material with no bound `_LightTex` samples an unbound atlas and washes out, so this layer binds a
/// neutral white lightmap to exactly those materials — never to a material that already carries its
/// own `_MainTex`, since that would multiply an authored albedo by a flat atlas and is what painted
/// the Ooi pond plates white. The whole-course scenery families are the exception: a neutral atlas
/// does not light them at all and the overlay renders solid black, so those slots are drawn
/// albedo-only (measured in the Phase 5 Ooi probe; see <see cref="ApplyScenery"/>).
/// </summary>
public sealed class UmaYuRaceMaterials
{
    private const float LodSwitchMetres = 420f;
    private const float LodHysteresisMetres = 40f;

    /// <summary>
    /// Anisotropic level written onto every course and scenery texture, reported as
    /// `graphics.aniso_level`. The race lenses graze the turf at 1.6-2.0 m height over 40-150 m of
    /// track, which is the worst case for mip selection: at the isotropic level the lanes and rail
    /// lines smear into a blurry band. URP only honours the level when
    /// `QualitySettings.anisotropicFiltering` is `ForceEnable` (set by the race graphics pass), so
    /// both halves are required.
    /// </summary>
    public const int TextureAnisoLevel = 8;

    /// <summary>Season digits probed in `race_env_define`; the requested season is tried first.</summary>
    private static readonly int[] SeasonOrder = { 1, 2, 3, 4, 5 };

    /// <summary>
    /// Neutral lightmap bound to a surface that declares `_LightTex` but ships none. A flat white
    /// texture leaves the authored `_MainTex` albedo and `_MulColor0` unscaled, which is what the
    /// shader would do with a fully lit lightmap atlas; it is a fallback for missing data, not a
    /// colour choice.
    /// </summary>
    private Texture2D _neutralLightTex;

    /// <summary>Per-class renderer counts and the assets this layer could not resolve.</summary>
    public sealed class Summary
    {
        public int NearLod;
        public int FarLod;
        public int LightmapSurface;
        public int BaseMaterials;
        public int DepthPass;
        public int Unchanged;
        public int Bound;
        public int FallbackAlbedo;
        public int NeutralLightmap;
        public int Unmaterialised;
        public int OverlaySkipped;

        /// <summary>Overlays drawn with their authored texture and no lightmap term.</summary>
        public int OverlayUnlit;

        /// <summary>Baked shadow decals that would draw as opaque black plates and are not drawn.</summary>
        public int ShadowDecals;
        /// <summary>Material slots drawn with the albedo-only shader because they cannot sample
        /// the lightmap they declare (missing `uv2`, missing atlas, or a scenery family that
        /// ships no atlas at all).</summary>
        public int FarUnshaded;
        public readonly List<string> Missing = new List<string>();

        /// <summary>Short one-line form used by `evt:race_progress`.</summary>
        public string Describe()
        {
            return "near=" + NearLod + " far=" + FarLod + " lm=" + LightmapSurface
                + " base=" + BaseMaterials + " depth=" + DepthPass
                + " kept=" + Unchanged + " bound=" + Bound
                + " seasonal=" + FallbackAlbedo + " litmap=" + NeutralLightmap
                + " unmat=" + Unmaterialised + " overseen=" + OverlaySkipped
                + " overunlit=" + OverlayUnlit + " shade=" + ShadowDecals
                + " farskip=" + FarUnshaded
                + " missing=" + Missing.Count;
        }
    }

    private sealed class LodPair
    {
        public Renderer Near;
        public Renderer Far;
        public bool FarActive;
    }

    private readonly List<Material> _clones = new List<Material>();
    private readonly List<LodPair> _lodPairs = new List<LodPair>();
    private Summary _summary = new Summary();

    /// <summary>Counts and unresolved assets of the last <see cref="Apply"/>.</summary>
    public Summary LastApplied => _summary;

    /// <summary>Assets the current course needed but the albedo bundle set does not provide.</summary>
    public IReadOnlyList<string> MissingAssets => _summary.Missing;

    /// <summary>
    /// Applies the material and LOD policy to the instantiated course. Returns the classification
    /// summary; a missing texture is collected instead of throwing, so the race still starts with
    /// the authored fallback for that surface.
    /// </summary>
    public Summary Apply(GameObject root, UmaYuRaceAssets assets,
        UmaYuRaceAssets.Environment environment)
    {
        Close();
        _summary = new Summary();
        if (root == null || environment == null) return _summary;

        Renderer[] renderers = root.GetComponentsInChildren<Renderer>(true);
        var byName = new Dictionary<string, Renderer>();
        foreach (Renderer renderer in renderers)
        {
            if (renderer != null) byName[renderer.gameObject.name] = renderer;
        }

        var albedo = new AlbedoSet(environment, _summary);
        foreach (Renderer renderer in renderers)
        {
            if (renderer == null) continue;

            string name = renderer.gameObject.name;
            if (name.EndsWith("_far", StringComparison.Ordinal))
            {
                _summary.FarLod++;
                renderer.enabled = false;
                Bind(renderer, albedo, _summary);
                AddFarChunk(renderer, name, byName);
                ApplyAlbedoOnlyWhenNoUv2(renderer);
                continue;
            }

            // A renderer whose material array is empty has none of its albedo, lightmap or colour
            // authored data and can only be drawn as Unity's default white surface.
            if (!HasUsableMaterial(renderer))
            {
                _summary.Unmaterialised++;
                renderer.enabled = false;
                continue;
            }

            // Baked shadow decals (`..._shadow00`) are authored as a shadow multiply over the ground
            // for the game's own `RedAlphaGreenColorShadowFog` pass. That pass packs its coverage
            // into the red/green channels and scales it by globals this player cannot derive, so
            // every one of them renders as an opaque black plate on the turf and dirt (measured on
            // Nakayama, Tokyo and Ooi; the "empty shadow footprints" at the finish line are the
            // gate/flower decals of the props this phase restores). They are not drawn, and the
            // real-time shadows of Phase 6 replace them.
            if (IsShadowDecal(renderer))
            {
                _summary.ShadowDecals++;
                renderer.enabled = false;
                continue;
            }

            // Decal overlays (`pond00` water sheets, `alpha00` halo plates, `monitor00` screens)
            // draw by sampling their own albedo and multiply it by an authored lightmap atlas. An
            // overlay is drawn only when both are present: a missing albedo falls back to Unity's
            // white texture, and a missing atlas multiplies the plate out to black. An overlay that
            // has its albedo but no atlas (Ooi's `pond_03`/`pond_04`) is drawn with its authored
            // texture and without the lightmap term instead of being hidden.
            if (IsOverlay(renderer) && !HasOverlayAlbedo(renderer))
            {
                _summary.OverlaySkipped++;
                renderer.enabled = false;
                continue;
            }

            if (IsDepthPass(renderer))
            {
                _summary.DepthPass++;
                renderer.enabled = false;
                continue;
            }

            string surface = ClassifySurface(renderer);
            if (surface == "lm") _summary.LightmapSurface++;
            else if (surface == null) _summary.Unchanged++;
            else _summary.BaseMaterials++;

            Bind(renderer, albedo, _summary);
            if (IsOverlay(renderer) && OverlayCannotBeLit(renderer))
            {
                ApplyAlbedoOnly(renderer);
                _summary.OverlayUnlit++;
                _summary.NearLod++;
                continue;
            }
            ApplyAnisotropy(renderer);
            ApplyAlbedoOnlyWhenNoUv2(renderer);
            _summary.NearLod++;
        }

        foreach (string missing in _summary.Missing)
        {
            Debug.LogWarning("[race] materials missing: " + missing);
        }
        return _summary;
    }

    /// <summary>
    /// Exchanges each course chunk between its near and far mesh by the distance from the camera
    /// to that chunk, with a hysteresis band so a camera hovering on the threshold cannot flicker.
    /// The near mesh is toggled together with the far one: leaving a near chunk enabled while its
    /// far twin is drawn is what produced the floating far-LOD strips before this fix.
    /// Called once per frame by the scene builder while a race world exists.
    /// </summary>
    public void UpdateLod(Vector3 cameraPosition)
    {
        for (int index = 0; index < _lodPairs.Count; index++)
        {
            LodPair pair = _lodPairs[index];
            if (pair.Far == null) continue;

            float distance = pair.Near != null
                ? Mathf.Sqrt(pair.Near.bounds.SqrDistance(cameraPosition))
                : float.MaxValue;

            if (!pair.FarActive && distance > LodSwitchMetres + LodHysteresisMetres)
            {
                SetPair(pair, true);
            }
            else if (pair.FarActive && distance < LodSwitchMetres - LodHysteresisMetres)
            {
                SetPair(pair, false);
            }
        }
    }

    /// <summary>Forces every chunk to the same LOD level; the distance rule resumes next frame.</summary>
    public void SetLodEnabled(bool farLod)
    {
        for (int index = 0; index < _lodPairs.Count; index++)
        {
            SetPair(_lodPairs[index], farLod);
        }
    }

    /// <summary>Destroys every cloned material and the neutral lightmap; the course renderers go
    /// down with the root.</summary>
    public void Close()
    {
        for (int index = 0; index < _clones.Count; index++)
        {
            if (_clones[index] != null) UnityEngine.Object.Destroy(_clones[index]);
        }
        _clones.Clear();
        _lodPairs.Clear();
        if (_neutralLightTex != null)
        {
            UnityEngine.Object.Destroy(_neutralLightTex);
            _neutralLightTex = null;
        }
        _summary = new Summary();
    }

    /// <summary>
    /// Gives the finish props and the start-gate name plate their authored surface. A prop that
    /// declares `_LightTex` and ships none receives the neutral atlas; a prop mesh without the
    /// second UV set cannot sample that atlas at all and is drawn albedo-only instead, which is the
    /// same measured rule the course follows (a lightmap shader on a UV2-less mesh multiplies the
    /// authored albedo out to black — measured on the finish gate `base` mesh). Nothing is
    /// disabled here: hiding a prop because a texture is missing would delete the object this
    /// phase restores.
    /// </summary>
    public void ApplyFinishProp(GameObject root)
    {
        if (root == null) return;
        foreach (Renderer renderer in root.GetComponentsInChildren<Renderer>(true))
        {
            if (renderer == null) continue;
            Material[] materials = renderer.sharedMaterials;
            if (materials == null || materials.Length == 0) continue;

            bool changed = false;
            for (int index = 0; index < materials.Length; index++)
            {
                Material material = materials[index];
                if (material == null || !NeedsLightmapFallback(material)) continue;
                Material clone = CloneOf(material);
                clone.SetTexture("_LightTex", NeutralLightTex());
                materials[index] = clone;
                changed = true;
                _summary.NeutralLightmap++;
            }
            if (changed) renderer.sharedMaterials = materials;
            ApplyAlbedoOnlyWhenNoUv2(renderer);
        }
    }

    /// <summary>
    /// Gives a renderer an albedo-only material when the shader it uses samples a lightmap but its
    /// mesh carries no second UV set, so the lightmap multiply cannot resolve.
    ///
    /// The rule is measured, not per-asset: on every audited course the `base0N_far` chunks report
    /// `uv2 = 0` while their near twins carry UV2, and the far chunks are exactly the surfaces that
    /// rendered as flat plates (the Ooi water sheet and the black stand silhouettes). The same holds
    /// for the seasonal `_6000` tree packs, whose alpha-fog materials also leave `_LightTex` unbound.
    /// Such a renderer keeps its authored albedo and colour factor and loses only the lightmap term.
    /// A renderer whose mesh does carry UV2, or that already uses an albedo-only shader, is untouched.
    /// </summary>
    public void ApplyAlbedoOnlyWhenNoUv2(Renderer renderer)
    {
        if (renderer == null) return;
        var filter = renderer.GetComponent<MeshFilter>();
        if (filter == null || filter.sharedMesh == null) return;
        if (filter.sharedMesh.uv2.Length > 0) return;
        ApplyAlbedoOnly(renderer);
    }

    /// <summary>
    /// Replaces the renderer's material with an albedo-only one carrying the authored `_MainTex`,
    /// `_MulColor0` and `_Cutoff`. Used for a surface whose mesh cannot sample the lightmap
    /// (`uv2` missing), for an overlay whose authored atlas is not installed, and for a scenery
    /// slot that declares a lightmap the install never shipped, so the authored texture is drawn
    /// instead of a black or white plate.
    /// </summary>
    private void ApplyAlbedoOnly(Renderer renderer)
    {
        if (renderer == null) return;
        Material replacement = AlbedoOnlyMaterial(renderer.sharedMaterial, renderer.gameObject.name);
        if (replacement == null) return;
        renderer.sharedMaterial = replacement;
        _summary.FarUnshaded++;
    }

    /// <summary>
    /// One albedo-only material for a surface that cannot sample a lightmap, or null when the
    /// source has no lightmap property or no albedo-only shader resolves. The clone is tracked so
    /// teardown destroys it; the authored texture, colour factor and cutoff are carried over.
    /// </summary>
    private Material AlbedoOnlyMaterial(Material source, string ownerName)
    {
        if (source == null) return null;
        if (!source.HasProperty("_LightTex")) return null;
        Shader shader = AlbedoOnlyShader(source);
        if (shader == null) return null;

        var replacement = new Material(shader) { name = ownerName + " (albedo)" };
        if (source.HasProperty("_MainTex"))
        {
            replacement.mainTexture = source.GetTexture("_MainTex");
        }
        if (source.HasProperty("_MulColor0"))
        {
            replacement.color = source.GetColor("_MulColor0");
        }
        if (source.HasProperty("_Cutoff") && replacement.HasProperty("_Cutoff"))
        {
            replacement.SetFloat("_Cutoff", source.GetFloat("_Cutoff"));
        }
        _clones.Add(replacement);
        return replacement;
    }

    private void AddFarChunk(Renderer far, string name, Dictionary<string, Renderer> byName)
    {
        string nearName = name.Substring(0, name.Length - "_far".Length);
        byName.TryGetValue(nearName, out Renderer near);
        _lodPairs.Add(new LodPair { Near = near, Far = far, FarActive = false });
    }

    private static void SetPair(LodPair pair, bool farActive)
    {
        if (pair.FarActive == farActive) return;
        pair.FarActive = farActive;
        if (pair.Far != null) pair.Far.enabled = farActive;
        if (pair.Near != null) pair.Near.enabled = !farActive;
    }

    /// <summary>True when any material slot of the renderer is populated.</summary>
    private static bool HasUsableMaterial(Renderer renderer)
    {
        Material[] materials = renderer.sharedMaterials;
        if (materials == null || materials.Length == 0) return false;
        for (int index = 0; index < materials.Length; index++)
        {
            if (materials[index] != null) return true;
        }
        return false;
    }

    /// <summary>
    /// True for the decal / water / halo overlay materials, whose look depends entirely on an
    /// authored albedo texture that the local install may not ship.
    /// </summary>
    private static bool IsOverlay(Renderer renderer)
    {
        foreach (Material material in renderer.sharedMaterials)
        {
            if (material == null) continue;
            string name = material.name;
            if (name.Contains("_pond00") || name.Contains("_alpha00")
                || name.Contains("_add00"))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>True for a baked shadow decal plate (`..._shadow00`).</summary>
    private static bool IsShadowDecal(Renderer renderer)
    {
        foreach (Material material in renderer.sharedMaterials)
        {
            if (material == null) continue;
            if (material.name.Contains("_shadow00")) return true;
        }
        return false;
    }

    /// <summary>
    /// True when every overlay material of the renderer has an albedo bound. A missing albedo means
    /// the shader would sample the default white texture for the whole plate.
    /// </summary>
    private static bool HasOverlayAlbedo(Renderer renderer)
    {
        foreach (Material material in renderer.sharedMaterials)
        {
            if (material == null) continue;
            if (!material.HasProperty("_MainTex")) return false;
            if (material.GetTexture("_MainTex") == null) return false;
        }
        return true;
    }

    /// <summary>True when any material of the renderer is the `_H` depth-pass duplicate.</summary>
    private static bool IsDepthPass(Renderer renderer)
    {
        Material[] materials = renderer.sharedMaterials;
        for (int index = 0; index < materials.Length; index++)
        {
            Material material = materials[index];
            if (material != null && material.name.EndsWith("_H", StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Surface family of one renderer from its authored material names: `"turf00"`, `"dirt00"`,
    /// `"base00"`, or null for the kept-special renderers (alpha, shadow, monitor, pond, skydome).
    /// A lightmap material reports `"base00"` so it receives the base and surface albedo alike.
    /// </summary>
    private static string ClassifySurface(Renderer renderer)
    {
        string result = null;
        Material[] materials = renderer.sharedMaterials;
        for (int index = 0; index < materials.Length; index++)
        {
            Material material = materials[index];
            if (material == null) continue;
            string suffix = SurfaceSuffix(material.name);
            if (suffix == "turf00" || suffix == "dirt00") return suffix;
            if (suffix != null) result = suffix;
        }
        return result;
    }

    /// <summary>
    /// Binds the albedo set on every material of the renderer that declares `_MainTex` and belongs
    /// to a surface family, and settles the lightmap term of every surface.
    ///
    /// The narrow rule is measured, not chosen: `pond00`, `alpha00`, `shadow00` and the scenery
    /// `_6000` materials all ship a real `_MainTex` and leave `_LightTex` empty in the authored
    /// data, so leaving them exactly as authored is correct. Forcing the neutral lightmap onto them
    /// is what painted the Ooi `pond_03`/`pond_04` plates white, and on a mesh without UV2 a bound
    /// lightmap samples an empty coordinate set and renders black. The lightmap-only surfaces
    /// (`base00`, `turf00_lmNN`, `dirt00_lmNN`) are the ones with `_MainTex` empty and `_LightTex`
    /// authored, so they already have a real atlas and need no fallback at all.
    ///
    /// A surface that declares `_LightTex`, ships none, and does carry its own albedo cannot be lit
    /// by the course atlas at all: the flat 1x1 atlas this layer would have to invent renders the
    /// whole surface black (measured on the structure chunks and the inner fence of every course —
    /// the shapes that read as solid black grandstand walls). Such a surface keeps its authored
    /// albedo through the albedo-only path instead.
    ///
    /// Each edited material is cloned first so the shared bundle asset stays intact.
    /// </summary>
    private void Bind(Renderer renderer, AlbedoSet albedo, Summary summary)
    {
        Material[] materials = renderer.sharedMaterials;
        bool changed = false;
        bool unlitable = false;
        for (int index = 0; index < materials.Length; index++)
        {
            Material material = materials[index];
            if (material == null) continue;

            Material clone = null;
            string suffix = SurfaceSuffix(material.name);

            if (suffix != null && material.HasProperty("_MainTex"))
            {
                Texture2D main = albedo.Get(suffix);
                if (main != null)
                {
                    clone = CloneOf(material);
                    clone.SetTexture("_MainTex", main);
                    if (suffix != "base00" && clone.HasProperty("_SubTex"))
                    {
                        Texture2D sub = albedo.Get(suffix + "_sub");
                        if (sub != null) clone.SetTexture("_SubTex", sub);
                    }
                    summary.Bound++;
                }
            }

            if (NeedsLightmapFallback(material))
            {
                if (clone == null) clone = CloneOf(material);
                if (clone.HasProperty("_MainTex") && clone.GetTexture("_MainTex") != null)
                {
                    unlitable = true;
                }
                else
                {
                    clone.SetTexture("_LightTex", NeutralLightTex());
                    summary.NeutralLightmap++;
                }
            }

            if (clone == null) continue;
            materials[index] = clone;
            changed = true;
        }
        if (changed) renderer.sharedMaterials = materials;
        // A single-slot surface that cannot be lit keeps its albedo through the albedo-only path; a
        // multi-slot renderer keeps the per-slot decision because the replacement is per material.
        if (unlitable && materials.Length == 1) ApplyAlbedoOnly(renderer);
    }

    /// <summary>
    /// True when the overlay decal ships neither albedo nor the authored lightmap atlas its shader
    /// multiplies into the result. Such a plate can only be drawn as an unlit white sheet (neutral
    /// atlas) or a black one (no atlas), so it is skipped instead.
    ///
    /// Measured rationale: Ooi's `pond_03`/`pond_04` use the bare `..._pond00` material with a real
    /// water albedo but no `_LightTex`, while its siblings `pond_01`/`pond_02` carry
    /// `..._pond00_lm01`; borrowing the sibling atlas samples the wrong UV set and tiles the atlas
    /// across the plate, so no fallback reproduces the authored water. The plate is therefore not
    /// drawn, which is the same policy already applied to a decal with no albedo at all.
    /// </summary>
    private static bool OverlayCannotBeLit(Renderer renderer)
    {
        foreach (Material material in renderer.sharedMaterials)
        {
            if (material == null) continue;
            if (!material.HasProperty("_LightTex")) continue;
            if (material.GetTexture("_LightTex") != null) continue;
            return true;
        }
        return false;
    }

    /// <summary>
    /// True for a material that samples an authored lightmap it does not carry. Such a surface must
    /// receive a real atlas or the shader multiplies out to black; a material that already carries
    /// its own atlas is left untouched.
    /// </summary>
    private static bool NeedsLightmapFallback(Material material)
    {
        if (!material.HasProperty("_LightTex")) return false;
        if (material.GetTexture("_LightTex") != null) return false;
        return true;
    }

    /// <summary>
    /// Binds the albedo set of the trackside scenery prefabs, whose materials live under a
    /// different texture namespace than the course (`sourceresources/3d/env/race/...`) and are
    /// named `mtl_env_race{track}_{family}_{resource}_alpha00`. Without this bind the seasonal
    /// grass/stand overlay renders as a solid white sheet, which is what the Phase 5 first
    /// capture showed.
    ///
    /// A scenery renderer is only kept when every one of its materials ends up with an albedo: the
    /// install may ship the prefab for a season whose texture it never downloaded, and drawing such
    /// an overlay paints the whole course white. When the texture cannot be bound the renderer is
    /// disabled and counted, so a missing download degrades to "no overlay" instead of a white
    /// sheet.
    ///
    /// Lighting: the scenery shaders multiply the authored albedo by a lightmap, and the `_6000`
    /// family ships no atlas of its own. A neutral 1x1 atlas does **not** stand in for it — measured
    /// on Ooi at the 45 % station, the whole seasonal overlay (the inner rail verge and the tree
    /// billboards) rendered solid black, 15.6 % of the sampled track band, and drawing the same
    /// meshes albedo-only drops that to 6.7 % while their authored texture, colour and cutoff are
    /// kept. Such a slot is therefore replaced by the albedo-only material instead of receiving a
    /// guessed atlas; a slot that carries a real atlas keeps the authored lightmap shader.
    /// </summary>
    public void ApplyScenery(GameObject root, UmaYuRaceAssets.Environment environment)
    {
        if (root == null || environment == null) return;

        var cache = new Dictionary<string, Texture2D>();
        foreach (Renderer renderer in root.GetComponentsInChildren<Renderer>(true))
        {
            if (renderer == null) continue;

            Material[] materials = renderer.sharedMaterials;
            if (materials == null || materials.Length == 0) continue;

            bool changed = false;
            bool complete = true;
            for (int index = 0; index < materials.Length; index++)
            {
                Material material = materials[index];
                if (material == null)
                {
                    complete = false;
                    continue;
                }
                if (!material.HasProperty("_MainTex")) continue;
                if (material.GetTexture("_MainTex") != null) continue;

                string suffix = ScenerySuffix(material.name);
                Texture2D texture = suffix != null
                    ? SceneryTexture(environment, suffix, cache)
                    : null;
                if (texture == null)
                {
                    complete = false;
                    continue;
                }

                Material clone = CloneOf(material);
                clone.SetTexture("_MainTex", texture);
                materials[index] = clone;
                changed = true;
                _summary.Bound++;
            }

            for (int index = 0; index < materials.Length; index++)
            {
                Material material = materials[index];
                if (material == null || !NeedsLightmapFallback(material)) continue;
                Material replacement = AlbedoOnlyMaterial(material, renderer.gameObject.name);
                if (replacement == null) continue;
                materials[index] = replacement;
                changed = true;
                _summary.FarUnshaded++;
            }
            if (changed) renderer.sharedMaterials = materials;
            if (!complete)
            {
                _summary.OverlaySkipped++;
                renderer.enabled = false;
                continue;
            }

            ApplyAnisotropy(renderer);
            ApplyAlbedoOnlyWhenNoUv2(renderer);
        }
    }

    /// <summary>
    /// Raises the anisotropic level of every texture the renderer samples. The race lenses look
    /// along the track (grazing incidence) from 1.6-2.0 m, where isotropic filtering collapses a
    /// lane's texture into a mip-blurred smear. Setting the level here is half the contract: the
    /// race graphics pass also forces `QualitySettings.anisotropicFiltering = ForceEnable`, because
    /// a per-texture level is ignored while anisotropic filtering is disabled.
    /// </summary>
    private static void ApplyAnisotropy(Renderer renderer)
    {
        if (renderer == null) return;
        Material[] materials = renderer.sharedMaterials;
        for (int index = 0; index < materials.Length; index++)
        {
            Material material = materials[index];
            if (material == null) continue;
            Texture main = material.HasProperty("_MainTex") ? material.GetTexture("_MainTex") : null;
            if (main != null) main.anisoLevel = TextureAnisoLevel;
            Texture light = material.HasProperty("_LightTex") ? material.GetTexture("_LightTex") : null;
            if (light != null) light.anisoLevel = TextureAnisoLevel;
        }
    }

    /// <summary>
    /// The albedo-only shader used for a material that cannot sample a lightmap. An authored shader
    /// in the `Cutoff`/`Alpha` family cuts its surface out by an alpha threshold, so its replacement
    /// is the cutout variant and the original threshold is carried over; every other surface keeps a
    /// plain textured shader. Both ship with Unity, so no new dependency is introduced.
    /// </summary>
    private static Shader AlbedoOnlyShader(Material source)
    {
        bool cutout = source.shader != null
            && (source.shader.name.Contains("Cutoff") || source.shader.name.Contains("Alpha"));
        return Shader.Find(cutout ? CutoutShader : UnlitTextureShader);
    }

    /// <summary>Textured albedo-only shader for opaque surfaces.</summary>
    private const string UnlitTextureShader = "Unlit/Texture";

    /// <summary>Alpha-thresholded albedo-only shader for cut-out surfaces.</summary>
    private const string CutoutShader = "Unlit/Transparent Cutout";

    /// <summary>
    /// The `{family}_{resource}_alphaNN` suffix of a scenery material, or null when the material
    /// is not one of the per-resource scenery families.
    /// </summary>
    private static string ScenerySuffix(string materialName)
    {
        const string marker = "_6000_";
        int index = materialName.IndexOf(marker, StringComparison.Ordinal);
        if (index < 0) return null;
        string tail = materialName.Substring(index + marker.Length);
        if (tail.Length < 3) return null;
        if (!char.IsDigit(tail[0]) || !char.IsDigit(tail[1]) || !char.IsDigit(tail[2])) return null;
        return tail;
    }

    /// <summary>
    /// Loads one scenery albedo through the environment's bundle bookkeeping. The scenery families
    /// are published under `sourceresources/...`, which differs from the course texture path, so
    /// both namespaces are tried.
    /// </summary>
    private static Texture2D SceneryTexture(UmaYuRaceAssets.Environment environment,
        string suffix, Dictionary<string, Texture2D> cache)
    {
        if (cache.TryGetValue(suffix, out Texture2D cached)) return cached;

        string track = environment.TrackId.ToString();
        string leaf = "tex_env_race" + track + "_6000_" + suffix;
        string[] entries =
        {
            "sourceresources/3d/env/race/race" + track + "/race" + track + "_6000/textures/" + leaf,
            "3d/env/race/race" + track + "/race" + track + "_6000/textures/" + leaf
        };

        Texture2D texture = null;
        for (int index = 0; index < entries.Length && texture == null; index++)
        {
            UmaYuRaceAssets.TryLoadTexture(environment, entries[index], out texture, out string _);
        }
        cache[suffix] = texture;
        return texture;
    }

    /// <summary>A tracked clone, so teardown destroys exactly the materials this layer created.</summary>
    private Material CloneOf(Material material)
    {
        var clone = new Material(material) { name = material.name + " (race)" };
        _clones.Add(clone);
        return clone;
    }

    /// <summary>
    /// The neutral white lightmap shared by every material whose authored `_LightTex` is missing.
    /// It is created once per race and destroyed in <see cref="Close"/>.
    /// </summary>
    private Texture2D NeutralLightTex()
    {
        if (_neutralLightTex != null) return _neutralLightTex;
        _neutralLightTex = new Texture2D(1, 1, TextureFormat.RGBA32, false)
        {
            name = "uma_race_neutral_lightmap",
            wrapMode = TextureWrapMode.Clamp,
            filterMode = FilterMode.Bilinear
        };
        _neutralLightTex.SetPixel(0, 0, Color.white);
        _neutralLightTex.Apply(false, true);
        return _neutralLightTex;
    }

    /// <summary>Surface family from the authored material name; null for non-surface materials.</summary>
    private static string SurfaceSuffix(string materialName)
    {
        if (materialName.Contains("_turf00")) return "turf00";
        if (materialName.Contains("_dirt00")) return "dirt00";
        if (materialName.Contains("_base00")) return "base00";
        return null;
    }

    /// <summary>
    /// Loads albedo textures from the session's resource set under the track directory. The
    /// entry names are exactly the manifest names.
    /// A surface the requested season does not install falls back to the same surface of the same
    /// track for another season (measured: winter `412` has no dirt set while `112_dirt00` exists),
    /// and only a surface absent for every season is reported as missing.
    /// </summary>
    private sealed class AlbedoSet
    {
        private readonly UmaYuRaceAssets.Environment _environment;
        private readonly Summary _summary;
        private readonly Dictionary<string, Texture2D> _cache = new Dictionary<string, Texture2D>();
        private readonly HashSet<string> _reported = new HashSet<string>();

        public AlbedoSet(UmaYuRaceAssets.Environment environment, Summary summary)
        {
            _environment = environment;
            _summary = summary;
        }

        public Texture2D Get(string suffix)
        {
            if (_cache.TryGetValue(suffix, out Texture2D cached)) return cached;

            string requested = BuildEntry(_environment, _environment.EnvResource, suffix);
            Texture2D texture = TryEntry(requested, out string reason);

            if (texture == null)
            {
                texture = TrySeasonalFallback(suffix, out string fallbackEntry);
                if (texture != null)
                {
                    _summary.FallbackAlbedo++;
                    Debug.Log("[race] material fallback: " + requested + " -> " + fallbackEntry);
                }
                else if (requested != null && _reported.Add(requested))
                {
                    _summary.Missing.Add(requested + ": " + (reason ?? "texture unavailable"));
                }
            }

            _cache[suffix] = texture;
            return texture;
        }

        private Texture2D TryEntry(string entry, out string reason)
        {
            reason = null;
            if (entry == null) return null;
            UmaYuRaceAssets.TryLoadTexture(_environment, entry, out Texture2D texture, out reason);
            return texture;
        }

        /// <summary>
        /// The same surface from another season of the same track. The searched digits come from
        /// `race_env_define`'s own resource set, so no season id is invented here; each candidate
        /// is proven by actually loading it, which fails cleanly when that season's bundle is not
        /// installed.
        /// </summary>
        private Texture2D TrySeasonalFallback(string suffix, out string entry)
        {
            entry = null;
            foreach (int resource in _environment.AlbedoResources)
            {
                if (resource == _environment.EnvResource) continue;
                string candidate = BuildEntry(_environment, resource, suffix);
                if (candidate == null) continue;
                Texture2D texture = TryEntry(candidate, out string ignored);
                if (texture == null) continue;
                entry = candidate;
                return texture;
            }
            return null;
        }

        private static string BuildEntry(UmaYuRaceAssets.Environment environment, int resource,
            string suffix)
        {
            if (environment.TrackId <= 0 || resource <= 0) return null;
            string track = environment.TrackId.ToString();
            return "3d/env/race/race" + track + "/race" + track + "_0000/textures/tex_env_race"
                + track + "_0000_" + resource.ToString("D3") + "_" + suffix;
        }
    }
}
