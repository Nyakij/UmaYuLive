using System;
using System.Collections.Generic;
using UnityEngine;

namespace Gallop.Live
{
    /// <summary>
    /// Specifies which anchor coordinates character locators use for camera targets.
    /// InitialFrame0 (upstream / baseline): anchors use the frame 0 position, so authored Init*Height
    /// keys stay on the stand origin and never pick up live formation displacement.
    /// CurrentFormation: anchors follow live formation movement, for songs whose camera keys are
    /// formation-relative rather than world-baked.
    /// </summary>
    public enum CameraAnchorMode
    {
        InitialFrame0 = 0,
        CurrentFormation = 1,
    }

    /// <summary>
    /// Governs whether character formation displacement (charaPos) is added to camera targets.
    /// Baseline: Direct parts and Init* height parts are world-baked (no charaPos). Zero posFlags returns stage center.
    /// AddToAll: All target groups add charaPos; retained for diagnostics, no registered song uses it.
    /// </summary>
    public sealed class CharaPosPolicy
    {
        public bool AddToZeroFlags { get; }
        public bool AddToDirectParts { get; }
        public bool AddToInitHeightParts { get; }
        public bool AddToConstHeightParts { get; }
        public bool AddToPositionAndDefault { get; }

        public CharaPosPolicy(
            bool addToZeroFlags,
            bool addToDirectParts,
            bool addToInitHeightParts,
            bool addToConstHeightParts = true,
            bool addToPositionAndDefault = true)
        {
            AddToZeroFlags = addToZeroFlags;
            AddToDirectParts = addToDirectParts;
            AddToInitHeightParts = addToInitHeightParts;
            AddToConstHeightParts = addToConstHeightParts;
            AddToPositionAndDefault = addToPositionAndDefault;
        }

        public static readonly CharaPosPolicy Baseline = new CharaPosPolicy(
            addToZeroFlags: false,
            addToDirectParts: false,
            addToInitHeightParts: false,
            addToConstHeightParts: true,
            addToPositionAndDefault: true);

        public static readonly CharaPosPolicy AddToAll = new CharaPosPolicy(
            addToZeroFlags: true,
            addToDirectParts: true,
            addToInitHeightParts: true,
            addToConstHeightParts: true,
            addToPositionAndDefault: true);

        /// <summary>
        /// NoCharaPos: no target group adds formation displacement. Used by songs whose
        /// authored keys already carry world-space coordinates (P3 audit policy).
        /// </summary>
        public static readonly CharaPosPolicy NoCharaPos = new CharaPosPolicy(
            addToZeroFlags: false,
            addToDirectParts: false,
            addToInitHeightParts: false,
            addToConstHeightParts: false,
            addToPositionAndDefault: false);
    }

    /// <summary>
    /// Controls camera interpolation behavior when seeking or scrubbing.
    /// SmoothAlways: continuous lerp based on traceSpeed.
    /// SnapOnSeek: forces instant camera snap when seeking or scrubbing (Song 1181).
    /// </summary>
    public enum CameraTracePolicy
    {
        SmoothAlways = 0,
        SnapOnSeek = 1,
    }

    /// <summary>
    /// Controls whether timeline timescaleKeys apply globally to all characters or only to non-dancers.
    /// Global: all characters receive timescale.
    /// DancersOnlyExcluded: main stage dancers (slots 0..5) stay in BGM sync, while special NPCs receive timescale.
    /// </summary>
    public enum TimescalePolicy
    {
        Global = 0,
        DancersOnlyExcluded = 1,
    }

    /// <summary>
    /// Governs animation clip resolution for character props when exact prop-tag clips are absent.
    /// PermissiveFallback: falls back to body-prop clips, ordinals, and index-based matching (baseline, Song 1195).
    /// StrictPropTag: returns null when a specific prop tag is not matched to prevent cross-prop pollution (Song 1181).
    /// </summary>
    public enum PropClipResolutionPolicy
    {
        PermissiveFallback = 0,
        StrictPropTag = 1,
    }

    /// <summary>
    /// Declarative clip-family fallback: prop tags sharing one authored animation family are
    /// resolved to a single shared clip tag (for example the Song 1181 ramen bowls).
    /// </summary>
    public sealed class PropClipFamilyRule
    {
        /// <summary>Authoritative clip tag reused by every prop tag in the family.</summary>
        public string TargetTag { get; }
        /// <summary>Prop-tag prefixes governed by this rule.</summary>
        public string[] TagPrefixes { get; }

        public PropClipFamilyRule(string targetTag, params string[] tagPrefixes)
        {
            TargetTag = targetTag;
            TagPrefixes = tagPrefixes ?? Array.Empty<string>();
        }

        /// <summary>Whether the prop tag belongs to this family.</summary>
        public bool Matches(string propTag)
        {
            if (string.IsNullOrEmpty(propTag)) return false;
            for (int i = 0; i < TagPrefixes.Length; i++)
            {
                string prefix = TagPrefixes[i];
                if (!string.IsNullOrEmpty(prefix) && propTag.StartsWith(prefix))
                {
                    return true;
                }
            }
            return false;
        }
    }

