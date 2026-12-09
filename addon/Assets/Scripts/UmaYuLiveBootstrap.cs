using System;
using System.Collections;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using Gallop.Live;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

/// <summary>
/// Command line entry point of the UmaYu Live bridge. Parses the arguments
/// passed by the UmaYu launcher (--data-path, --region, --music-id, --lineup,
/// --port), applies them as runtime-only Config overrides before the game
/// database is opened, and creates the persistent IPC host when bridge mode
/// is requested.
/// </summary>
public static class UmaYuLiveBootstrap
{
    public const int DefaultPort = 49513;

    /// <summary>True when at least one bridge argument was found on the command line.</summary>
    public static bool IpcEnabled { get; private set; }

    /// <summary>Loopback TCP port the IPC server listens on.</summary>
    public static int Port { get; private set; } = DefaultPort;

    /// <summary>Music id auto-booted once the live catalog finished loading; 0 = none.</summary>
    public static int BootMusicId { get; private set; }

    /// <summary>
    /// Boot lineup payload from --lineup: "chara:dress:head,…" triplets, one per stage
    /// slot in member order; null/empty = auto-fill like the vanilla viewer.
    /// </summary>
    public static string BootLineup { get; private set; }

    private static string _dataPathOverride;
    private static Region? _regionOverride;

    /// <summary>Target framerate requested by the UmaYu bridge (30 / 60 / 120).</summary>
    public static int TargetFps { get; private set; } = 60;

    /// <summary>Master switch for 3D stage karaoke lyrics display.</summary>
    public static bool LyricsEnabled { get; private set; } = true;

    /// <summary>Close-up camera distance from the center umamusume's face in FOV mode (meters).</summary>
    public static float FovDistance { get; set; } = 0.75f;

    /// <summary>Active post-processing color filter (UmaYu IPC bridge).</summary>
    public static string ColorFilter { get; set; } = "none";

    /// <summary>User brightness offset in EV applied on top of the color filter preset (UmaYu IPC bridge).</summary>
    public static float Brightness { get; set; } = 0f;

    /// <summary>User saturation offset applied on top of the color filter preset (UmaYu IPC bridge).</summary>
    public static float Saturation { get; set; } = 0f;

    /// <summary>User bloom intensity multiplier scaling stage glow effects (UmaYu IPC bridge).</summary>
    public static float BloomRate { get; set; } = 1f;

    /// <summary>User color depth / contrast offset applied on top of the color filter preset (UmaYu IPC bridge).</summary>
    public static float ColorDepth { get; set; } = 0f;
    public static string WindowMode { get; set; } = "windowed";

    /// <summary>Master audio mute for the live; session-wide so a song reload keeps the user's
    /// choice, re-applied by Director.Play() (UmaYu IPC bridge `set_mute` and the M shortcut).</summary>
    public static bool Muted { get; private set; }

    /// <summary>Environment variable that seeds the post-film colour-layer switch before the
    /// command line is parsed (backward-compatible diagnostic lever).</summary>
    private const string PostFilmColorEnvVariable = "UMAYU_POSTFILM";

    /// <summary>
    /// Master switch for the authored CUTT post-film colour/vignette layers
    /// (`postFilmKeys` / `postFilm2Keys` / `postFilm3Keys` and their MultiCamera banks). OFF by
    /// default: those layers stamp radial vignette masks that read as random circular artefacts on
    /// Live 3D songs. The UmaYu DevTools popup toggles it through `dev_set_postfilm_color`.
    /// </summary>
    public static bool PostFilmColorEnabled { get; private set; } = false;

    /// <summary>
    /// Sets <see cref="PostFilmColorEnabled"/> and refreshes the frame currently on screen, so the
    /// switch takes effect immediately even while playback is paused.
    /// </summary>
    public static void SetPostFilmColorEnabled(bool enabled)
    {
        PostFilmColorEnabled = enabled;
        PostFilmOverlayDriver.Instance?.ApplyColorLayersEnabledChange();
    }

    /// <summary>Mutes or unmutes the live audio; a running live applies it immediately.</summary>
    public static void SetMuted(bool muted)
    {
        Muted = muted;
        if (Director.instance != null) Director.instance.SetMuted(muted);
    }

    private static int _targetWidth = 1280;
    private static int _targetHeight = 720;
    private static int _resolutionWidth = 0;
    private static int _resolutionHeight = 0;
    private static bool _customWindowSizePassed = false;

    /// <summary>MSAA level requested by UmaYu: 0 = off, 2, 4, 8 or 16 (16 clamps to 8).</summary>
    public static int MsaaRequested { get; private set; } = 4;

    /// <summary>MSAA level actually in effect after the URP 8x clamp; echoed via `evt:state`.</summary>
    public static int MsaaEffective { get; private set; } = 4;

    private const float DefaultSmaaWeight = 0.75f;
    private const float DefaultFxaaWeight = 0.75f;
    private const float DefaultPlanarReflectionWeight = 0.45f;
    private const float DefaultSsgiWeight = 0.5f;
    private const float DefaultSsaoWeight = 0.5f;

    /// <summary>Whether SMAA is enabled (default OFF, JP fidelity baseline).</summary>
    public static bool SmaaEnabled { get; private set; }

    /// <summary>SMAA blend weight 0..1 (default 0.75); no renderer feature exists in Phase 1.</summary>
    public static float SmaaWeight { get; private set; } = DefaultSmaaWeight;

    /// <summary>Whether FXAA is enabled (default OFF, JP fidelity baseline).</summary>
    public static bool FxaaEnabled { get; private set; }

    /// <summary>FXAA blend weight 0..1 (default 0.75); no renderer feature exists in Phase 1.</summary>
    public static float FxaaWeight { get; private set; } = DefaultFxaaWeight;

    /// <summary>Whether planar reflection is enabled (default OFF, JP fidelity baseline).</summary>
    public static bool PlanarReflectionEnabled { get; private set; }

    /// <summary>Planar reflection weight 0..1 (default 0.45); no renderer feature exists in Phase 1.</summary>
    public static float PlanarReflectionWeight { get; private set; } = DefaultPlanarReflectionWeight;

    /// <summary>Whether screen-space global illumination is enabled (default OFF, JP fidelity baseline).</summary>
    public static bool SsgiEnabled { get; private set; }

    /// <summary>SSGI weight 0..1 (default 0.5); no renderer feature exists in Phase 1.</summary>
    public static float SsgiWeight { get; private set; } = DefaultSsgiWeight;

    /// <summary>Whether SSAO / contact shadows are enabled (default OFF, JP fidelity baseline).</summary>
    public static bool SsaoEnabled { get; private set; }

    /// <summary>SSAO weight 0..1 (default 0.5); no renderer feature exists in Phase 1.</summary>
    public static float SsaoWeight { get; private set; } = DefaultSsaoWeight;

    private static RenderPipelineAsset _msaaPipelineClone;

    /// <summary>
    /// Applies the requested MSAA level at runtime without touching any game file. The
    /// built-in pipeline (Global region keeps `renderPipelineAsset = null`) reads
    /// `QualitySettings.antiAliasing`; URP (Jp region) reads the pipeline asset's
    /// `msaaSampleCount`, so a one-time runtime clone of the active URP asset is mutated
    /// instead of the asset on disk. 16x is clamped to 8x (URP `MsaaQuality` limit). The
    /// viewer's own graphics pass may reassign the pipeline afterwards, so re-call this
    /// (e.g. when a live loads) to re-assert the requested level.
    /// </summary>
    public static void ApplyMsaa(int level)
    {
        level = MsaaClamp(level);
        MsaaRequested = level;
        MsaaEffective = level >= 16 ? 8 : level;

        try
        {
            // Built-in pipeline knob (also affects screenshots); harmless under URP.
            QualitySettings.antiAliasing = MsaaEffective;
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[UmaYuLive] MSAA QualitySettings failed: " + ex.Message);
        }

        try
        {
            var current = GraphicsSettings.renderPipelineAsset;
            if (current is UniversalRenderPipelineAsset)
            {
                // Re-clone when the viewer swapped the pipeline (region change or its own
                // graphics pass); otherwise keep mutating the existing runtime clone.
                if (_msaaPipelineClone == null || _msaaPipelineClone != current)
                {
                    if (_msaaPipelineClone != null)
                    {
                        UnityEngine.Object.Destroy(_msaaPipelineClone);
                    }
                    _msaaPipelineClone = UnityEngine.Object.Instantiate(current);
                    _msaaPipelineClone.name = current.name + "_UmaYuMsaa";
                }
                var urp = (UniversalRenderPipelineAsset)_msaaPipelineClone;
                urp.msaaSampleCount = MsaaEffective == 0 ? 1 : MsaaEffective;
                GraphicsSettings.renderPipelineAsset = _msaaPipelineClone;
            }
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[UmaYuLive] MSAA URP asset failed: " + ex.Message);
        }
    }

    /// <summary>
    /// Applies a partial anti-aliasing update: every argument may be null to leave that field
    /// unchanged. Phase 1 only stores the state (no SMAA/FXAA renderer feature exists yet), so
    /// the frame stays pixel-identical to the baseline until a later phase consumes it.
    /// </summary>
    public static void ApplyAntiAliasing(bool? smaaEnabled, float? smaaWeight, bool? fxaaEnabled, float? fxaaWeight)
    {
        if (smaaEnabled.HasValue) SmaaEnabled = smaaEnabled.Value;
        if (smaaWeight.HasValue) SmaaWeight = Clamp01(smaaWeight.Value);
        if (fxaaEnabled.HasValue) FxaaEnabled = fxaaEnabled.Value;
        if (fxaaWeight.HasValue) FxaaWeight = Clamp01(fxaaWeight.Value);
    }