    /// <summary>
    /// Controls whether character props respect authored time windows or remain visible at all times.
    /// AlwaysVisible: props stay visible throughout the live performance.
    /// AuthoredWindows: props show/hide according to authored schedule windows.
    /// </summary>
    public enum PropVisibilityMode
    {
        AlwaysVisible = 0,
        AuthoredWindows = 1,
    }

    /// <summary>
    /// Governs mirror reflection update behavior.
    /// Default: standard update driven by scene.
    /// DrivenExternally: update driven during late update pass (Song 1195).
    /// </summary>
    public enum MirrorReflectionPolicy
    {
        Default = 0,
        DrivenExternally = 1,
    }

    /// <summary>
    /// Governs whether an authored full-screen CUTT MultiCamera window (an <c>enableMultiCamera</c>
    /// key whose <c>maskType</c> is <c>All</c>) is promoted onto the rendered main camera.
    /// AuthoredFullScreen drives the main camera from the window, which is what the game shows
    /// because a full-screen mask covers the whole frame.
    /// MainCameraOnly pins the main camera track and ignores full-screen promotion, so only keys
    /// that author <c>updateMainCamera</c> move the rendered camera.
    /// </summary>
    public enum MultiCameraTakeoverPolicy
    {
        AuthoredFullScreen = 0,
        MainCameraOnly = 1,
    }

    /// <summary>
    /// Governs whether authored CUTT camera height-layer keys (<c>cameraLayerKeys</c> /
    /// <c>multiCameraLayerKeys</c>) offset the character-anchored camera position.
    /// Authored blends the short/tall reference offsets by the target body height, which is what
    /// the game renders. Disabled keeps the offset at zero for songs whose accepted camera matrix
    /// was captured before the height-layer compensation existed (Song 1156).
    /// </summary>
    public enum CameraLayerPolicy
    {
        Authored = 0,
        Disabled = 1,
    }

    /// <summary>
    /// Governs whether authored CUTT prop tracks (<c>propsList</c> / <c>propsAttachList</c>) drive
    /// prop visibility, including the owner link that hides a hand prop together with the
    /// character holding it.
    /// Authored honours the authored keys, which is what the game renders. Disabled ignores the
    /// tracks for songs whose accepted prop ledger was captured before the tracks were declared
    /// (Song 1156).
    /// </summary>
    public enum PropTrackPolicy
    {
        Authored = 0,
        Disabled = 1,
    }

    /// <summary>
    /// Governs whether the authored CUTT <c>effectList</c> tracks load and drive their particle
    /// prefabs. Authored honours the authored keys, which is what the game renders. Disabled skips
    /// the tracks for songs whose accepted image baseline was captured before the tracks were
    /// declared, or that already stage the same prefabs through a profile-declared effect group.
    /// </summary>
    public enum EffectTrackPolicy
    {
        Authored = 0,
        Disabled = 1,
    }

    /// <summary>
    /// Governs whether authored CUTT <c>rendererList</c> tracks toggle the renderers of their named
    /// stage objects. Authored honours the authored keys, which is what the game renders. Disabled
    /// keeps the prefab state for songs whose accepted image baselines were captured before the
    /// tracks were declared.
    /// </summary>
    public enum RendererTrackPolicy
    {
        Authored = 0,
        Disabled = 1,
    }

    /// <summary>
    /// Governs whether the authored CUTT <c>fadeKeys</c> track drives the full-screen fade overlay.
    /// Authored honours the authored fade colour, which is what the game renders. Disabled keeps
    /// the frame clear for songs whose accepted image baselines were captured before the track was
    /// declared.
    /// </summary>
    public enum FadeTrackPolicy
    {
        Authored = 0,
        Disabled = 1,
    }

    /// <summary>
    /// Governs whether the authored CUTT <c>postFilm*Keys</c> colour/vignette layers composite over
    /// the rendered frame. Authored honours the authored layers, which is what the game renders.
    /// Disabled keeps the frame untouched for songs whose accepted image baselines were captured
    /// before the layers were evaluated.
    /// </summary>
    public enum PostFilmColorPolicy
    {
        Authored = 0,
        Disabled = 1,
    }

    /// <summary>
    /// Declarative description of one song-specific prop instantiated once and re-parented
    /// between two formation slots (for example the Song 1156 stuffed doll).
    /// </summary>
    public sealed class AuthoredSpecialProp
    {
        /// <summary>Inventory name used by the DevTools object list.</summary>
        public string Name { get; }
        /// <summary>Authored prop major id.</summary>
        public int MajorId { get; }
        /// <summary>Authored prop minor id.</summary>
        public int MinorId { get; }
        /// <summary>Formation slot that presents the prop before the handover frame.</summary>
        public int PresenterSlot { get; }
        /// <summary>Formation slot that holds the prop after the handover frame.</summary>
        public int HandoverSlot { get; }
        /// <summary>Frame at which the prop moves from the presenter to the handover slot.</summary>
        public float HandoverFrame { get; }
        /// <summary>First frame the prop is visible.</summary>
        public float VisibleStartFrame { get; }
        /// <summary>Frame after which the prop is hidden.</summary>
        public float VisibleEndFrame { get; }
        /// <summary>Joint candidates, in priority order, on both slots.</summary>
        public string[] JointNames { get; }
        public Vector3 LocalPosition { get; }
        public Vector3 LocalEuler { get; }
        public Vector3 LocalScale { get; }

        public AuthoredSpecialProp(
            string name,
            int majorId,
            int minorId,
            int presenterSlot,
            int handoverSlot,
            float handoverFrame,
            float visibleStartFrame,
            float visibleEndFrame,
            string[] jointNames,
            Vector3 localPosition,
            Vector3 localEuler,
            Vector3 localScale)
        {
            Name = name;
            MajorId = majorId;
            MinorId = minorId;
            PresenterSlot = presenterSlot;
            HandoverSlot = handoverSlot;
            HandoverFrame = handoverFrame;
            VisibleStartFrame = visibleStartFrame;
            VisibleEndFrame = visibleEndFrame;
            JointNames = jointNames ?? Array.Empty<string>();
            LocalPosition = localPosition;
            LocalEuler = localEuler;
            LocalScale = localScale;
        }
    }

    /// <summary>
    /// Declarative description of one song-specific effect group instantiated under the stage
    /// root and toggled inside an authored frame window (for example Song 1156 heart confetti).
    /// </summary>
    public sealed class AuthoredSpecialEffect
    {
        /// <summary>Inventory name used by the DevTools object list.</summary>
        public string Name { get; }
        /// <summary>Effect prefab asset names, instantiated in declaration order.</summary>
        public string[] Prefabs { get; }
        public Vector3 LocalPosition { get; }
        /// <summary>First frame the effect group is visible.</summary>
        public float VisibleStartFrame { get; }
        /// <summary>Frame after which the effect group is hidden.</summary>
        public float VisibleEndFrame { get; }

        public AuthoredSpecialEffect(
            string name,
            string[] prefabs,
            Vector3 localPosition,
            float visibleStartFrame,
            float visibleEndFrame)
        {
            Name = name;
            Prefabs = prefabs ?? Array.Empty<string>();
            LocalPosition = localPosition;
            VisibleStartFrame = visibleStartFrame;
            VisibleEndFrame = visibleEndFrame;
        }
    }

    /// <summary>
    /// One authored character-prop visibility rule. Empty id/slot/joint lists match anything;
    /// rules are evaluated in declaration order, and an unmatched prop is never visible in a
    /// song that declares rules.
    /// </summary>
    public sealed class AuthoredPropWindowRule
    {
        public int[] MajorIds { get; }
        public int[] CharaIndices { get; }
        public string[] JointNames { get; }
        /// <summary>Visible spans in seconds [start, end); empty = authored but never visible.</summary>
        public Vector2[] Windows { get; }

        public AuthoredPropWindowRule(
            int[] majorIds,
            int[] charaIndices,
            Vector2[] windows,
            string[] jointNames = null)
        {
            MajorIds = majorIds ?? Array.Empty<int>();
            CharaIndices = charaIndices ?? Array.Empty<int>();
            JointNames = jointNames ?? Array.Empty<string>();
            Windows = windows ?? Array.Empty<Vector2>();
        }

        /// <summary>Whether this rule governs the prop attached at the given slot and joint.</summary>
        public bool Matches(int majorId, int charaIndex, string jointName)
        {
            if (MajorIds.Length > 0 && Array.IndexOf(MajorIds, majorId) < 0) return false;
            if (CharaIndices.Length > 0 && Array.IndexOf(CharaIndices, charaIndex) < 0) return false;
            if (JointNames.Length > 0 &&
                (string.IsNullOrEmpty(jointName) || Array.IndexOf(JointNames, jointName) < 0))
            {
                return false;
            }
            return true;
        }

        /// <summary>Copies this rule's windows so callers cannot mutate profile data.</summary>
        public List<Vector2> CreateWindows()
        {
            var list = new List<Vector2>(Windows.Length);
            list.AddRange(Windows);
            return list;
        }
    }

    /// <summary>
    /// Declarative rule for one extra character prop attached after the authored props
    /// (for example the Song 1181 finale fans and the ramen bowl/chopsticks fallback).
    /// Rules run in declaration order; a rule whose attached group already holds a prop on
    /// the slot is skipped, which keeps the one-prop-per-slot authored behaviour.
    /// </summary>
    public sealed class ExtraPropAttachment
    {
        /// <summary>Formation slot that receives the prop.</summary>
        public int Slot { get; }
        /// <summary>Authored prop major id used to source the prop data.</summary>
        public int MajorId { get; }
        /// <summary>Preferred authored minor id; -1 matches any minor id.</summary>
        public int MinorId { get; }
        /// <summary>Whether the rule needs a matching authored prop (false creates a synthetic prop).</summary>
        public bool RequiresAuthoredProp { get; }
        /// <summary>Explicit prefab name; null resolves the prefab from the authored prop data.</summary>
        public string Prefab { get; }
        /// <summary>Joint names for a synthetic prop; null keeps the authored joints.</summary>
        public string[] JointNames { get; }
        /// <summary>One-attachment group name; a slot already holding a prop of the group is skipped.</summary>
        public string AttachedGroup { get; }
        /// <summary>Whether to accept any minor id when the preferred one is absent.</summary>
        public bool MinorFallback { get; }