    /// <summary>
    /// Applies a partial lighting-FX update: every argument may be null to leave that field
    /// unchanged. Planar reflection, SSGI and SSAO only store state in Phase 1; no renderer
    /// feature consumes them yet.
    /// </summary>
    public static void ApplyLightingFx(bool? planarReflectionEnabled, float? planarReflectionWeight, bool? ssgiEnabled, float? ssgiWeight, bool? ssaoEnabled, float? ssaoWeight)
    {
        if (planarReflectionEnabled.HasValue) PlanarReflectionEnabled = planarReflectionEnabled.Value;
        if (planarReflectionWeight.HasValue) PlanarReflectionWeight = Clamp01(planarReflectionWeight.Value);
        if (ssgiEnabled.HasValue) SsgiEnabled = ssgiEnabled.Value;
        if (ssgiWeight.HasValue) SsgiWeight = Clamp01(ssgiWeight.Value);
        if (ssaoEnabled.HasValue) SsaoEnabled = ssaoEnabled.Value;
        if (ssaoWeight.HasValue) SsaoWeight = Clamp01(ssaoWeight.Value);
    }

    /// <summary>Clamps a weight to 0..1; NaN is treated as 0 so a bad input can never poison state.</summary>
    private static float Clamp01(float v)
    {
        if (float.IsNaN(v)) return 0f;
        return Mathf.Clamp01(v);
    }

    /// <summary>
    /// Re-asserts the graphics state the post-processing chain needs once a live scene is set
    /// up: the URP asset must stay active (the viewer's graphics pass can clear it), HDR must
    /// be on and MSAA must match the requested level. The active pipeline and its
    /// post-processing settings are written to the structured trace so a rendering difference
    /// can be attributed to a pipeline setting. The built-in pipeline cannot evaluate the URP
    /// Volume stack, so that gap is reported instead of silently rendering without bloom or
    /// tonemapping.
    /// </summary>
    public static void ApplyLivePostProcessing()
    {
        ApplyMsaa(MsaaRequested);

        var urp = GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
        if (urp != null && !urp.supportsHDR)
        {
            urp.supportsHDR = true;
        }

        TraceLiveGraphics(urp);
    }

    /// <summary>Writes one FX trace line describing the pipeline a live renders through.</summary>
    private static void TraceLiveGraphics(UniversalRenderPipelineAsset urp)
    {
        Director director = Director.instance;
        int musicId = director != null ? director.MusicId : BootMusicId;
        double time = director != null ? director._liveCurrentTime : 0.0;

        var reason = new System.Text.StringBuilder(220);
        reason.Append("pipeline=").Append(urp != null ? urp.name : "BuiltIn");
        reason.Append(";hdr=").Append(urp != null && urp.supportsHDR ? "1" : "0");
        reason.Append(";msaa=").Append(QualitySettings.antiAliasing);
        reason.Append(";color_space=").Append(QualitySettings.activeColorSpace);
        if (urp != null)
        {
            reason.Append(";urp_msaa=").Append(urp.msaaSampleCount);
            reason.Append(";render_scale=").Append(
                urp.renderScale.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture));
            reason.Append(";depth_texture=").Append(urp.supportsCameraDepthTexture ? "1" : "0");
            reason.Append(";opaque_texture=").Append(urp.supportsCameraOpaqueTexture ? "1" : "0");
        }

        UmaYuTrace.Trace(
            UmaYuTrace.CategoryFx,
            musicId,
            time,
            "postFX",
            "live graphics",
            reason.ToString());