        public ExtraPropAttachment(
            int slot,
            int majorId,
            int minorId,
            bool requiresAuthoredProp,
            string prefab = null,
            string[] jointNames = null,
            string attachedGroup = null,
            bool minorFallback = false)
        {
            Slot = slot;
            MajorId = majorId;
            MinorId = minorId;
            RequiresAuthoredProp = requiresAuthoredProp;
            Prefab = prefab;
            JointNames = jointNames;
            AttachedGroup = attachedGroup;
            MinorFallback = minorFallback;
        }
    }

    /// <summary>
    /// Declarative definition of one staged live effect prefab: which asset to instance,
    /// which anchor it follows, its local offset, authored visibility windows and the
    /// particle tuning applied to every child system.
    /// </summary>
    public sealed class LiveEffectDefinition
    {
        public string Prefab { get; }
        public string Anchor { get; }
        public int CharaIndex { get; }
        public Vector3 Offset { get; }
        public Vector2[] Windows { get; }
        public bool ForceLoop { get; }
        public float EmissionScale { get; }
        public float SizeScale { get; }
        public float Scale { get; }
        public bool SustainEmission { get; }
        public Color? Tint { get; }
        /// <summary>Whether the instance name gets an index suffix (duplicate prefab names).</summary>
        public bool UniqueName { get; }

        public LiveEffectDefinition(
            string prefab,
            string anchor,
            int chara,
            Vector3 offset,
            Vector2[] windows,
            bool loop = false,
            float emission = 1f,
            float size = 1f,
            float uniformScale = 1f,
            bool sustain = false,
            Color? tintColor = null,
            bool uniqueName = false)
        {
            Prefab = prefab;
            Anchor = anchor;
            CharaIndex = chara;
            Offset = offset;
            Windows = windows;
            ForceLoop = loop;
            EmissionScale = emission;
            SizeScale = size;
            Scale = uniformScale;
            SustainEmission = sustain;
            Tint = tintColor;
            UniqueName = uniqueName;
        }
    }

    /// <summary>Ordered stage object keys resolved for one effect anchor name.</summary>
    public sealed class LiveEffectAnchorRule
    {
        public string Anchor { get; }
        public string[] StageObjectKeys { get; }

        public LiveEffectAnchorRule(string anchor, params string[] stageObjectKeys)
        {
            Anchor = anchor;
            StageObjectKeys = stageObjectKeys ?? Array.Empty<string>();
        }
    }

    /// <summary>Stage object that needs the live-effect material/shader preparation pass.</summary>
    public sealed class LiveEffectStageObject
    {
        public string StageObjectName { get; }

        public LiveEffectStageObject(string stageObjectName)
        {
            StageObjectName = stageObjectName;
        }
    }

    /// <summary>
    /// Central declarative profile defining song-specific engine policies.
    /// Default behavior matches upstream/pre-fix state; songs opt into specific customizations.
    /// </summary>
    public sealed class LiveSongProfile
    {
        public int MusicId { get; }
        public string Name { get; }
        public CameraAnchorMode AnchorMode { get; }
        public CharaPosPolicy CharaPos { get; }
        public CameraTracePolicy TracePolicy { get; }
        public TimescalePolicy Timescale { get; }
        public PropClipResolutionPolicy PropClipResolution { get; }
        public PropVisibilityMode PropVisibility { get; }
        public MirrorReflectionPolicy MirrorPolicy { get; }
        public MultiCameraTakeoverPolicy MultiCameraTakeover { get; }
        public CameraLayerPolicy CameraLayer { get; }
        public PropTrackPolicy PropTrack { get; }
        public EffectTrackPolicy EffectTrack { get; }
        public RendererTrackPolicy RendererTrack { get; }
        public FadeTrackPolicy FadeTrack { get; }
        public PostFilmColorPolicy PostFilmColor { get; }
        public AuthoredSpecialProp SpecialProp { get; }
        public AuthoredSpecialEffect SpecialEffect { get; }
        public IReadOnlyList<AuthoredPropWindowRule> PropWindowRules { get; }
        public IReadOnlyList<ExtraPropAttachment> ExtraProps { get; }
        public IReadOnlyList<LiveEffectDefinition> Effects { get; }
        public IReadOnlyList<LiveEffectAnchorRule> EffectAnchorRules { get; }
        public IReadOnlyList<LiveEffectStageObject> EffectStageObjects { get; }
        /// <summary>Shared clip tags for prop families authored as one animation set.</summary>
        public IReadOnlyList<PropClipFamilyRule> PropClipFamilies { get; }
        /// <summary>Body-clip costume suffixes stripped before the prop clip lookup.</summary>
        public IReadOnlyList<string> PropClipCostumeTags { get; }