        if (urp == null)
        {
            Debug.LogWarning(
                "[UmaYuLive] Post-FX runs on the built-in pipeline: the URP Volume stack " +
                "(bloom, tonemapping, colour adjustments) cannot render.");
        }
    }

    /// <summary>Applies target framerate to Unity engine settings.</summary>
    public static void ApplyFps(int fps)
    {
        TargetFps = fps;
        QualitySettings.vSyncCount = 0;
        Application.targetFrameRate = fps;
        if (Config.Instance != null)
        {
            Config.Instance.TargetFrameRate = fps;
        }
    }

    /// <summary>
    /// The engine-side graphics state the race shadow pass takes over. Every field is a snapshot of
    /// what the process was using before the race, so leaving the race restores the Live 3D rig
    /// exactly instead of leaving a 140 m shadow distance and forced anisotropic filtering behind.
    /// </summary>
    public sealed class RaceGraphicsState
    {
        /// <summary>True while the race overrides are in effect.</summary>
        public bool Applied;

        /// <summary>Shadow distance the active pipeline uses during a race, in metres.</summary>
        public float ShadowDistance;

        /// <summary>Shadow cascade count the active pipeline uses during a race.</summary>
        public int ShadowCascades;

        /// <summary>True when the active pipeline supports soft shadows.</summary>
        public bool SoftShadows;

        /// <summary>Engine shadow quality during a race (`ShadowQuality` name).</summary>
        public string ShadowQuality = "Disable";

        /// <summary>Engine anisotropic filtering mode during a race.</summary>
        public string AnisotropicFiltering = "Disable";

        /// <summary>Engine texture mip limit during a race (0 = full resolution).</summary>
        public int MipmapLimit;

        /// <summary>Pipeline render scale during a race.</summary>
        public float RenderScale = 1f;

        /// <summary>Why the pass could not be applied, if it could not.</summary>
        public string Reason;

        private bool _saved;
        private UnityEngine.ShadowQuality _savedQuality;
        private float _savedDistance;
        private int _savedCascades;
        private AnisotropicFiltering _savedAnisotropic;
        private int _savedMipmapLimit;
        private float _savedPipelineDistance;
        private int _savedPipelineCascades;

        internal void Save(UniversalRenderPipelineAsset urp)
        {
            if (_saved) return;
            _savedQuality = QualitySettings.shadows;
            _savedDistance = QualitySettings.shadowDistance;
            _savedCascades = QualitySettings.shadowCascades;
            _savedAnisotropic = QualitySettings.anisotropicFiltering;
            _savedMipmapLimit = QualitySettings.globalTextureMipmapLimit;
            if (urp != null)
            {
                _savedPipelineDistance = urp.shadowDistance;
                _savedPipelineCascades = urp.shadowCascadeCount;
            }
            _saved = true;
        }

        internal void Restore(UniversalRenderPipelineAsset urp)
        {
            if (!_saved) return;
            QualitySettings.shadows = _savedQuality;
            QualitySettings.shadowDistance = _savedDistance;
            QualitySettings.shadowCascades = _savedCascades;
            QualitySettings.anisotropicFiltering = _savedAnisotropic;
            QualitySettings.globalTextureMipmapLimit = _savedMipmapLimit;
            if (urp != null)
            {
                urp.shadowDistance = _savedPipelineDistance;
                urp.shadowCascadeCount = _savedPipelineCascades;
            }
            _saved = false;
        }
    }

    /// <summary>Shadow distance a race casts across, in metres (a pack shot frames 40-150 m).</summary>
    private const float RaceShadowDistanceMetres = 140f;

    /// <summary>Cascades the race pipeline splits that distance into, for crisp near-field feet.</summary>
    private const int RaceShadowCascades = 4;

    /// <summary>Live race graphics state, read by `evt:race_ready.graphics`.</summary>
    public static RaceGraphicsState RaceGraphics { get; private set; } = new RaceGraphicsState();

    /// <summary>
    /// Applies the graphics state the race shadow pass needs and restores it on exit.
    ///
    /// Three settings are required together and none of them is a code path the race camera can
    /// imitate: `QualitySettings.shadows` is disabled on every authored quality level (so no light
    /// in the process casts at all), the pipeline's shadow distance is 50 m with one cascade (the
    /// pack-side and homestretch lenses sit farther than that), and the asset ships soft shadows
    /// off (which makes a toon silhouette cast a stair-stepped blob). The mutable pipeline values
    /// are set on the active runtime clone; the asset's soft-shadow flag ships enabled because URP
    /// exposes it with an internal setter only.
    ///
    /// The overrides are global, so Live 3D must see them undone: <see cref="RaceGraphicsState"/>
    /// snapshots every value and <c>false</c> restores it.
    /// </summary>
    public static void ApplyRaceGraphics(bool enable)
    {
        var state = RaceGraphics;
        try
        {
            if (enable)
            {
                if (state.Applied) return;
                // The MSAA pass owns the runtime pipeline clone; re-asserting it first guarantees the
                // shadow values are written to the asset the camera really renders through.
                ApplyMsaa(MsaaRequested);
                var urp = GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
                state.Save(urp);

                QualitySettings.shadows = UnityEngine.ShadowQuality.All;
                QualitySettings.shadowDistance = RaceShadowDistanceMetres;
                QualitySettings.shadowCascades = RaceShadowCascades;
                QualitySettings.anisotropicFiltering = AnisotropicFiltering.ForceEnable;
                // Global mip limit 0 keeps the turf at full resolution; a lower quality level ships 1.
                QualitySettings.globalTextureMipmapLimit = 0;

                if (urp != null)
                {
                    urp.shadowDistance = RaceShadowDistanceMetres;
                    urp.shadowCascadeCount = RaceShadowCascades;
                    urp.renderScale = 1f;
                    urp.supportsHDR = true;
                    state.ShadowDistance = urp.shadowDistance;
                    state.ShadowCascades = urp.shadowCascadeCount;
                    state.SoftShadows = urp.supportsSoftShadows;
                    state.RenderScale = urp.renderScale;
                }

                state.MipmapLimit = QualitySettings.globalTextureMipmapLimit;
                state.ShadowQuality = QualitySettings.shadows.ToString();
                state.AnisotropicFiltering = QualitySettings.anisotropicFiltering.ToString();
                state.Applied = true;
                state.Reason = urp == null ? "the active pipeline is not URP" : null;
                Debug.Log("[race] graphics: shadows " + state.ShadowQuality + ", distance "
                    + state.ShadowDistance.ToString("0.#", CultureInfo.InvariantCulture) + " m, "
                    + state.ShadowCascades + " cascades, soft " + (state.SoftShadows ? "on" : "off")
                    + ", aniso " + state.AnisotropicFiltering + ", mip limit " + state.MipmapLimit);
                return;
            }

            if (!state.Applied) return;
            var current = GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
            state.Restore(current);
            state.Applied = false;
            state.Reason = null;
        }
        catch (Exception ex)
        {
            state.Reason = ex.Message;
            Debug.LogWarning("[race] graphics pass failed: " + ex.Message);
        }
    }

    /// <summary>Toggles 3D lyrics visibility on the live stage.</summary>
    public static void SetLyricsEnabled(bool enabled)
    {
        LyricsEnabled = enabled;
        var liveUi = LiveViewerUI.Instance;
        if (liveUi != null && liveUi.LyricsText != null)
        {
            liveUi.LyricsText.gameObject.SetActive(enabled);
            Transform parent = liveUi.LyricsText.transform.parent;
            if (parent != null && parent.name.IndexOf("Lyrics", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                parent.gameObject.SetActive(enabled);
            }
        }
    }

    /// <summary>
    /// Strips all legacy green overlay controls, sliders and pop-up panels from the LiveScene Canvas,
    /// keeping only the stage view and the 3D lyrics subtitle text.
    /// </summary>
    public static void HideOverlayChrome(LiveViewerUI liveUi)
    {
        if (liveUi == null) return;

        Transform canvasTransform = null;
        if (liveUi.BottonUITransform != null && liveUi.BottonUITransform.parent != null)
        {
            canvasTransform = liveUi.BottonUITransform.parent;
        }
        else if (liveUi.LyricsText != null && liveUi.LyricsText.canvas != null)
        {
            canvasTransform = liveUi.LyricsText.canvas.transform;
        }

        if (canvasTransform != null)
        {
            for (int i = 0; i < canvasTransform.childCount; i++)
            {
                Transform child = canvasTransform.GetChild(i);
                if (child.name.IndexOf("Lyrics", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    child.gameObject.SetActive(LyricsEnabled);
                }
                else
                {
                    child.gameObject.SetActive(false);
                }
            }
        }

        if (liveUi.BottonUITransform != null)
        {
            liveUi.BottonUITransform.gameObject.SetActive(false);
        }
        if (liveUi.RecordingUI != null)
        {
            liveUi.RecordingUI.SetActive(false);
        }
        if (liveUi.LyricsText != null)
        {
            liveUi.LyricsText.gameObject.SetActive(LyricsEnabled);
        }
    }

    static UmaYuLiveBootstrap()
    {
        ParseArguments(Environment.GetCommandLineArgs());
    }

    private static void ParseArguments(string[] args)
    {
        ApplyPostFilmColorEnvironmentOverride();

        for (int i = 0; i + 1 < args.Length; i++)
        {
            string value = args[i + 1];
            switch (args[i])
            {
                case "--port":
                    Port = ParseInt(value, DefaultPort);
                    IpcEnabled = true;
                    break;
                case "--music-id":
                    BootMusicId = ParseInt(value, 0);
                    IpcEnabled = true;
                    break;
                case "--lineup":
                    BootLineup = value;
                    IpcEnabled = true;
                    break;
                case "--data-path":
                    _dataPathOverride = value;
                    IpcEnabled = true;
                    break;
                case "--region":
                    Region region;
                    if (Enum.TryParse(value, true, out region))
                    {
                        _regionOverride = region;
                        IpcEnabled = true;
                    }
                    break;
                case "--window-mode":
                    WindowMode = NormalizeWindowMode(value);
                    break;
                case "--window-size":
                    ParseWindowSize(value);
                    break;
                case "--resolution":
                    ParseResolution(value);
                    break;
                case "--msaa":
                    MsaaRequested = MsaaClamp(ParseInt(value, 4));
                    IpcEnabled = true;
                    break;
                case "--smaa-enabled":
                    SmaaEnabled = ParseBoolFlag(value, false);
                    IpcEnabled = true;
                    break;
                case "--smaa-weight":
                    SmaaWeight = ParseWeight01(value, DefaultSmaaWeight);
                    IpcEnabled = true;
                    break;
                case "--fxaa-enabled":
                    FxaaEnabled = ParseBoolFlag(value, false);
                    IpcEnabled = true;
                    break;
                case "--fxaa-weight":
                    FxaaWeight = ParseWeight01(value, DefaultFxaaWeight);
                    IpcEnabled = true;
                    break;
                case "--planar-reflection-enabled":
                    PlanarReflectionEnabled = ParseBoolFlag(value, false);
                    IpcEnabled = true;
                    break;
                case "--planar-reflection-weight":
                    PlanarReflectionWeight = ParseWeight01(value, DefaultPlanarReflectionWeight);
                    IpcEnabled = true;
                    break;
                case "--ssgi-enabled":
                    SsgiEnabled = ParseBoolFlag(value, false);
                    IpcEnabled = true;
                    break;
                case "--ssgi-weight":
                    SsgiWeight = ParseWeight01(value, DefaultSsgiWeight);
                    IpcEnabled = true;
                    break;
                case "--ssao-enabled":
                    SsaoEnabled = ParseBoolFlag(value, false);
                    IpcEnabled = true;
                    break;
                case "--ssao-weight":
                    SsaoWeight = ParseWeight01(value, DefaultSsaoWeight);
                    IpcEnabled = true;
                    break;
                case "--postfilm-color-enabled":
                    // CLI wins over UMAYU_POSTFILM: the launcher is the source of truth for a
                    // bridge session, so an explicit flag always decides the colour layers.
                    SetPostFilmColorEnabled(ParseBoolFlag(value, false));
                    IpcEnabled = true;
                    break;
            }
        }
        if (_resolutionWidth > 0 && _resolutionHeight > 0)
        {
            _targetWidth = _resolutionWidth;
            _targetHeight = _resolutionHeight;
            _customWindowSizePassed = true;
        }
    }

    /// <summary>Seeds <see cref="PostFilmColorEnabled"/> from <c>UMAYU_POSTFILM</c> before the
    /// command line: "1"/"true" enables, "0"/"false" disables, anything else keeps the OFF default.</summary>
    private static void ApplyPostFilmColorEnvironmentOverride()
    {
        string raw = Environment.GetEnvironmentVariable(PostFilmColorEnvVariable);
        if (string.IsNullOrEmpty(raw)) return;

        switch (raw.Trim().ToLowerInvariant())
        {
            case "1":
            case "true":
                PostFilmColorEnabled = true;
                break;
            case "0":
            case "false":
                PostFilmColorEnabled = false;
                break;
        }
    }

    private static void ParseWindowSize(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        string[] parts = text.ToLowerInvariant().Split('x');
        if (parts.Length == 2)
        {
            int w = ParseInt(parts[0], 0);
            int h = ParseInt(parts[1], 0);
            if (IsValidWindowPair(w, h))
            {
                _targetWidth = w;
                _targetHeight = h;
                _customWindowSizePassed = true;
                Debug.Log($"[UmaYuLive] Parsed --window-size: {w}x{h}");
            }
        }
    }

    private static void ParseResolution(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        string trimmed = text.Trim().ToLowerInvariant();
        if (trimmed == "auto" || trimmed == "0x0")
        {
            _resolutionWidth = 0;
            _resolutionHeight = 0;
            return;
        }
        string[] parts = trimmed.Split('x');
        if (parts.Length == 2)
        {
            int w = ParseInt(parts[0], 0);
            int h = ParseInt(parts[1], 0);
            if (IsValidWindowPair(w, h))
            {
                _resolutionWidth = w;
                _resolutionHeight = h;
                Debug.Log($"[UmaYuLive] Parsed --resolution: {w}x{h}");
            }
        }
    }

    private static string NormalizeWindowMode(string mode)
    {
        if (string.IsNullOrEmpty(mode)) return "windowed";
        mode = mode.Trim().ToLowerInvariant();
        if (mode == "borderless" || mode == "fullscreen")
            return mode;
        return "windowed";
    }

    public static bool IsValidWindowPair(int w, int h)
    {
        if (w < 320 || h < 180 || w > 7680 || h > 4320) return false;
        float aspect = (float)w / h;
        return aspect >= 0.9f && aspect <= 3.0f;
    }

    private static int ParseInt(string text, int fallback)
    {
        int value;
        return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value)
            ? value
            : fallback;
    }

    /// <summary>Parses a boolean launch flag: 1/true/on/yes enable, 0/false/off/no disable;
    /// anything else keeps the caller's fallback so a typo never flips a rendering toggle.</summary>
    private static bool ParseBoolFlag(string text, bool fallback)
    {
        if (string.IsNullOrEmpty(text)) return fallback;
        switch (text.Trim().ToLowerInvariant())
        {
            case "1":
            case "true":
            case "on":
            case "yes":
                return true;
            case "0":
            case "false":
            case "off":
            case "no":
                return false;
            default:
                return fallback;
        }
    }

    /// <summary>Parses a 0..1 weight: invariant-culture float parse, the caller's fallback on a
    /// parse failure or NaN, then clamped so out-of-range input cannot leak into the state.</summary>
    private static float ParseWeight01(string text, float fallback)
    {
        float value;
        if (!float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value))
            return fallback;
        if (float.IsNaN(value)) return fallback;
        return Mathf.Clamp01(value);
    }

    /// <summary>Snaps an arbitrary requested level to a valid 0/2/4/8/16 MSAA sample count
    /// (16 is kept for the echo and clamps to 8 when applied, the URP `MsaaQuality` limit).</summary>
    private static int MsaaClamp(int level)
    {
        return level >= 16 ? 16 : level >= 8 ? 8 : level >= 4 ? 4 : level >= 2 ? 2 : 0;
    }

    /// <summary>
    /// Called by UmaViewerMain.Awake right after the Config was constructed and
    /// before anything touches UmaDatabaseController, so the bridge can still
    /// decide which game folder and region the database reads from. The
    /// overrides are runtime-only and are never written back to Config.json.
    /// </summary>
    public static void ApplyCommandLineOverrides()
    {
        var config = Config.Instance;
        if (config == null) return;

        if (!string.IsNullOrEmpty(_dataPathOverride))
        {
            config.MainPath = _dataPathOverride;
        }
        if (_regionOverride.HasValue)
        {
            config.Region = _regionOverride.Value;
        }
        // UmaDatabaseController.SetDefaultGameRegion shows a blocking region popup
        // when the detected region differs from the config one; bridge launches are
        // explicitly told the region on the command line, so pre-answer the check.
        if (_regionOverride.HasValue || !string.IsNullOrEmpty(_dataPathOverride))
        {
            config.RegionDetectionPassed = true;
        }
    }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSplashScreen)]
    private static void OnBeforeSplashScreen()
    {
        UnityEngine.Rendering.SplashScreen.Stop(UnityEngine.Rendering.SplashScreen.StopBehavior.StopImmediate);
        if (IpcEnabled)
        {
            HideWindowForBackgroundPreload();
        }
    }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
    private static void CreateRuntimeHost()
    {
        if (!IpcEnabled) return;

        // Bridge mode keeps rendering while the window is not focused, so IPC-driven
        // automation (seek + screenshot verification) and background playback keep working.
        Application.runInBackground = true;

        if (WindowMode == "fullscreen")
        {
            Screen.fullScreenMode = FullScreenMode.ExclusiveFullScreen;
        }
        else if (WindowMode == "borderless")
        {
            Screen.fullScreenMode = FullScreenMode.FullScreenWindow;
        }
        else
        {
            Screen.fullScreenMode = FullScreenMode.Windowed;
        }

        // The IPC host is created before anything can fail so the bridge always
        // comes up even if a Win32 window call throws on some machine.
        ApplyMsaa(MsaaRequested);
        var host = new GameObject("UmaYuIpcHost");
        UnityEngine.Object.DontDestroyOnLoad(host);
        host.AddComponent<UmaYuIpcServer>();
        host.AddComponent<UmaYuLiveController>();
        host.AddComponent<UmaYuLiveDevTools>();
        host.AddComponent<UmaYuVideoRecorder>();

        HideWindowForBackgroundPreload();
    }