        public LiveSongProfile(
            int musicId,
            string name,
            CameraAnchorMode anchorMode,
            CharaPosPolicy charaPos,
            CameraTracePolicy tracePolicy,
            TimescalePolicy timescale,
            PropClipResolutionPolicy propClipResolution,
            PropVisibilityMode propVisibility,
            MirrorReflectionPolicy mirrorPolicy,
            MultiCameraTakeoverPolicy multiCameraTakeover = MultiCameraTakeoverPolicy.AuthoredFullScreen,
            CameraLayerPolicy cameraLayer = CameraLayerPolicy.Authored,
            PropTrackPolicy propTrack = PropTrackPolicy.Authored,
            EffectTrackPolicy effectTrack = EffectTrackPolicy.Authored,
            RendererTrackPolicy rendererTrack = RendererTrackPolicy.Authored,
            FadeTrackPolicy fadeTrack = FadeTrackPolicy.Authored,
            PostFilmColorPolicy postFilmColor = PostFilmColorPolicy.Authored,
            AuthoredSpecialProp specialProp = null,
            AuthoredSpecialEffect specialEffect = null,
            IReadOnlyList<AuthoredPropWindowRule> propWindowRules = null,
            IReadOnlyList<ExtraPropAttachment> extraProps = null,
            IReadOnlyList<LiveEffectDefinition> effects = null,
            IReadOnlyList<LiveEffectAnchorRule> effectAnchorRules = null,
            IReadOnlyList<LiveEffectStageObject> effectStageObjects = null,
            IReadOnlyList<PropClipFamilyRule> propClipFamilies = null,
            IReadOnlyList<string> propClipCostumeTags = null)
        {
            MusicId = musicId;
            Name = name;
            AnchorMode = anchorMode;
            CharaPos = charaPos;
            TracePolicy = tracePolicy;
            Timescale = timescale;
            PropClipResolution = propClipResolution;
            PropVisibility = propVisibility;
            MirrorPolicy = mirrorPolicy;
            MultiCameraTakeover = multiCameraTakeover;
            CameraLayer = cameraLayer;
            PropTrack = propTrack;
            EffectTrack = effectTrack;
            RendererTrack = rendererTrack;
            FadeTrack = fadeTrack;
            PostFilmColor = postFilmColor;
            SpecialProp = specialProp;
            SpecialEffect = specialEffect;
            PropWindowRules = propWindowRules ?? Array.Empty<AuthoredPropWindowRule>();
            ExtraProps = extraProps ?? Array.Empty<ExtraPropAttachment>();
            Effects = effects ?? Array.Empty<LiveEffectDefinition>();
            EffectAnchorRules = effectAnchorRules ?? Array.Empty<LiveEffectAnchorRule>();
            EffectStageObjects = effectStageObjects ?? Array.Empty<LiveEffectStageObject>();
            PropClipFamilies = propClipFamilies ?? Array.Empty<PropClipFamilyRule>();
            PropClipCostumeTags = propClipCostumeTags ?? Array.Empty<string>();
        }

        /// <summary>
        /// Returns the shared clip tag of the prop family that governs the tag, or null when the
        /// song declares no family rule for it. Rules are evaluated in declaration order.
        /// </summary>
        public string ResolvePropClipFamilyTag(string propTag)
        {
            for (int i = 0; i < PropClipFamilies.Count; i++)
            {
                var rule = PropClipFamilies[i];
                if (rule.Matches(propTag))
                {
                    return rule.TargetTag;
                }
            }
            return null;
        }

        /// <summary>
        /// Returns the authored visibility windows for one character prop. A non-null result is
        /// the authored answer (an empty list means the prop is never visible); null means the
        /// song declares no window table and the prop stays visible.
        /// </summary>
        public List<Vector2> GetAuthoredPropWindows(int majorId, int charaIndex, string jointName)
        {
            for (int i = 0; i < PropWindowRules.Count; i++)
            {
                var rule = PropWindowRules[i];
                if (rule.Matches(majorId, charaIndex, jointName))
                {
                    return rule.CreateWindows();
                }
            }
            return PropWindowRules.Count > 0 ? new List<Vector2>() : null;
        }

        public static readonly LiveSongProfile Default = new LiveSongProfile(
            musicId: 0,
            name: "Default (Upstream)",
            anchorMode: CameraAnchorMode.InitialFrame0,
            charaPos: CharaPosPolicy.Baseline,
            tracePolicy: CameraTracePolicy.SmoothAlways,
            timescale: TimescalePolicy.Global,
            propClipResolution: PropClipResolutionPolicy.PermissiveFallback,
            propVisibility: PropVisibilityMode.AlwaysVisible,
            mirrorPolicy: MirrorReflectionPolicy.Default);