#if UNITY_STANDALONE_WIN
    private static IntPtr _cachedHwnd = IntPtr.Zero;
    private static int _savedStyle = 0;
    private static int _savedExStyle = 0;
    private static bool _isWindowHidden = false;
    private static bool _isWindowRevealed = false;
    /// <summary>
    /// Set while the first reveal still owes a front-raise after Unity's window-mode pass
    /// settles; cleared once that follow-up has fired.
    /// </summary>
    private static bool _pendingInitialFrontRaise = false;
    private static float _windowTransitionUntilRealtime = 0f;
    private static int _windowApplySeq = 0;

    public static bool IsWindowHidden => _isWindowHidden;
    public static bool IsWindowRevealed => _isWindowRevealed;
    public static bool IsTransitioning => Time.realtimeSinceStartup < _windowTransitionUntilRealtime;

    private const int GWL_STYLE = -16;
    private const int GWL_EXSTYLE = -20;

    private const int WS_OVERLAPPEDWINDOW = 0x00CF0000;
    private const int WS_POPUP = unchecked((int)0x80000000);
    private const int WS_VISIBLE = 0x10000000;
    private const int WS_MAXIMIZE = 0x01000000;

    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_LAYERED = 0x00080000;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_APPWINDOW = 0x00040000;

    private const uint LWA_ALPHA = 0x00000002;

    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_FRAMECHANGED = 0x0020;
    private const uint SWP_SHOWWINDOW = 0x0040;

    private const int SW_SHOWNORMAL = 1;
    private const int SW_RESTORE = 9;
    private const int SW_SHOW = 5;

    /// <summary>Insert the window above every non-topmost window.</summary>
    private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);

    /// <summary>Clear WS_EX_TOPMOST without moving the window in Z-order.</summary>
    private static readonly IntPtr HWND_NOTOPMOST = new IntPtr(-2);

    private const int SM_CXSCREEN = 0;
    private const int SM_CYSCREEN = 1;

    private const uint MONITOR_DEFAULTTONEAREST = 0x00000002;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetActiveWindow();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", EntryPoint = "FindWindowExW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr hWndParent, IntPtr hWndChildAfter, string lpszClass, string lpszWindow);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentProcessId();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetParent(IntPtr hWnd);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "GetWindowLong", SetLastError = true)]
    private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

    private static int GetWindowLong(IntPtr hWnd, int nIndex)
    {
        if (IntPtr.Size == 8)
            return (int)GetWindowLongPtr64(hWnd, nIndex);
        return GetWindowLong32(hWnd, nIndex);
    }

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", EntryPoint = "SetWindowLong", SetLastError = true)]
    private static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

    private static int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong)
    {
        if (IntPtr.Size == 8)
            return (int)SetWindowLongPtr64(hWnd, nIndex, (IntPtr)dwNewLong);
        return SetWindowLong32(hWnd, nIndex, dwNewLong);
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint crKey, byte bAlpha, uint dwFlags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;

        public int Width => Right - Left;
        public int Height => Bottom - Top;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool AdjustWindowRectEx(ref RECT lpRect, int dwStyle, bool bMenu, int dwExStyle);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", SetLastError = true)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll")]
    private static extern bool IsZoomed(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    private static void GetMonitorRects(IntPtr hwnd, out RECT rcMonitor, out RECT rcWork)
    {
        if (hwnd != IntPtr.Zero)
        {
            IntPtr monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            if (monitor != IntPtr.Zero)
            {
                MONITORINFO mi = new MONITORINFO { cbSize = Marshal.SizeOf(typeof(MONITORINFO)) };
                if (GetMonitorInfo(monitor, ref mi)
                    && mi.rcMonitor.Width > 0 && mi.rcMonitor.Height > 0)
                {
                    rcMonitor = mi.rcMonitor;
                    rcWork = (mi.rcWork.Width > 0 && mi.rcWork.Height > 0) ? mi.rcWork : mi.rcMonitor;
                    return;
                }
            }
        }

        int sw = GetSystemMetrics(SM_CXSCREEN);
        int sh = GetSystemMetrics(SM_CYSCREEN);
        if (sw <= 0) sw = 1920;
        if (sh <= 0) sh = 1080;
        rcMonitor = new RECT { Left = 0, Top = 0, Right = sw, Bottom = sh };
        rcWork = rcMonitor;
    }

    private static void ComputeOuterSizeForClient(
        int clientW, int clientH, int style, int exStyle, out int outerW, out int outerH)
    {
        int calcStyle = (style & ~(WS_POPUP | WS_MAXIMIZE)) | WS_OVERLAPPEDWINDOW;
        int calcExStyle = exStyle & ~(WS_EX_TOOLWINDOW | WS_EX_LAYERED | WS_EX_TRANSPARENT);
        RECT r = new RECT { Left = 0, Top = 0, Right = clientW, Bottom = clientH };
        if (AdjustWindowRectEx(ref r, calcStyle, false, calcExStyle))
        {
            outerW = Math.Max(clientW, r.Width);
            outerH = Math.Max(clientH, r.Height);
        }
        else
        {
            outerW = clientW;
            outerH = clientH;
        }
    }

    private static void ComputeWindowChromeThickness(int style, int exStyle, out int chromeW, out int chromeH)
    {
        ComputeOuterSizeForClient(100, 100, style, exStyle, out int outerW, out int outerH);
        chromeW = Math.Max(0, outerW - 100);
        chromeH = Math.Max(0, outerH - 100);
    }

    /// <summary>
    /// Validates (reqW, reqH) as a pair (rejecting abnormal or extreme-aspect sizes together)
    /// and proportionally scales down if client size plus window chrome exceeds the monitor work area.
    /// </summary>
    private static void ComputeSafeWindowedClientSize(
        int reqW, int reqH, RECT workArea, int style, int exStyle, out int safeW, out int safeH)
    {
        int w = reqW;
        int h = reqH;
        if (!IsValidWindowPair(w, h))
        {
            w = 1280;
            h = 720;
        }

        ComputeWindowChromeThickness(style, exStyle, out int chromeW, out int chromeH);
        int workW = Math.Max(640, workArea.Width);
        int workH = Math.Max(360, workArea.Height);
        int maxClientW = Math.Max(320, workW - chromeW);
        int maxClientH = Math.Max(180, workH - chromeH);

        if (w > maxClientW || h > maxClientH)
        {
            float scale = Mathf.Min((float)maxClientW / w, (float)maxClientH / h);
            w = Math.Max(320, Mathf.RoundToInt(w * scale));
            h = Math.Max(180, Mathf.RoundToInt(h * scale));
        }

        safeW = w;
        safeH = h;
    }

    /// <summary>
    /// Finds the Unity render window of this process without any delegate, so it
    /// stays IL2CPP AOT safe. Pass 1 walks the well-known "UnityWndClass" windows;
    /// pass 2 falls back to any top-level window owned by the current process.
    /// </summary>
    public static IntPtr FindMainWindowHandle()
    {
        if (_cachedHwnd != IntPtr.Zero) return _cachedHwnd;

        uint currentPid = GetCurrentProcessId();
        IntPtr found = IntPtr.Zero;
        uint pid;

        IntPtr hwnd = IntPtr.Zero;
        while ((hwnd = FindWindowEx(IntPtr.Zero, hwnd, "UnityWndClass", null)) != IntPtr.Zero)
        {
            GetWindowThreadProcessId(hwnd, out pid);
            if (pid == currentPid)
            {
                found = hwnd;
                break;
            }
        }

        if (found == IntPtr.Zero)
        {
            hwnd = IntPtr.Zero;
            while ((hwnd = FindWindowEx(IntPtr.Zero, hwnd, null, null)) != IntPtr.Zero)
            {
                GetWindowThreadProcessId(hwnd, out pid);
                if (pid == currentPid && GetParent(hwnd) == IntPtr.Zero)
                {
                    found = hwnd;
                    break;
                }
            }
        }

        if (found == IntPtr.Zero)
        {
            found = GetActiveWindow();
        }
        if (found == IntPtr.Zero)
        {
            found = GetForegroundWindow();
        }

        _cachedHwnd = found;
        return _cachedHwnd;
    }

    public static void HideWindowForBackgroundPreload()
    {
        if (_isWindowHidden || _isWindowRevealed) return;

        try
        {
            IntPtr hwnd = FindMainWindowHandle();
            if (hwnd == IntPtr.Zero) return;

            _savedExStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
            _savedStyle = GetWindowLong(hwnd, GWL_STYLE);

            if (!_customWindowSizePassed && !IsValidWindowPair(_targetWidth, _targetHeight))
            {
                RECT clientRect;
                if (GetClientRect(hwnd, out clientRect) && IsValidWindowPair(clientRect.Width, clientRect.Height))
                {
                    _targetWidth = clientRect.Width;
                    _targetHeight = clientRect.Height;
                }
                else
                {
                    _targetWidth = 1280;
                    _targetHeight = 720;
                }
            }

            // Alpha = 0 + tool window + click-through makes the window fully
            // invisible and taskbar-free while the D3D11 flip-model swapchain
            // keeps rendering at full speed on the active monitor.
            int newExStyle = _savedExStyle | WS_EX_TOOLWINDOW | WS_EX_LAYERED | WS_EX_TRANSPARENT;
            newExStyle &= ~WS_EX_APPWINDOW;
            SetWindowLong(hwnd, GWL_EXSTYLE, newExStyle);

            SetLayeredWindowAttributes(hwnd, 0, 0, LWA_ALPHA);

            GetMonitorRects(hwnd, out _, out RECT rcWork);
            ComputeSafeWindowedClientSize(
                _targetWidth, _targetHeight, rcWork, _savedStyle, _savedExStyle,
                out int safeW, out int safeH);
            ComputeOuterSizeForClient(safeW, safeH, _savedStyle, _savedExStyle, out int outerW, out int outerH);
            int posX = rcWork.Left + Math.Max(0, (rcWork.Width - outerW) / 2);
            int posY = rcWork.Top + Math.Max(0, (rcWork.Height - outerH) / 2);
            SetWindowPos(hwnd, IntPtr.Zero, posX, posY, outerW, outerH,
                SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);

            _isWindowHidden = true;
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[UmaYuLive] background-preload window hide failed: " + ex.Message);
        }
    }

    public static void RevealLiveWindow()
    {
        // Already revealed: the user re-opened the window (▶ 3D Live again, a re-attach, or the
        // same song reloaded) while another window covered it. Re-raise instead of returning, so
        // the request never looks ignored.
        if (_isWindowRevealed)
        {
            BringLiveWindowToFront();
            return;
        }

        try
        {
            IntPtr hwnd = FindMainWindowHandle();
            if (hwnd == IntPtr.Zero) return;

            int baseExStyle = _savedExStyle != 0 ? _savedExStyle : GetWindowLong(hwnd, GWL_EXSTYLE);
            int exStyle = baseExStyle & ~(WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT);
            exStyle |= WS_EX_APPWINDOW | WS_EX_LAYERED;
            SetWindowLong(hwnd, GWL_EXSTYLE, exStyle);

            SetLayeredWindowAttributes(hwnd, 0, 255, LWA_ALPHA);

            int normalExStyle = exStyle & ~WS_EX_LAYERED;
            SetWindowLong(hwnd, GWL_EXSTYLE, normalExStyle);

            // Show with SW_SHOWNORMAL rather than SW_RESTORE so Windows does not restore
            // a stale maximized placement from a prior session.
            ShowWindow(hwnd, SW_SHOWNORMAL);

            _isWindowRevealed = true;
            _isWindowHidden = false;

            // The window mode comes first: `ApplyWindowMode` calls `Screen.SetResolution` and
            // `SetWindowPos(SWP_NOZORDER)`, which can re-stack the window behind whatever owns the
            // foreground, so raising afterwards is what makes the reveal stick.
            _pendingInitialFrontRaise = true;
            ApplyWindowMode(WindowMode);
            BringLiveWindowToFront();
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[UmaYuLive] live window reveal failed: " + ex.Message);
        }
    }

    /// <summary>
    /// Raises the live window above every normal window and hands it the keyboard, without
    /// leaving it permanently topmost.
    /// </summary>
    /// <remarks>
    /// Unity reveals its window from a background process, so Windows' foreground lock denies
    /// <c>SetForegroundWindow</c> and the window stays buried behind the app the user switched to
    /// during the preload. A <c>HWND_TOPMOST</c> → <c>HWND_NOTOPMOST</c> pulse re-stacks the
    /// window above all normal windows through DWM (which the lock does not block) and then clears
    /// <c>WS_EX_TOPMOST</c>, so Alt-Tab and clicking another app behave normally afterwards.
    /// </remarks>
    public static void BringLiveWindowToFront()
    {
        try
        {
            IntPtr hwnd = FindMainWindowHandle();
            if (hwnd == IntPtr.Zero || _isWindowHidden) return;

            if (IsIconic(hwnd))
            {
                ShowWindow(hwnd, SW_RESTORE);
            }
            else
            {
                ShowWindow(hwnd, SW_SHOW);
            }

            SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
            SetWindowPos(hwnd, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
            BringWindowToTop(hwnd);
            SetForegroundWindow(hwnd);
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[UmaYuLive] live window front-raise failed: " + ex.Message);
        }
    }

    /// <summary>
    /// Computes the target render width and height for the active window mode and resolution preset.
    /// </summary>
    private static void ResolveTargetRenderSize(
        string mode, RECT rcMonitor, RECT rcWork, int style, int exStyle, out int renderW, out int renderH)
    {
        if (mode == "windowed")
        {
            ComputeSafeWindowedClientSize(
                _targetWidth, _targetHeight, rcWork, style, exStyle, out renderW, out renderH);
            return;
        }

        int monW = Math.Max(640, rcMonitor.Width);
        int monH = Math.Max(360, rcMonitor.Height);
        if (_resolutionWidth > 0 && _resolutionHeight > 0 && IsValidWindowPair(_resolutionWidth, _resolutionHeight))
        {
            renderW = _resolutionWidth;
            renderH = _resolutionHeight;
        }
        else
        {
            renderW = monW;
            renderH = monH;
        }
    }

    /// <summary>
    /// Applies a render resolution preset (0x0 = auto) and re-applies the active window mode.
    /// </summary>
    public static void ApplyResolution(int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            _resolutionWidth = 0;
            _resolutionHeight = 0;
            _targetWidth = 1280;
            _targetHeight = 720;
            _customWindowSizePassed = false;
        }
        else if (IsValidWindowPair(width, height))
        {
            _resolutionWidth = width;
            _resolutionHeight = height;
            _targetWidth = width;
            _targetHeight = height;
            _customWindowSizePassed = true;
        }
        else
        {
            Debug.LogWarning($"[UmaYuLive] Ignoring invalid resolution {width}x{height}");
            return;
        }

        ApplyWindowMode(WindowMode);
    }

    /// <summary>
    /// Returns the effective active render dimensions for evt:state reporting.
    /// </summary>
    public static void GetEffectiveRenderSize(out int renderW, out int renderH)
    {
        if (_isWindowRevealed && !IsTransitioning && Screen.width >= 320 && Screen.height >= 180)
        {
            renderW = Screen.width;
            renderH = Screen.height;
            return;
        }

        IntPtr hwnd = FindMainWindowHandle();
        GetMonitorRects(hwnd, out RECT rcMonitor, out RECT rcWork);
        int style = _savedStyle != 0 ? _savedStyle : WS_OVERLAPPEDWINDOW;
        int exStyle = _savedExStyle != 0 ? _savedExStyle : WS_EX_APPWINDOW;
        ResolveTargetRenderSize(WindowMode, rcMonitor, rcWork, style, exStyle, out renderW, out renderH);
    }

    /// <summary>
    /// Changes the window display mode (windowed, borderless, fullscreen) at runtime.
    /// </summary>
    public static void ApplyWindowMode(string mode)
    {
        mode = NormalizeWindowMode(mode);
        WindowMode = mode;
        _windowTransitionUntilRealtime = Time.realtimeSinceStartup + 0.6f;
        int applySeq = ++_windowApplySeq;

        try
        {
            IntPtr hwnd = FindMainWindowHandle();
            GetMonitorRects(hwnd, out RECT rcMonitor, out RECT rcWork);
            int monW = Math.Max(640, rcMonitor.Width);
            int monH = Math.Max(360, rcMonitor.Height);

            if (mode == "fullscreen")
            {
                ResolveTargetRenderSize(mode, rcMonitor, rcWork, 0, 0, out int fsW, out int fsH);
                Debug.Log($"[UmaYuLive] ApplyWindowMode fullscreen: {fsW}x{fsH}");
                Screen.SetResolution(fsW, fsH, FullScreenMode.ExclusiveFullScreen);
            }
            else if (mode == "borderless")
            {
                ResolveTargetRenderSize(mode, rcMonitor, rcWork, 0, 0, out int blW, out int blH);
                if (hwnd != IntPtr.Zero && _isWindowRevealed)
                {
                    if (IsZoomed(hwnd))
                    {
                        ShowWindow(hwnd, SW_SHOWNORMAL);
                    }
                    int style = GetWindowLong(hwnd, GWL_STYLE);
                    style &= ~(WS_OVERLAPPEDWINDOW | WS_MAXIMIZE);
                    style |= WS_POPUP | WS_VISIBLE;
                    SetWindowLong(hwnd, GWL_STYLE, style);

                    SetWindowPos(hwnd, IntPtr.Zero, rcMonitor.Left, rcMonitor.Top, monW, monH,
                        SWP_NOZORDER | SWP_FRAMECHANGED | SWP_SHOWWINDOW);
                }
                Debug.Log($"[UmaYuLive] ApplyWindowMode borderless: {blW}x{blH} (frame {monW}x{monH})");
                Screen.SetResolution(blW, blH, FullScreenMode.FullScreenWindow);
            }
            else // "windowed"
            {
                int baseStyle = _savedStyle != 0 ? _savedStyle
                    : (hwnd != IntPtr.Zero ? GetWindowLong(hwnd, GWL_STYLE) : WS_OVERLAPPEDWINDOW);
                int targetStyle = (baseStyle & ~(WS_POPUP | WS_MAXIMIZE)) | WS_OVERLAPPEDWINDOW | WS_VISIBLE;
                int exStyle = hwnd != IntPtr.Zero ? GetWindowLong(hwnd, GWL_EXSTYLE) : WS_EX_APPWINDOW;
                exStyle &= ~(WS_EX_TOOLWINDOW | WS_EX_LAYERED | WS_EX_TRANSPARENT);

                ComputeSafeWindowedClientSize(
                    _targetWidth, _targetHeight, rcWork, targetStyle, exStyle,
                    out int clientW, out int clientH);
                _targetWidth = clientW;
                _targetHeight = clientH;

                Debug.Log($"[UmaYuLive] ApplyWindowMode windowed: {clientW}x{clientH}");
                Screen.SetResolution(clientW, clientH, FullScreenMode.Windowed);

                if (hwnd != IntPtr.Zero && _isWindowRevealed)
                {
                    if (IsZoomed(hwnd))
                    {
                        ShowWindow(hwnd, SW_SHOWNORMAL);
                    }
                    SetWindowLong(hwnd, GWL_STYLE, targetStyle);

                    ComputeOuterSizeForClient(clientW, clientH, targetStyle, exStyle, out int outerW, out int outerH);
                    int posX = rcWork.Left + Math.Max(0, (rcWork.Width - outerW) / 2);
                    int posY = rcWork.Top + Math.Max(0, (rcWork.Height - outerH) / 2);

                    SetWindowPos(hwnd, IntPtr.Zero, posX, posY, outerW, outerH,
                        SWP_NOZORDER | SWP_FRAMECHANGED | SWP_SHOWWINDOW);
                }
            }

            if (hwnd != IntPtr.Zero && _isWindowRevealed && UmaYuIpcServer.Instance != null)
            {
                UmaYuIpcServer.Instance.StartCoroutine(VerifyWindowModeNextFrame(applySeq, mode));
            }
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[UmaYuLive] ApplyWindowMode failed: " + ex.Message);
        }
    }

    private static IEnumerator VerifyWindowModeNextFrame(int seq, string expectedMode)
    {
        yield return null;
        // Consume the initial-reveal latch first, so a superseded pass can never leave it armed
        // and raise the window on some unrelated later verification.
        bool initialRaise = _pendingInitialFrontRaise;
        _pendingInitialFrontRaise = false;
        if (seq != _windowApplySeq || !_isWindowRevealed || WindowMode != expectedMode)
            yield break;

        IntPtr hwnd = FindMainWindowHandle();
        if (hwnd == IntPtr.Zero || IsIconic(hwnd))
            yield break;

        GetMonitorRects(hwnd, out RECT rcMonitor, out RECT rcWork);
        if (expectedMode == "borderless")
        {
            int monW = Math.Max(640, rcMonitor.Width);
            int monH = Math.Max(360, rcMonitor.Height);
            int style = GetWindowLong(hwnd, GWL_STYLE);
            bool styleMismatch = (style & WS_OVERLAPPEDWINDOW) != 0 || (style & WS_POPUP) == 0;
            RECT wr;
            bool rectMismatch = !GetWindowRect(hwnd, out wr)
                || Math.Abs(wr.Left - rcMonitor.Left) > 2
                || Math.Abs(wr.Top - rcMonitor.Top) > 2
                || Math.Abs(wr.Width - monW) > 2
                || Math.Abs(wr.Height - monH) > 2;

            if (styleMismatch || rectMismatch)
            {
                style &= ~(WS_OVERLAPPEDWINDOW | WS_MAXIMIZE);
                style |= WS_POPUP | WS_VISIBLE;
                SetWindowLong(hwnd, GWL_STYLE, style);
                SetWindowPos(hwnd, IntPtr.Zero, rcMonitor.Left, rcMonitor.Top, monW, monH,
                    SWP_NOZORDER | SWP_FRAMECHANGED | SWP_NOACTIVATE);
                if (_resolutionWidth > 0 && _resolutionHeight > 0 && IsValidWindowPair(_resolutionWidth, _resolutionHeight))
                {
                    Screen.SetResolution(_resolutionWidth, _resolutionHeight, FullScreenMode.FullScreenWindow);
                }
            }
        }
        else if (expectedMode == "windowed" && !IsZoomed(hwnd))
        {
            int style = GetWindowLong(hwnd, GWL_STYLE);
            int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE) & ~(WS_EX_TOOLWINDOW | WS_EX_LAYERED | WS_EX_TRANSPARENT);
            bool styleMismatch = (style & WS_POPUP) != 0 || (style & WS_OVERLAPPEDWINDOW) != WS_OVERLAPPEDWINDOW;
            ComputeSafeWindowedClientSize(
                _targetWidth, _targetHeight, rcWork, style, exStyle,
                out int clientW, out int clientH);
            RECT cr;
            bool sizeMismatch = !GetClientRect(hwnd, out cr)
                || Math.Abs(cr.Width - clientW) > 2
                || Math.Abs(cr.Height - clientH) > 2;

            if (styleMismatch || sizeMismatch)
            {
                int targetStyle = (style & ~(WS_POPUP | WS_MAXIMIZE)) | WS_OVERLAPPEDWINDOW | WS_VISIBLE;
                SetWindowLong(hwnd, GWL_STYLE, targetStyle);
                ComputeOuterSizeForClient(clientW, clientH, targetStyle, exStyle, out int outerW, out int outerH);
                int posX = rcWork.Left + Math.Max(0, (rcWork.Width - outerW) / 2);
                int posY = rcWork.Top + Math.Max(0, (rcWork.Height - outerH) / 2);
                SetWindowPos(hwnd, IntPtr.Zero, posX, posY, outerW, outerH,
                    SWP_NOZORDER | SWP_FRAMECHANGED | SWP_NOACTIVATE);
            }
        }

        // The corrective `SetWindowPos` above runs with SWP_NOZORDER, so it can leave the window
        // behind the foreground app: re-raise it once on the initial reveal sequence only.
        if (initialRaise)
        {
            BringLiveWindowToFront();
        }
    }

    /// <summary>
    /// True only when the window is revealed in stable windowed mode (not minimized,
    /// maximized, or mid-transition) so window_w/window_h reporting is safe.
    /// </summary>
    public static bool CanRecordWindowSize()
    {
        if (!_isWindowRevealed || WindowMode != "windowed" || IsTransitioning)
            return false;
        if (Screen.fullScreenMode != FullScreenMode.Windowed)
            return false;

        IntPtr hwnd = FindMainWindowHandle();
        if (hwnd == IntPtr.Zero || IsZoomed(hwnd) || IsIconic(hwnd))
            return false;

        return IsValidWindowPair(Screen.width, Screen.height);
    }

    /// <summary>
    /// Records the current window client dimensions if the live window is active and in stable windowed mode.
    /// </summary>
    public static void RecordCurrentWindowSize()
    {
        if (CanRecordWindowSize())
        {
            _targetWidth = Screen.width;
            _targetHeight = Screen.height;
        }
    }