        public static readonly LiveSongProfile Song1001 = new LiveSongProfile(
            musicId: 1001,
            name: "Song 1001",
            anchorMode: CameraAnchorMode.CurrentFormation,
            charaPos: CharaPosPolicy.NoCharaPos,
            tracePolicy: CameraTracePolicy.SmoothAlways,
            timescale: TimescalePolicy.Global,
            propClipResolution: PropClipResolutionPolicy.PermissiveFallback,
            propVisibility: PropVisibilityMode.AlwaysVisible,
            mirrorPolicy: MirrorReflectionPolicy.Default);

        public static readonly LiveSongProfile Song1007 = new LiveSongProfile(
            musicId: 1007,
            name: "Song 1007",
            anchorMode: CameraAnchorMode.CurrentFormation,
            charaPos: CharaPosPolicy.NoCharaPos,
            tracePolicy: CameraTracePolicy.SmoothAlways,
            timescale: TimescalePolicy.Global,
            propClipResolution: PropClipResolutionPolicy.PermissiveFallback,
            propVisibility: PropVisibilityMode.AlwaysVisible,
            mirrorPolicy: MirrorReflectionPolicy.Default);

        public static readonly LiveSongProfile Song1156 = new LiveSongProfile(
            musicId: 1156,
            name: "Song 1156 (Mejiro Rush)",
            anchorMode: CameraAnchorMode.InitialFrame0,
            charaPos: CharaPosPolicy.Baseline,
            tracePolicy: CameraTracePolicy.SmoothAlways,
            timescale: TimescalePolicy.Global,
            propClipResolution: PropClipResolutionPolicy.PermissiveFallback,
            propVisibility: PropVisibilityMode.AuthoredWindows,
            mirrorPolicy: MirrorReflectionPolicy.Default,
            // Song 1156 authors 10 camera height-layer keys, but its accepted 33-checkpoint
            // matrix was captured before the height-layer compensation existed.
            cameraLayer: CameraLayerPolicy.Disabled,
            // Song 1156 authors "PropsFlags" visibility keys, but its accepted prop ledger was
            // captured before the prop tracks were declared.
            propTrack: PropTrackPolicy.Disabled,
            // Song 1156 authors its own effectList (bazooka/balloon), but the profile-declared
            // HeartConfetti group already stages the same bazooka prefabs and its accepted image
            // baseline predates the authored tracks.
            effectTrack: EffectTrackPolicy.Disabled,
            // Song 1156's only authored colour layer is a full-power white radial flash
            // (postFilm3Keys f=2646..2783) that the accepted image/sharpness baseline predates.
            postFilmColor: PostFilmColorPolicy.Disabled,
            specialProp: Song1156Data.Doll,
            specialEffect: Song1156Data.HeartConfetti,
            propWindowRules: Song1156Data.PropWindows);

        public static readonly LiveSongProfile Song1195 = new LiveSongProfile(
            musicId: 1195,
            name: "Song 1195 (Ryouran Embu)",
            anchorMode: CameraAnchorMode.InitialFrame0,
            charaPos: CharaPosPolicy.Baseline,
            tracePolicy: CameraTracePolicy.SmoothAlways,
            timescale: TimescalePolicy.Global,
            propClipResolution: PropClipResolutionPolicy.PermissiveFallback,
            propVisibility: PropVisibilityMode.AlwaysVisible,
            mirrorPolicy: MirrorReflectionPolicy.DrivenExternally,
            propClipCostumeTags: Song1195Data.CostumeTags);

        public static readonly LiveSongProfile Song1008 = new LiveSongProfile(
            musicId: 1008,
            name: "Song 1008",
            anchorMode: CameraAnchorMode.CurrentFormation,
            charaPos: CharaPosPolicy.NoCharaPos,
            tracePolicy: CameraTracePolicy.SmoothAlways,
            timescale: TimescalePolicy.Global,
            propClipResolution: PropClipResolutionPolicy.PermissiveFallback,
            propVisibility: PropVisibilityMode.AlwaysVisible,
            mirrorPolicy: MirrorReflectionPolicy.Default);

        public static readonly LiveSongProfile Song1009 = new LiveSongProfile(
            musicId: 1009,
            name: "Song 1009",
            anchorMode: CameraAnchorMode.CurrentFormation,
            charaPos: CharaPosPolicy.NoCharaPos,
            tracePolicy: CameraTracePolicy.SmoothAlways,
            timescale: TimescalePolicy.Global,
            propClipResolution: PropClipResolutionPolicy.PermissiveFallback,
            propVisibility: PropVisibilityMode.AlwaysVisible,
            mirrorPolicy: MirrorReflectionPolicy.Default);

        public static readonly LiveSongProfile Song1010 = new LiveSongProfile(
            musicId: 1010,
            name: "Song 1010",
            anchorMode: CameraAnchorMode.CurrentFormation,
            charaPos: CharaPosPolicy.NoCharaPos,
            tracePolicy: CameraTracePolicy.SmoothAlways,
            timescale: TimescalePolicy.Global,
            propClipResolution: PropClipResolutionPolicy.PermissiveFallback,
            propVisibility: PropVisibilityMode.AlwaysVisible,
            mirrorPolicy: MirrorReflectionPolicy.Default);

        public static readonly LiveSongProfile Song1025 = new LiveSongProfile(
            musicId: 1025,
            name: "Song 1025",
            anchorMode: CameraAnchorMode.CurrentFormation,
            charaPos: CharaPosPolicy.NoCharaPos,
            tracePolicy: CameraTracePolicy.SmoothAlways,
            timescale: TimescalePolicy.Global,
            propClipResolution: PropClipResolutionPolicy.PermissiveFallback,
            propVisibility: PropVisibilityMode.AlwaysVisible,
            mirrorPolicy: MirrorReflectionPolicy.Default);

        public static readonly LiveSongProfile Song1026 = new LiveSongProfile(
            musicId: 1026,
            name: "Song 1026",
            anchorMode: CameraAnchorMode.CurrentFormation,
            charaPos: CharaPosPolicy.NoCharaPos,
            tracePolicy: CameraTracePolicy.SmoothAlways,
            timescale: TimescalePolicy.Global,
            propClipResolution: PropClipResolutionPolicy.PermissiveFallback,
            propVisibility: PropVisibilityMode.AlwaysVisible,
            mirrorPolicy: MirrorReflectionPolicy.Default);

        public static readonly LiveSongProfile Song1027 = new LiveSongProfile(
            musicId: 1027,
            name: "Song 1027",
            anchorMode: CameraAnchorMode.CurrentFormation,
            charaPos: CharaPosPolicy.NoCharaPos,
            tracePolicy: CameraTracePolicy.SmoothAlways,
            timescale: TimescalePolicy.Global,
            propClipResolution: PropClipResolutionPolicy.PermissiveFallback,
            propVisibility: PropVisibilityMode.AlwaysVisible,
            mirrorPolicy: MirrorReflectionPolicy.Default);

        public static readonly LiveSongProfile Song1028 = new LiveSongProfile(
            musicId: 1028,
            name: "Song 1028",
            anchorMode: CameraAnchorMode.CurrentFormation,
            charaPos: CharaPosPolicy.NoCharaPos,
            tracePolicy: CameraTracePolicy.SmoothAlways,
            timescale: TimescalePolicy.Global,
            propClipResolution: PropClipResolutionPolicy.PermissiveFallback,
            propVisibility: PropVisibilityMode.AlwaysVisible,
            mirrorPolicy: MirrorReflectionPolicy.Default);

        public static readonly LiveSongProfile Song1030 = new LiveSongProfile(
            musicId: 1030,
            name: "Song 1030",
            anchorMode: CameraAnchorMode.CurrentFormation,
            charaPos: CharaPosPolicy.NoCharaPos,
            tracePolicy: CameraTracePolicy.SmoothAlways,
            timescale: TimescalePolicy.Global,
            propClipResolution: PropClipResolutionPolicy.PermissiveFallback,
            propVisibility: PropVisibilityMode.AlwaysVisible,
            mirrorPolicy: MirrorReflectionPolicy.Default);

        public static readonly LiveSongProfile Song1181 = new LiveSongProfile(
            musicId: 1181,
            name: "Song 1181 (Toresen Ramen Retsuden)",
            anchorMode: CameraAnchorMode.InitialFrame0,
            charaPos: CharaPosPolicy.Baseline,
            tracePolicy: CameraTracePolicy.SnapOnSeek,
            timescale: TimescalePolicy.DancersOnlyExcluded,
            propClipResolution: PropClipResolutionPolicy.StrictPropTag,
            propVisibility: PropVisibilityMode.AlwaysVisible,
            mirrorPolicy: MirrorReflectionPolicy.Default,
            // Song 1181 authors full-screen MultiCamera windows (bank 0, maskType=All) for the
            // ramen-shop cut-ins. The authored bank pose replaces the main camera track and its
            // fadeTime keys crossfade the bank image in and out.
            multiCameraTakeover: MultiCameraTakeoverPolicy.AuthoredFullScreen,
            // Song 1181 authors 114 camera height-layer keys (plus 6 multi-camera layer keys);
            // the authored layer blends the short/tall reference offsets, which is what the game
            // renders for its body sizes.
            cameraLayer: CameraLayerPolicy.Authored,
            // Song 1181 authors 8 "PropsFlags" visibility tracks (101 keys) paired with 8
            // propsAttachList tracks (66 keys): the authored keys drive the bowl, chopstick, cup,
            // strainer and phone props, including the frames that hand them between joints.
            propTrack: PropTrackPolicy.Authored,
            // Song 1181 authors 36 effectList tracks (464 keys): the shop steam/smoke, the ramen
            // close-up bursts and the concert finale fire/spark/smoke/bazooka tracks. The authored
            // keys drive every effect; the profile declares no effect group.
            effectTrack: EffectTrackPolicy.Authored,
            extraProps: Song1181Data.ExtraProps,
            effectStageObjects: Song1181Data.StageObjects,
            propClipFamilies: Song1181Data.ClipFamilies);

        /// <summary>Authored Song 1195 content: the sensu fan resolves its prop clips from body
        /// clips whose costume suffix must be stripped before the prop-tag lookup.</summary>
        private static class Song1195Data
        {
            public static readonly string[] CostumeTags = { "_sode_sensu", "_msode", "_sode" };
        }