#else
    public static bool IsWindowHidden => false;
    public static bool IsWindowRevealed => true;
    public static bool IsTransitioning => false;
    public static bool CanRecordWindowSize() => WindowMode == "windowed" && IsValidWindowPair(Screen.width, Screen.height);
    public static void HideWindowForBackgroundPreload() {}
    public static void RevealLiveWindow() {}
    public static void BringLiveWindowToFront() {}
    public static void RecordCurrentWindowSize() {}
    public static void ApplyWindowMode(string mode)
    {
        mode = NormalizeWindowMode(mode);
        WindowMode = mode;
        if (mode == "fullscreen")
            Screen.fullScreenMode = FullScreenMode.ExclusiveFullScreen;
        else if (mode == "borderless")
            Screen.fullScreenMode = FullScreenMode.FullScreenWindow;
        else
            Screen.fullScreenMode = FullScreenMode.Windowed;
    }
    public static void ApplyResolution(int width, int height)
    {
        int w = width > 0 && IsValidWindowPair(width, height) ? width : (WindowMode == "windowed" ? 1280 : Screen.currentResolution.width);
        int h = width > 0 && IsValidWindowPair(width, height) ? height : (WindowMode == "windowed" ? 720 : Screen.currentResolution.height);
        Screen.SetResolution(Math.Max(320, w), Math.Max(180, h), Screen.fullScreenMode);
    }
    public static void GetEffectiveRenderSize(out int renderW, out int renderH)
    {
        renderW = Screen.width;
        renderH = Screen.height;
    }
#endif
}

/// <summary>
/// Drives the UmaViewer live pipeline on behalf of IPC commands: waits for the
/// start-up catalog coroutine, auto-boots the requested song, sequences song
/// switching (exit current live, wait for the scene to unload, load the next
/// one) and reports lifecycle events back to the IPC server.
/// </summary>
public class UmaYuLiveController : MonoBehaviour
{
    /// <summary>One stage slot requested by UmaYu (set_lineup / --lineup).</summary>
    public sealed class LineupSlot
    {
        public int Pos;
        public int CharaId;
        public int DressId;
        public int HeadId;
    }

    private enum BridgeState
    {
        WaitingCatalog,
        Idle,
        ExitingLive,
        LoadingSong,
        Live
    }

    private BridgeState _state = BridgeState.WaitingCatalog;
    private UmaYuIpcServer _server;
    private LiveEntry _pendingLive;
    private int _loadingMusicId;
    private int? _pendingRequestId;
    private bool _directorSeen;
    private List<LineupSlot> _lineup;
    private List<LineupSlot> _appliedLineup;

    /// <summary>True while a live is loaded and its timeline clock is initialized.</summary>
    public bool IsLiveActive
    {
        get
        {
            var director = Director.instance;
            return director != null && director._isLiveSetup;
        }
    }