        /// <summary>Authored Song 1156 content: the shared stuffed doll, the heart-confetti
        /// effect group and the hand-prop visibility windows of the street-square scenes.</summary>
        private static class Song1156Data
        {
            public static readonly AuthoredSpecialProp Doll = new AuthoredSpecialProp(
                name: "song1156_doll",
                majorId: 1259,
                minorId: 0,
                presenterSlot: 1,
                handoverSlot: 0,
                handoverFrame: 1875f,
                visibleStartFrame: 1716f,
                visibleEndFrame: 2706f,
                jointNames: new[] { "Hand_Attach_L", "Hand_Attach_R" },
                localPosition: Vector3.zero,
                localEuler: new Vector3(17.17f, 48.6f, 142.09f),
                localScale: new Vector3(3f, 3f, 3f));

            public static readonly AuthoredSpecialEffect HeartConfetti = new AuthoredSpecialEffect(
                name: "song1156_heart_effects",
                prefabs: new[]
                {
                    "3d/effect/live/pfb_eff_live_bazooka_24",
                    "3d/effect/live/pfb_eff_live_bazooka_25",
                    "3d/effect/live/pfb_eff_live_bazooka_26"
                },
                localPosition: new Vector3(0f, 0f, -8.7f),
                visibleStartFrame: 3780f,
                visibleEndFrame: 5800f);

            /// <summary>Hand-prop windows: the center holds its props late in the song, the
            /// presenter slots keep theirs across the doll handover window, and unmatched
            /// props are hidden for the whole performance.</summary>
            public static readonly AuthoredPropWindowRule[] PropWindows =
            {
                new AuthoredPropWindowRule(null, new[] { 0 },
                    new[] { new Vector2(2995f / 60f, 3400f / 60f) }, new[] { "Hand_Attach_L" }),
                new AuthoredPropWindowRule(null, new[] { 0 },
                    new[] { new Vector2(2890f / 60f, 3400f / 60f) }),
                new AuthoredPropWindowRule(null, new[] { 1, 2, 6, 7 },
                    new[] { new Vector2(1716f / 60f, 2706f / 60f) }),
            };
        }

        /// <summary>Authored Song 1181 content: extra props, prop clip families and the stage
        /// objects whose materials the live-effect pipeline repairs for URP.</summary>
        private static class Song1181Data
        {
            /// <summary>Shared clip tags: the ramen bowls (7018/7019/7020) share one authored
            /// animation family and the chopsticks fall back to the authored minor-5 clip.</summary>
            public static readonly PropClipFamilyRule[] ClipFamilies =
            {
                new PropClipFamilyRule("prop7018_00", "prop7018", "prop7019", "prop7020"),
                new PropClipFamilyRule("prop1183_05", "prop1183"),
            };

            /// <summary>Finale prop attachments: ramen bowl/chopsticks fallback for the NPC slots
            /// and the three dancer fans, in the authored attach order.</summary>
            public static readonly ExtraPropAttachment[] ExtraProps =
            {
                new ExtraPropAttachment(6, 7018, -1, true, attachedGroup: "bowl"),
                new ExtraPropAttachment(7, 7018, -1, true, attachedGroup: "bowl"),
                new ExtraPropAttachment(6, 1183, 5, true, attachedGroup: "chopsticks", minorFallback: true),
                new ExtraPropAttachment(0, 1181, 0, false,
                    prefab: "pfb_chr_prop1181_00", jointNames: new[] { "Hand_Attach_R" }),
                new ExtraPropAttachment(1, 1181, 1, false,
                    prefab: "pfb_chr_prop1181_01", jointNames: new[] { "Hand_Attach_R" }),
                new ExtraPropAttachment(2, 1181, 2, false,
                    prefab: "pfb_chr_prop1181_02", jointNames: new[] { "Hand_Attach_R" }),
            };

            public static readonly LiveEffectStageObject[] StageObjects =
            {
                new LiveEffectStageObject("pfb_env_live10151_petal000"),
                new LiveEffectStageObject("pfb_env_live10151_cutt000"),
                new LiveEffectStageObject("pfb_env_live10151_cutt001"),
            };
        }

        private static readonly Dictionary<int, LiveSongProfile> Registry = new Dictionary<int, LiveSongProfile>
        {
            { 1001, Song1001 },
            { 1007, Song1007 },
            { 1008, Song1008 },
            { 1009, Song1009 },
            { 1010, Song1010 },
            { 1025, Song1025 },
            { 1026, Song1026 },
            { 1027, Song1027 },
            { 1028, Song1028 },
            { 1030, Song1030 },
            { 1156, Song1156 },
            { 1195, Song1195 },
            { 1181, Song1181 },
        };

        /// <summary>
        /// Looks up the LiveSongProfile registered for a song. Returns Default if unregistered.
        /// </summary>
        public static LiveSongProfile For(int musicId)
        {
            if (musicId > 0 && Registry.TryGetValue(musicId, out var profile))
            {
                return profile;
            }
            return Default;
        }
    }
}