    private void Start()
    {
        _server = GetComponent<UmaYuIpcServer>();
        _lineup = ParseBootLineup();

        // Live playback shortcuts (Space, 0-9, arrows, M, L, C, F11, F12) follow the Unity
        // window's focus; the component self-gates on an active live behind the IPC controller.
        if (GetComponent<UmaYuLiveShortcuts>() == null)
        {
            gameObject.AddComponent<UmaYuLiveShortcuts>();
        }
    }

    private void Update()
    {
        if (UmaYuLiveBootstrap.IpcEnabled && !UmaYuLiveBootstrap.IsWindowRevealed && !UmaYuLiveBootstrap.IsWindowHidden)
        {
            UmaYuLiveBootstrap.HideWindowForBackgroundPreload();
        }

        try
        {
            UpdateStateMachine();
        }
        catch (Exception ex)
        {
            _state = BridgeState.Idle;
            _server.ReportError(_pendingRequestId, "internal_error", ex.Message);
        }
    }

    private void UpdateStateMachine()
    {
        switch (_state)
        {
            case BridgeState.WaitingCatalog:
                if (IsCatalogLoaded())
                {
                    _state = BridgeState.Idle;
                    if (UmaYuLiveBootstrap.BootMusicId > 0)
                    {
                        string error = LoadSong(UmaYuLiveBootstrap.BootMusicId, null);
                        if (error != null)
                        {
                            _server.ReportError(null, error,
                                "boot music " + UmaYuLiveBootstrap.BootMusicId + " failed: " + error);
                        }
                    }
                }
                break;

            case BridgeState.ExitingLive:
                // Leaving the live scene destroys ViewerMain with it and the
                // reloaded Version2 scene restarts the whole catalog coroutine,
                // so the next load must wait for the catalog to be ready again.
                if (Director.instance == null && IsCatalogLoaded())
                {
                    BeginLoad(_pendingLive, _pendingRequestId);
                }
                break;

            case BridgeState.LoadingSong:
                var director = Director.instance;
                if (director == null)
                {
                    if (_directorSeen)
                    {
                        _state = BridgeState.Idle;
                        _server.ReportError(_pendingRequestId, "load_failed",
                            "live scene was closed before playback started");
                    }
                    break;
                }

                _directorSeen = true;
                if (director._isLiveSetup)
                {
                    _state = BridgeState.Live;
                    ConfigureLiveSceneObjects();
                    StartCoroutine(RevealWhenReady(_loadingMusicId, director.totalTime,
                        director.CharaContainerScript.Count));
                }
                break;

            case BridgeState.Live:
                if (Director.instance == null)
                {
                    _state = BridgeState.Idle;
                    _server.ReportLiveEnded();
                }
                break;
        }
    }

    private void ConfigureLiveSceneObjects()
    {
        var liveUi = LiveViewerUI.Instance;
        if (liveUi != null)
        {
            UmaYuLiveBootstrap.HideOverlayChrome(liveUi);
            // Bind the subtitle controller to this scene's lyric label (a reload creates a new
            // live viewer), so a custom track sent before the load still renders on the stage.
            UmaYuSubtitleController.Ensure(liveUi);
        }
        UmaYuLiveBootstrap.ApplyFps(UmaYuLiveBootstrap.TargetFps);
        // The viewer's graphics pass may have reassigned or disabled the render pipeline after
        // boot; re-assert MSAA, HDR and record the pipeline the live actually renders through.
        UmaYuLiveBootstrap.ApplyLivePostProcessing();
        var director = Director.instance;
        if (director != null)
        {
            // The live scene owns the bloom-diffusion feature: attach it to the post-effect
            // controller so it lands on the pipeline ApplyLivePostProcessing just re-asserted
            // (the MSAA path clones the URP asset) and disappears with this scene.
            Gallop.GallopImageEffect imageEffect =
                director.GetComponent<Gallop.GallopImageEffect>();
            if (imageEffect == null)
                imageEffect = director.gameObject.AddComponent<Gallop.GallopImageEffect>();
            imageEffect.EnsureLiveBloomDiffusion();

            director.FovDistance = UmaYuLiveBootstrap.FovDistance;
            director.SetBrightness(UmaYuLiveBootstrap.Brightness);
            director.SetSaturation(UmaYuLiveBootstrap.Saturation);
            director.SetBloomRate(UmaYuLiveBootstrap.BloomRate);
            director.SetColorDepth(UmaYuLiveBootstrap.ColorDepth);
            director.SetColorFilter(UmaYuLiveBootstrap.ColorFilter);
        }
    }

    private IEnumerator RevealWhenReady(int musicId, float totalTime, int memberCount)
    {
        yield return null;
        UmaYuLiveBootstrap.RevealLiveWindow();
        _server.ReportLoaded(musicId, totalTime, memberCount);
    }

    private static bool IsCatalogLoaded()
    {
        var builder = UmaViewerBuilder.Instance;
        var main = UmaViewerMain.Instance;
        // ShaderList is assigned an empty list at field initialization, so only
        // a populated list proves the start-up coroutine reached its last step.
        return builder != null
            && builder.ShaderList != null && builder.ShaderList.Count > 0
            && main != null && main.Lives.Count > 0;
    }

    private static LiveEntry FindLive(int musicId)
    {
        var main = UmaViewerMain.Instance;
        return main == null ? null : main.Lives.FirstOrDefault(l => l.MusicId == musicId);
    }

    /// <summary>
    /// Starts loading a song. Returns null when the request was accepted (the
    /// result arrives later as a loaded/error event), or an error code when the
    /// request was rejected synchronously ("not_ready" / "unknown_song" /
    /// "busy"). Loading the song that is already on stage with the same stored
    /// lineup is a no-op that just re-reports the loaded event.
    /// </summary>
    public string LoadSong(int musicId, int? requestId)
    {
        if (!IsCatalogLoaded()) return "not_ready";

        var live = FindLive(musicId);
        if (live == null) return "unknown_song";

        var director = Director.instance;
        if (director != null && !director._isLiveSetup)
        {
            // Exiting now would hit an uninitialized timeline; wait instead.
            return "busy";
        }

        if (director != null
            && director._isLiveSetup
            && director.live != null
            && director.live.MusicId == musicId
            && SameLineup(_lineup, _appliedLineup))
        {
            UmaYuLiveBootstrap.RevealLiveWindow();
            _server.ReportLoaded(musicId, director.totalTime, director.CharaContainerScript.Count);
            return null;
        }

        if (director != null)
        {
            _pendingLive = live;
            _pendingRequestId = requestId;
            _state = BridgeState.ExitingLive;
            director.RequestExitLive();
            return null;
        }

        BeginLoad(live, requestId);
        return null;
    }

    /// <summary>Stores the lineup for the next load (set_lineup command).</summary>
    public void SetLineup(List<LineupSlot> slots)
    {
        if (slots == null) return;
        slots.Sort((a, b) => a.Pos.CompareTo(b.Pos));
        _lineup = slots;
    }

    private void BeginLoad(LiveEntry live, int? requestId)
    {
        _loadingMusicId = live.MusicId;
        _pendingRequestId = requestId;
        _directorSeen = false;
        _state = BridgeState.LoadingSong;

        UmaViewerUI.Instance.ModelSettings.SetEyeTrackingEnable(false);

        var lineupHolder = new GameObject("UmaYuLiveLineup");
        var slots = new List<LiveCharacterSelect>(live.MemberCount);
        for (int i = 0; i < live.MemberCount; i++)
        {
            slots.Add(lineupHolder.AddComponent<LiveCharacterSelect>());
        }
        ApplyLineup(slots);
        UmaViewerBuilder.Instance.LoadLive(live, slots);
        // LoadLive copies the slot data into LiveCharacterLoadData synchronously
        // before its async part starts, so the holder is no longer needed.
        Destroy(lineupHolder);
    }

    /// <summary>
    /// Fills the stage slots from the stored lineup. Slots that fail to resolve
    /// (unknown character/dress or missing prefab) are reported as invalid_lineup
    /// errors and left for LoadLive's random auto-fill, so one bad slot never
    /// blocks the whole stage.
    /// </summary>
    private void ApplyLineup(List<LiveCharacterSelect> slots)
    {
        _appliedLineup = _lineup;
        if (_lineup == null || _lineup.Count == 0) return;

        var applied = new List<string>();
        foreach (var spec in _lineup)
        {
            if (spec.Pos < 0 || spec.Pos >= slots.Count)
            {
                _server.ReportError(null, "invalid_lineup",
                    "slot " + spec.Pos + " is out of range (song has " + slots.Count + " slots)");
                continue;
            }

            CharaEntry chara;
            string costumeId, headCostumeId, error;
            if (TryResolveSlot(spec, out chara, out costumeId, out headCostumeId, out error))
            {
                slots[spec.Pos].CharaEntry = chara;
                slots[spec.Pos].CostumeId = costumeId;
                slots[spec.Pos].HeadCostumeId = headCostumeId;
                applied.Add("#" + spec.Pos + "=" + chara.Id + "(" + costumeId + "/" + headCostumeId + ")");
            }
            else
            {
                _server.ReportError(null, "invalid_lineup",
                    "slot " + spec.Pos + " (chara " + spec.CharaId + ", dress " + spec.DressId + "): " + error);
            }
        }
        _server.Log("lineup applied: " + string.Join(", ", applied));
    }

    /// <summary>
    /// Resolves one requested slot to the entries LoadLive expects: the character,
    /// the costume id string used by body prefab names, and the head variant string.
    /// </summary>
    private bool TryResolveSlot(
        LineupSlot spec,
        out CharaEntry chara,
        out string costumeId,
        out string headCostumeId,
        out string error)
    {
        chara = null;
        costumeId = null;
        headCostumeId = null;
        error = null;

        var main = UmaViewerMain.Instance;
        chara = main.Characters.FirstOrDefault(c => c.Id == spec.CharaId);
        if (chara == null)
        {
            error = "character " + spec.CharaId + " is not in the character catalog";
            return false;
        }

        DataRow dress = UmaDatabaseController.Instance.DressData.FirstOrDefault(
            row => Convert.ToInt32(row["id"]) == spec.DressId);
        if (dress == null)
        {
            error = "dress " + spec.DressId + " is not in dress_data";
            return false;
        }

        int dressChara = Convert.ToInt32(dress["chara_id"]);
        int bodyType = Convert.ToInt32(dress["body_type"]);
        int bodySub = Convert.ToInt32(dress["body_type_sub"]);
        string bodyKey;

        // Personal dresses wear the owner's dedicated body (bdy{owner}_{sub});
        // general dresses wear the generic body of their body type, which also
        // needs the character's body proportions for the prefab name suffix.
        bool personal = dressChara > 0 || spec.DressId >= 100000;
        if (personal)
        {
            int bodyOwner = dressChara > 0 ? dressChara : chara.Id;
            costumeId = FindAssetSub(bodyOwner, bodySub, "pfb_bdy", UmaDatabaseController.BodyPath)
                ?? bodySub.ToString("00");
            bodyKey = "bdy" + bodyOwner + "_" + costumeId + "/pfb_bdy" + bodyOwner + "_" + costumeId;
        }
        else
        {
            costumeId = bodyType.ToString("0000") + "_" + bodySub.ToString("00") + "_00";
            DataRow charaData = UmaDatabaseController.ReadCharaData(chara);
            string height = charaData != null ? charaData["height"].ToString() : "1";
            string shape = charaData != null ? charaData["shape"].ToString() : "0";
            string bust = charaData != null ? charaData["bust"].ToString() : "2";
            string costumeIdShort = costumeId.Substring(0, costumeId.LastIndexOf('_'));
            bodyKey = "bdy" + costumeIdShort + "/pfb_bdy" + costumeId + "_" + height + "_" + shape + "_" + bust;
        }

        UmaDatabaseEntry bodyAsset;
        if (!main.AbList.TryGetValue(UmaDatabaseController.BodyPath + bodyKey, out bodyAsset)
            || bodyAsset == null)
        {
            error = "body prefab for dress " + spec.DressId + " (" + bodyKey + ") is missing";
            return false;
        }

        // An empty head id keeps LoadNormalUma's pairing rule (head follows the
        // body variant, falling back to the base head when that prefab is absent).
        headCostumeId = spec.HeadId > 0
            ? FindAssetSub(chara.Id, spec.HeadId, "pfb_chr", UmaDatabaseController.HeadPath)
              ?? spec.HeadId.ToString("00")
            : "";
        return true;
    }

    /// <summary>
    /// Finds the exact sub-id string the game's asset names use for a prefab family
    /// ("pfb_bdy{id}_…" / "pfb_chr{id}_…") whose numeric value equals <paramref name="sub"/>,
    /// so the digit padding always matches the manifest.
    /// </summary>
    private static string FindAssetSub(int ownerId, int sub, string prefabTag, string pathPrefix)
    {
        string marker = prefabTag + ownerId + "_";
        foreach (var entry in UmaViewerMain.Instance.AbChara)
        {
            if (!entry.Name.StartsWith(pathPrefix) || !entry.Name.Contains(marker)) continue;
            string rest = entry.Name.Substring(entry.Name.IndexOf(marker) + marker.Length);
            int value;
            if (int.TryParse(rest, out value) && value == sub) return rest;
        }
        return null;
    }

    /// <summary>Parses the --lineup boot payload ("chara:dress:head,…").</summary>
    private static List<LineupSlot> ParseBootLineup()
    {
        string raw = UmaYuLiveBootstrap.BootLineup;
        if (string.IsNullOrEmpty(raw)) return null;

        var slots = new List<LineupSlot>();
        foreach (string token in raw.Split(','))
        {
            string[] parts = token.Split(':');
            if (parts.Length != 3) continue;
            int charaId, dressId, headId;
            if (!int.TryParse(parts[0], out charaId)
                || !int.TryParse(parts[1], out dressId)
                || !int.TryParse(parts[2], out headId))
            {
                continue;
            }
            slots.Add(new LineupSlot
            {
                Pos = slots.Count,
                CharaId = charaId,
                DressId = dressId,
                HeadId = headId
            });
        }
        return slots.Count > 0 ? slots : null;
    }

    private static bool SameLineup(List<LineupSlot> a, List<LineupSlot> b)
    {
        if (a == b) return true;
        if (a == null || b == null || a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            if (a[i].Pos != b[i].Pos
                || a[i].CharaId != b[i].CharaId
                || a[i].DressId != b[i].DressId
                || a[i].HeadId != b[i].HeadId)
            {
                return false;
            }
        }
        return true;
    }
}
