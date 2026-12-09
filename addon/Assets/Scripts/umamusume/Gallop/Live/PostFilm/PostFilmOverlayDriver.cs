using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Gallop.ImageEffect;
using Gallop.Live.Cutt;
using UnityEngine;
using UnityEngine.UI;

namespace Gallop.Live
{
    /// <summary>
    /// Runtime driver managing full-screen 2D PostFilm / UV movie overlays for Live 3D stages.
    /// Evaluates authored CUTT postFilm tracks and song-specific anime cut-in windows,
    /// synchronizing decoded UV movie frames and alpha blending on top of the camera view.
    /// </summary>
    [DisallowMultipleComponent]
    public class PostFilmOverlayDriver : MonoBehaviour
    {
        public static PostFilmOverlayDriver Instance { get; private set; }

        [Header("Configuration")]
        public bool verboseLog = false;
        public bool isOverlayEnabled = true;

        [Header("Runtime State")]
        [SerializeField] private bool _isCutInActive;
        [SerializeField] private int _currentMovieResId;
        [SerializeField] private float _currentAlpha;
        [SerializeField] private float _lastEvaluatedFrame = -1f;

        private ScreenOverlay _screenOverlay;
        private Canvas _overlayCanvas;
        private RawImage _rawImage;
        private CanvasScaler _scaler;
        private MonitorUvMovieClipData _activeClip;
        private int _cachedMusicId = -1;
        private LiveTimelineWorkSheet _tracedSheet;

        /// <summary>Worksheet of the last evaluated frame, kept so a colour-layer switch can
        /// re-evaluate the paused frame without waiting for the timeline to tick.</summary>
        private LiveTimelineWorkSheet _lastSheet;

        /// <summary>Per-layer flag so the colour-layer probe writes one line per layer.</summary>
        private readonly bool[] _colorLayersTraced = new bool[PostFilmColorLayers.LayerCount];

        /// <summary>Renders the three authored colour/vignette post-film layers below the UV movie
        /// overlay.</summary>
        private readonly PostFilmColorLayers _colorLayers = new PostFilmColorLayers();

        /// <summary>Resolved state of the three layers for the frame being evaluated; the routing
        /// decision needs all of them at once (authored order across two colour spaces).</summary>
        private readonly PostFilmColorState[] _colorStates = new PostFilmColorState[PostFilmColorLayers.LayerCount];

        public ScreenOverlay ScreenOverlay => _screenOverlay;
        public bool IsCutInActive => _isCutInActive;
        public float CurrentAlpha => _currentAlpha;
        /// <summary>Colour/vignette layer compositor of this driver (<c>dump_state.post_film</c>).</summary>
        public PostFilmColorLayers ColorLayers => _colorLayers;

        private void Awake()
        {
            if (Instance == null)
            {
                Instance = this;
            }

            string env = Environment.GetEnvironmentVariable("UMAYU_POSTFILM");
            if (!string.IsNullOrEmpty(env) && env.Trim() == "0")
            {
                isOverlayEnabled = false;
            }

            _screenOverlay = new ScreenOverlay();
            EnsureCanvasCreated();
            _colorLayers.Create();
        }

        private void OnDestroy()
        {
            if (Instance == this)
            {
                Instance = null;
            }

            _colorLayers.Dispose();

            if (_overlayCanvas != null)
            {
                Destroy(_overlayCanvas.gameObject);
                _overlayCanvas = null;
                _rawImage = null;
            }

            _activeClip = null;
        }

        /// <summary>
        /// Rebuilds cached clip references and flushes any active cut-in overlay state.
        /// </summary>
        public void RebuildCache()
        {
            _colorLayers.HideAll();
            _activeClip = null;
            _cachedMusicId = -1;
            _isCutInActive = false;
            _currentMovieResId = 0;
            _currentAlpha = 0f;
            _lastEvaluatedFrame = -1f;
            _lastSheet = null;

            if (_rawImage != null)
            {
                _rawImage.texture = null;
                _rawImage.enabled = false;
            }

            if (_overlayCanvas != null)
            {
                _overlayCanvas.gameObject.SetActive(false);
            }

            if (_screenOverlay != null)
            {
                _screenOverlay.Overlay1.postFilmMode = ScreenOverlay.Overlay.PostFilmMode.None;
                _screenOverlay.Overlay1.postFilmPower = 0f;
                _screenOverlay.Overlay1.layerMode = ScreenOverlay.Overlay.LayerMode.Color;
                _screenOverlay.Overlay1.SetMovieInfo(null, null, Vector2.one, Vector2.zero);
            }
        }

        /// <summary>
        /// Evaluates the PostFilm / UV movie state at the specified timeline frame.
        /// </summary>
        public void EvaluateAtFrame(LiveTimelineWorkSheet sheet, float currentFrame)
        {
            // Cached before the overlay gate so a colour-layer switch can refresh this exact frame
            // even when the timeline is paused and no further evaluation arrives.
            _lastSheet = sheet;
            _lastEvaluatedFrame = currentFrame;

            if (!isOverlayEnabled)
            {
                _colorLayers.HideAll();
                HideOverlay();
                return;
            }

            float liveTime = currentFrame / 60f;
            int musicId = Director.instance?.live?.MusicId ?? 0;
            TracePostFilmAuthoredOnce(sheet, musicId);

            if (_cachedMusicId != musicId)
            {
                _cachedMusicId = musicId;
                _activeClip = null;
            }

            EvaluateColorLayers(sheet, currentFrame);

            bool hasPostFilmTrack = EvaluatePostFilmTrack(sheet, currentFrame, out int resId, out float speed, out float frameOffset, out float alpha, out float startTime);

            if (!hasPostFilmTrack || alpha <= 0.001f || resId <= 0)
            {
                HideOverlay();
                return;
            }

            _isCutInActive = true;
            _currentMovieResId = resId;
            _currentAlpha = alpha;

            if (_activeClip == null || _activeClip.DisplayName?.IndexOf(resId.ToString("D3"), StringComparison.OrdinalIgnoreCase) < 0)
            {
                PostFilmMovieLibrary.TryGetMovieClip(musicId, resId, out _activeClip);
            }

            if (_activeClip == null)
            {
                HideOverlay();
                return;
            }

            RenderFrame(liveTime, startTime, speed, frameOffset, alpha);
        }

        /// <summary>
        /// Writes one FX trace line per loaded cutt describing the authored PostFilm keys of every
        /// layer, so a run can prove which layers, blend modes and colour types a song authors
        /// before the composited result is trusted.
        /// </summary>
        private void TracePostFilmAuthoredOnce(LiveTimelineWorkSheet sheet, int musicId)
        {
            if (sheet == null || _tracedSheet == sheet)
            {
                return;
            }

            _tracedSheet = sheet;

            List<LiveTimelineWorkSheet> worksheets = null;
            LiveTimelineControl control = Director.instance?._liveTimelineControl;
            if (control?.data?.worksheetList != null && control.data.worksheetList.Count > 0)
            {
                worksheets = control.data.worksheetList;
            }
            else
            {
                worksheets = new List<LiveTimelineWorkSheet> { sheet };
            }

            var modeCounts = new Dictionary<PostFilmMode, int>();
            var colorTypeCounts = new Dictionary<PostColorType, int>();
            var layerSummary = new StringBuilder();
            int authoredSheets = 0;
            int layers = 0;
            int totalKeys = 0;
            int totalColorKeys = 0;
            int totalUvKeys = 0;
            int totalFilmKeys = 0;
            int totalBlendKeys = 0;
            int multiCameraTracks = 0;
            int multiCameraKeys = 0;

            for (int w = 0; w < worksheets.Count; w++)
            {
                LiveTimelineWorkSheet ws = worksheets[w];
                if (ws == null)
                {
                    continue;
                }

                int sheetLayers = 0;
                int sheetKeys = 0;
                var sheetLayerSummary = new StringBuilder();

                for (int layer = 0; layer < PostFilmColorLayers.LayerCount; layer++)
                {
                    LiveTimelineKeyPostFilmDataList keys = ResolveMainLayerKeys(ws, layer);
                    int count = keys != null ? keys.Count : 0;
                    if (count > 0)
                    {
                        sheetLayers++;
                    }

                    sheetKeys += count;
                    sheetLayerSummary.Append("l").Append(layer + 1).Append('=').Append(count).Append(';');
                    SummarizePostFilmKeys(keys, modeCounts, colorTypeCounts,
                        ref totalColorKeys, ref totalUvKeys, ref totalFilmKeys, ref totalBlendKeys);
                }

                int sheetMultiCameraTracks = 0;
                int sheetMultiCameraKeys = 0;
                for (int layer = 0; layer < PostFilmColorLayers.LayerCount; layer++)
                {
                    List<LiveTimelineMultiCameraPostFilmData> groups = ResolveMultiCameraLayerGroups(ws, layer);
                    if (groups == null)
                    {
                        continue;
                    }

                    for (int g = 0; g < groups.Count; g++)
                    {
                        LiveTimelineMultiCameraPostFilmData group = groups[g];
                        if (group?.keys == null || group.keys.Count <= 0)
                        {
                            continue;
                        }

                        sheetMultiCameraTracks++;
                        sheetMultiCameraKeys += group.keys.Count;
                        sheetLayerSummary.Append("mc").Append(layer + 1)
                            .Append('#').Append(group.MultiCameraNo)
                            .Append('=').Append(group.keys.Count).Append(';');
                        SummarizePostFilmKeys(group.keys, modeCounts, colorTypeCounts,
                            ref totalColorKeys, ref totalUvKeys, ref totalFilmKeys, ref totalBlendKeys);
                    }
                }

                int legacyKeys = SummarizeLegacyPostFilmList(ws.postFilmList, modeCounts, colorTypeCounts,
                    ref totalColorKeys, ref totalUvKeys, ref totalFilmKeys, ref totalBlendKeys);

                int sheetTotalKeys = sheetKeys + sheetMultiCameraKeys + legacyKeys;
                if (sheetLayers == 0 && sheetMultiCameraKeys == 0 && legacyKeys == 0)
                {
                    continue;
                }

                authoredSheets++;
                layers += sheetLayers;
                totalKeys += sheetTotalKeys;
                multiCameraTracks += sheetMultiCameraTracks;
                multiCameraKeys += sheetMultiCameraKeys;

                UmaYuTrace.Trace(UmaYuTrace.CategoryFx, musicId, 0f, "postFilm",
                    "sheet authored", "sheet=" + w + ";" + sheetLayerSummary + "keys=" + sheetTotalKeys);
            }

            string reason = "worksheets=" + worksheets.Count
                + ";authored_sheets=" + authoredSheets
                + ";layers=" + layers
                + ";keys=" + totalKeys
                + ";color_keys=" + totalColorKeys
                + ";uv_keys=" + totalUvKeys
                + ";film_keys=" + totalFilmKeys
                + ";color_blend_keys=" + totalBlendKeys
                + ";multi_camera_tracks=" + multiCameraTracks
                + ";multi_camera_keys=" + multiCameraKeys
                + ";modes=" + DescribeModeCounts(modeCounts)
                + ";color_types=" + DescribeColorTypeCounts(colorTypeCounts)
                + ";" + layerSummary;

            UmaYuTrace.Trace(UmaYuTrace.CategoryFx, musicId, 0f, "postFilm", "track authored", reason);
        }

        /// <summary>Main-camera key list of one post-film layer
        /// (<c>postFilmKeys</c> / <c>postFilm2Keys</c> / <c>postFilm3Keys</c>).</summary>
        private static LiveTimelineKeyPostFilmDataList ResolveMainLayerKeys(LiveTimelineWorkSheet sheet, int layer)
        {
            if (sheet == null)
            {
                return null;
            }

            switch (layer)
            {
                case 0: return sheet.postFilmKeys;
                case 1: return sheet.postFilm2Keys;
                case 2: return sheet.postFilm3Keys;
                default: return null;
            }
        }

        /// <summary>Per-MultiCamera groups of one post-film layer
        /// (<c>postFilm1/2/3MultiCameraKeys</c>).</summary>
        private static List<LiveTimelineMultiCameraPostFilmData> ResolveMultiCameraLayerGroups(LiveTimelineWorkSheet sheet, int layer)
        {
            if (sheet == null)
            {
                return null;
            }

            switch (layer)
            {
                case 0: return sheet.postFilm1MultiCameraKeys;
                case 1: return sheet.postFilm2MultiCameraKeys;
                case 2: return sheet.postFilm3MultiCameraKeys;
                default: return null;
            }
        }

        /// <summary>Counts the blend-mode / colour-type / layer-mode footprint of one key list.</summary>
        private static void SummarizePostFilmKeys(
            ILiveTimelineKeyDataList keys,
            Dictionary<PostFilmMode, int> modeCounts,
            Dictionary<PostColorType, int> colorTypeCounts,
            ref int colorKeys,
            ref int uvKeys,
            ref int filmKeys,
            ref int blendKeys)
        {
            if (keys == null)
            {
                return;
            }

            for (int i = 0; i < keys.Count; i++)
            {
                if (!(keys[i] is LiveTimelineKeyPostFilmData key))
                {
                    continue;
                }

                CountPostFilmKey(key, modeCounts, colorTypeCounts, ref colorKeys, ref uvKeys, ref filmKeys, ref blendKeys);
            }
        }

        /// <summary>Counts the legacy group list of a worksheet; returns its key total.</summary>
        private static int SummarizeLegacyPostFilmList(
            List<LiveTimelinePostFilmData> groups,
            Dictionary<PostFilmMode, int> modeCounts,
            Dictionary<PostColorType, int> colorTypeCounts,
            ref int colorKeys,
            ref int uvKeys,
            ref int filmKeys,
            ref int blendKeys)
        {
            if (groups == null)
            {
                return 0;
            }

            int total = 0;
            for (int i = 0; i < groups.Count; i++)
            {
                LiveTimelinePostFilmData group = groups[i];
                if (group?.keys == null)
                {
                    continue;
                }

                total += group.keys.Count;
                SummarizePostFilmKeys(group.keys, modeCounts, colorTypeCounts, ref colorKeys, ref uvKeys, ref filmKeys, ref blendKeys);
            }

            return total;
        }

        private static void CountPostFilmKey(
            LiveTimelineKeyPostFilmData key,
            Dictionary<PostFilmMode, int> modeCounts,
            Dictionary<PostColorType, int> colorTypeCounts,
            ref int colorKeys,
            ref int uvKeys,
            ref int filmKeys,
            ref int blendKeys)
        {
            if (key.layerMode == LiveTimelineKeyPostFilmData.LayerMode.Color)
            {
                colorKeys++;
            }
            else
            {
                uvKeys++;
            }

            if (key.filmMode == PostFilmMode.None)
            {
                return;
            }

            filmKeys++;
            modeCounts.TryGetValue(key.filmMode, out int modeCount);
            modeCounts[key.filmMode] = modeCount + 1;
            colorTypeCounts.TryGetValue(key.colorType, out int typeCount);
            colorTypeCounts[key.colorType] = typeCount + 1;

            if (key.colorBlend != LiveTimelineKeyPostFilmData.ColorBlend.None)
            {
                blendKeys++;
            }
        }

        private static string DescribeModeCounts(Dictionary<PostFilmMode, int> counts)
        {
            if (counts.Count == 0)
            {
                return "none";
            }

            var parts = new List<string>();
            foreach (KeyValuePair<PostFilmMode, int> pair in counts)
            {
                parts.Add(pair.Key + ":" + pair.Value);
            }

            return string.Join(",", parts);
        }

        private static string DescribeColorTypeCounts(Dictionary<PostColorType, int> counts)
        {
            if (counts.Count == 0)
            {
                return "none";
            }

            var parts = new List<string>();
            foreach (KeyValuePair<PostColorType, int> pair in counts)
            {
                parts.Add(pair.Key + ":" + pair.Value);
            }

            return string.Join(",", parts);
        }

        private bool EvaluatePostFilmTrack(
            LiveTimelineWorkSheet sheet,
            float currentFrame,
            out int movieResId,
            out float movieSpeed,
            out float movieFrameOffset,
            out float alpha,
            out float startTime)
        {
            movieResId = 0;
            movieSpeed = 1f;
            movieFrameOffset = 0f;
            alpha = 0f;
            startTime = 0f;

            if (sheet == null)
                return false;

            // Only UV movie keys drive the texture overlay; colour layers are composited by
            // EvaluateColorLayers. The three official layers plus the legacy group list are
            // searched so an asset that still authors `postFilmList` keeps working.
            for (int layer = 0; layer < PostFilmColorLayers.LayerCount; layer++)
            {
                LiveTimelineKeyPostFilmDataList keys = ResolveMainLayerKeys(sheet, layer);
                if (keys != null && TryResolveMovieKey(keys, currentFrame, ref movieResId, ref movieSpeed, ref movieFrameOffset, ref alpha, ref startTime))
                {
                    return true;
                }
            }

            List<LiveTimelinePostFilmData> legacy = (sheet.postFilmList != null && sheet.postFilmList.Count > 0)
                ? sheet.postFilmList
                : sheet.multiCameraPostFilmList;

            if (legacy == null || legacy.Count == 0)
                return false;

            for (int i = 0; i < legacy.Count; i++)
            {
                var group = legacy[i];
                if (group == null || group.keys == null || group.keys.Count == 0)
                    continue;

                if (TryResolveMovieKey(group.keys, currentFrame, ref movieResId, ref movieSpeed, ref movieFrameOffset, ref alpha, ref startTime))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>Reads the UV movie parameters of the key covering the frame; colour keys and
        /// keys without a movie resource are skipped.</summary>
        private static bool TryResolveMovieKey(
            ILiveTimelineKeyDataList keys,
            float currentFrame,
            ref int movieResId,
            ref float movieSpeed,
            ref float movieFrameOffset,
            ref float alpha,
            ref float startTime)
        {
            FindKeyResult result = keys.FindCurrentKey(Mathf.RoundToInt(currentFrame));
            var key = result.key as LiveTimelineKeyPostFilmData;
            if (key == null || key.filmMode == PostFilmMode.None)
            {
                return false;
            }

            if (key.layerMode != LiveTimelineKeyPostFilmData.LayerMode.UVMovie || key.movieResId <= 0)
            {
                return false;
            }

            movieResId = key.movieResId;
            movieSpeed = key.movieSpeed > 0f ? key.movieSpeed : 1f;
            movieFrameOffset = key.movieFrameOffset;
            startTime = (float)key.FrameSecond;
            alpha = Mathf.Clamp01(key.filmPower);
            return true;
        }

        /// <summary>Evaluates the three authored colour/vignette layers and applies each active one
        /// to its overlay quad; a layer without an active key is hidden. The layers stay hidden
        /// while the bridge switch is OFF (the default) and for songs whose profile disables them.</summary>
        private void EvaluateColorLayers(LiveTimelineWorkSheet sheet, float currentFrame)
        {
            if (!UmaYuLiveBootstrap.PostFilmColorEnabled)
            {
                _colorLayers.HideAll();
                return;
            }

            if (sheet == null)
            {
                _colorLayers.HideAll();
                return;
            }

            var profile = Director.instance != null ? Director.instance.CurrentProfile : LiveSongProfile.Default;
            if (profile.PostFilmColor == PostFilmColorPolicy.Disabled)
            {
                _colorLayers.HideAll();
                return;
            }

            LiveTimelineControl control = Director.instance != null ? Director.instance._liveTimelineControl : null;
            int multiCameraBank = control != null ? control.ActiveMultiCameraBank : -1;

            for (int layer = 0; layer < PostFilmColorLayers.LayerCount; layer++)
            {
                _colorStates[layer] = default;

                if (!TryResolveColorLayerKeys(sheet, layer, multiCameraBank, currentFrame,
                        out LiveTimelineKeyPostFilmData key, out LiveTimelineKeyPostFilmData next,
                        out int resolvedBank))
                {
                    TraceColorLayerOnce(layer, null, 0f, "no_key");
                    continue;
                }

                if (key.layerMode != LiveTimelineKeyPostFilmData.LayerMode.Color ||
                    key.filmMode == PostFilmMode.None)
                {
                    TraceColorLayerOnce(layer, key, 0f, "inactive");
                    continue;
                }

                PostFilmColorState state = BuildColorState(key, next, currentFrame, resolvedBank);
                _colorStates[layer] = state;
                TraceColorLayerOnce(layer, key, state.power, "applied");
            }

            _colorLayers.ApplyFrame(_colorStates);
        }

        /// <summary>
        /// Applies a post-film colour-layer switch to the frame currently on screen: turning it OFF
        /// hides every layer at once, turning it ON re-evaluates the cached worksheet at the last
        /// evaluated frame so the authored layers appear immediately, even while paused.
        /// </summary>
        public void ApplyColorLayersEnabledChange()
        {
            if (!UmaYuLiveBootstrap.PostFilmColorEnabled)
            {
                _colorLayers.HideAll();
                return;
            }

            if (isOverlayEnabled && _lastSheet != null && _lastEvaluatedFrame >= 0f)
            {
                EvaluateColorLayers(_lastSheet, _lastEvaluatedFrame);
            }
        }

        /// <summary>Proves once per layer which authored key the compositor resolved and at what
        /// power, so a capture can separate a layer with no key from a visibly weak layer.</summary>
        private void TraceColorLayerOnce(int layer, LiveTimelineKeyPostFilmData key, float power, string result)
        {
            if (_colorLayersTraced[layer])
                return;

            Director directorProbe = Director.instance;
            float probeTime = directorProbe != null ? directorProbe._liveCurrentTime : 0f;

            // Wait for one full canvas rebuild before sampling, otherwise the probe would read the
            // CanvasRenderer before UGUI pushed the layer material into it.
            if (probeTime < 1f)
                return;

            _colorLayersTraced[layer] = true;

            Director director = Director.instance;
            int musicId = director != null ? director.MusicId : 0;
            float liveTime = director != null ? director._liveCurrentTime : 0f;
            UmaYuTrace.Trace(
                UmaYuTrace.CategoryFx,
                musicId,
                liveTime,
                "postFilm",
                "color layer",
                "layer=" + (layer + 1)
                + ";result=" + result
                + ";overlay_created=" + (_colorLayers.IsCreated ? 1 : 0)
                + ";shader=" + _colorLayers.ShaderName
                + ";" + _colorLayers.DescribeState()
                + ";frame=" + Mathf.RoundToInt(liveTime * 60f)
                + ";key_frame=" + (key != null ? key.frame : -1)
                + ";mode=" + (key != null ? key.filmMode.ToString() : "none")
                + ";power=" + power.ToString("0.###", CultureInfo.InvariantCulture)
                + ";color=" + (key != null ? DescribeColor(key.color0) : "none")
                + ";radius=" + (key != null ? key.filmOptionParam.x.ToString("0.###", CultureInfo.InvariantCulture) : "none")
                + ";feather=" + (key != null ? key.filmOptionParam.y.ToString("0.###", CultureInfo.InvariantCulture) : "none")
                + ";offset=" + (key != null ? DescribeVector2(key.filmOffsetParam) : "none")
                + ";scale=" + (key != null ? DescribeVector2(key.FilmScale) : "none")
                + ";roll=" + (key != null ? key.RollAngle.ToString("0.###", CultureInfo.InvariantCulture) : "none"));
        }

        private static string DescribeVector2(Vector2 value)
        {
            return value.x.ToString("0.###", CultureInfo.InvariantCulture) + ","
                + value.y.ToString("0.###", CultureInfo.InvariantCulture);
        }

        private static string DescribeColor(Color color)
        {
            return color.r.ToString("0.###", CultureInfo.InvariantCulture) + ","
                + color.g.ToString("0.###", CultureInfo.InvariantCulture) + ","
                + color.b.ToString("0.###", CultureInfo.InvariantCulture);
        }

        /// <summary>Resolves the key covering the frame for one colour layer, preferring the
        /// authored MultiCamera track of the bank that currently drives the main camera.</summary>
        private static bool TryResolveColorLayerKeys(
            LiveTimelineWorkSheet sheet,
            int layer,
            int multiCameraBank,
            float currentFrame,
            out LiveTimelineKeyPostFilmData key,
            out LiveTimelineKeyPostFilmData next,
            out int resolvedBank)
        {
            key = null;
            next = null;
            resolvedBank = -1;

            ILiveTimelineKeyDataList keys = null;
            if (multiCameraBank >= 0)
            {
                List<LiveTimelineMultiCameraPostFilmData> groups = ResolveMultiCameraLayerGroups(sheet, layer);
                if (groups != null)
                {
                    for (int g = 0; g < groups.Count; g++)
                    {
                        LiveTimelineMultiCameraPostFilmData group = groups[g];
                        if (group != null && group.keys != null && group.MultiCameraNo == multiCameraBank)
                        {
                            keys = group.keys;
                            resolvedBank = multiCameraBank;
                            break;
                        }
                    }
                }
            }

            if (keys == null)
            {
                keys = ResolveMainLayerKeys(sheet, layer);
            }

            if (keys == null || keys.Count <= 0)
            {
                return false;
            }

            FindKeyResult result = keys.FindCurrentKey(Mathf.FloorToInt(currentFrame));
            key = result.key as LiveTimelineKeyPostFilmData;
            if (key == null)
            {
                return false;
            }

            next = result.index + 1 < keys.Count
                ? keys[result.index + 1] as LiveTimelineKeyPostFilmData
                : null;
            return true;
        }

        /// <summary>Builds the interpolated colour/vignette state of one layer key.</summary>
        private static PostFilmColorState BuildColorState(
            LiveTimelineKeyPostFilmData key,
            LiveTimelineKeyPostFilmData next,
            float currentFrame,
            int multiCameraBank)
        {
            var state = new PostFilmColorState
            {
                mode = key.filmMode,
                colorType = key.colorType,
                power = key.filmPower,
                color0 = key.color0,
                color1 = key.color1,
                color2 = key.color2,
                color3 = key.color3,
                offsetParam = key.filmOffsetParam,
                optionParam = key.filmOptionParam,
                filmScale = key.FilmScale,
                rollAngle = key.RollAngle,
                keyFrame = key.frame,
                multiCameraBank = multiCameraBank,
                depthPower = key.depthPower,
                depthClip = key.DepthClip,
                colorBlend = key.colorBlend,
                colorBlendFactor = key.colorBlendFactor
            };

            if (next == null || next.interpolateType == LiveCameraInterpolateType.None)
            {
                return state;
            }

            float t = LiveTimelineControl.CalculateInterpolationValue(key, next, currentFrame);
            state.power = Mathf.LerpUnclamped(key.filmPower, next.filmPower, t);
            state.color0 = Color.LerpUnclamped(key.color0, next.color0, t);
            state.color1 = Color.LerpUnclamped(key.color1, next.color1, t);
            state.color2 = Color.LerpUnclamped(key.color2, next.color2, t);
            state.color3 = Color.LerpUnclamped(key.color3, next.color3, t);
            state.offsetParam = Vector2.LerpUnclamped(key.filmOffsetParam, next.filmOffsetParam, t);
            state.optionParam = Vector4.LerpUnclamped(key.filmOptionParam, next.filmOptionParam, t);
            state.filmScale = Vector2.LerpUnclamped(key.FilmScale, next.FilmScale, t);
            state.rollAngle = Mathf.LerpUnclamped(key.RollAngle, next.RollAngle, t);
            state.depthPower = Mathf.LerpUnclamped(key.depthPower, next.depthPower, t);
            state.depthClip = Mathf.LerpUnclamped(key.DepthClip, next.DepthClip, t);
            state.colorBlendFactor = Mathf.LerpUnclamped(key.colorBlendFactor, next.colorBlendFactor, t);
            return state;
        }

        private void RenderFrame(float liveTime, float startTime, float movieSpeed, float movieFrameOffset, float alpha)
        {
            EnsureCanvasCreated();
            if (_overlayCanvas == null || _rawImage == null || _activeClip == null)
                return;

            float fps = (_activeClip.metadata != null && _activeClip.metadata.FrameInfo != null && _activeClip.metadata.FrameInfo.Fps > 0f)
                ? _activeClip.metadata.FrameInfo.Fps
                : 30f;

            int totalFrames = (_activeClip.metadata != null && _activeClip.metadata.FrameInfo != null && _activeClip.metadata.FrameInfo.Count > 0)
                ? _activeClip.metadata.FrameInfo.Count
                : (_activeClip.frameTextures.Count * 16);

            if (totalFrames <= 0)
                totalFrames = 120;

            float duration = totalFrames / fps;
            bool isLoop = (_activeClip.metadata != null && _activeClip.metadata.FrameInfo != null)
                ? _activeClip.metadata.FrameInfo.IsLoop
                : true;

            float loopStart = (_activeClip.metadata?.FrameInfo?.StartLoopSec > 0f)
                ? _activeClip.metadata.FrameInfo.StartLoopSec
                : 0f;
            float loopEnd = (_activeClip.metadata?.FrameInfo?.EndLoopSec > 0f)
                ? _activeClip.metadata.FrameInfo.EndLoopSec
                : duration;

            float elapsed = Mathf.Max(0f, liveTime - startTime);
            float setTime = elapsed * movieSpeed + (movieFrameOffset / fps);

            float sampleTime = setTime;
            if (isLoop && duration > 0.05f)
            {
                float loopLength = Mathf.Max(loopEnd - loopStart, 1f / 60f);
                if (sampleTime > loopEnd)
                {
                    float after = sampleTime - loopEnd;
                    sampleTime = loopStart + Mathf.Repeat(after, loopLength);
                }
            }
            else
            {
                sampleTime = Mathf.Clamp(sampleTime, 0f, duration);
            }

            int frameIndex = Mathf.Clamp((int)(sampleTime * fps), 0, totalFrames - 1);

            int framesPerImage = (_activeClip.metadata != null)
                ? Mathf.Max(_activeClip.metadata.EffectiveFramePerImage, 1)
                : 16;
            int framesPerWidth = (_activeClip.metadata != null)
                ? Mathf.Max(_activeClip.metadata.EffectiveFramePerWidth, 1)
                : 4;

            int imageIndex = Mathf.Clamp(frameIndex / framesPerImage, 0, Mathf.Max(_activeClip.frameTextures.Count - 1, 0));
            int atlasIndex = Mathf.Clamp(frameIndex - imageIndex * framesPerImage, 0, Mathf.Max(framesPerImage - 1, 0));

            Vector2 frameScale = Vector2.zero;
            if (_activeClip.metadata != null && _activeClip.metadata.FrameInfo != null &&
                _activeClip.metadata.FrameInfo.Size.x > 0f && _activeClip.metadata.FrameInfo.Size.y > 0f)
            {
                frameScale = _activeClip.metadata.FrameInfo.Size;
            }

            if (frameScale.x <= 0f || frameScale.y <= 0f)
            {
                int rows = Mathf.Max(1, Mathf.CeilToInt((float)framesPerImage / framesPerWidth));
                frameScale = new Vector2(1f / framesPerWidth, 1f / rows);
            }

            int column = atlasIndex % framesPerWidth;
            int row = atlasIndex / framesPerWidth;
            Vector2 frameOffset = new Vector2(column * frameScale.x, row * frameScale.y);

            if (!_activeClip.TryGetFrameTexture(imageIndex, out Texture2D frameTexture) || frameTexture == null)
            {
                HideOverlay();
                return;
            }

            _overlayCanvas.gameObject.SetActive(true);
            _rawImage.enabled = true;
            _rawImage.texture = frameTexture;
            _rawImage.uvRect = new Rect(frameOffset.x, 1f - frameOffset.y - frameScale.y, frameScale.x, frameScale.y);
            _rawImage.color = new Color(1f, 1f, 1f, alpha);

            if (_screenOverlay != null)
            {
                _screenOverlay.Overlay1.postFilmMode = ScreenOverlay.Overlay.PostFilmMode.Lerp;
                _screenOverlay.Overlay1.postFilmPower = alpha;
                _screenOverlay.Overlay1.layerMode = ScreenOverlay.Overlay.LayerMode.UVMovie;
                _screenOverlay.Overlay1.SetMovieInfo(frameTexture, null, frameScale, frameOffset);
            }
        }

        private void HideOverlay()
        {
            _isCutInActive = false;
            _currentMovieResId = 0;
            _currentAlpha = 0f;

            if (_overlayCanvas != null && _overlayCanvas.gameObject.activeSelf)
            {
                _overlayCanvas.gameObject.SetActive(false);
            }

            if (_rawImage != null)
            {
                _rawImage.texture = null;
                _rawImage.enabled = false;
            }

            if (_screenOverlay != null)
            {
                _screenOverlay.Overlay1.postFilmMode = ScreenOverlay.Overlay.PostFilmMode.None;
                _screenOverlay.Overlay1.postFilmPower = 0f;
                _screenOverlay.Overlay1.layerMode = ScreenOverlay.Overlay.LayerMode.Color;
                _screenOverlay.Overlay1.SetMovieInfo(null, null, Vector2.one, Vector2.zero);
            }
        }

        private void EnsureCanvasCreated()
        {
            if (_overlayCanvas != null)
                return;

            GameObject canvasObj = GameObject.Find("PostFilmOverlayCanvas");
            if (canvasObj == null)
            {
                canvasObj = new GameObject("PostFilmOverlayCanvas");
                DontDestroyOnLoad(canvasObj);
            }

            _overlayCanvas = canvasObj.GetComponent<Canvas>();
            if (_overlayCanvas == null)
            {
                _overlayCanvas = canvasObj.AddComponent<Canvas>();
            }

            _overlayCanvas.renderMode = RenderMode.ScreenSpaceOverlay;
            _overlayCanvas.sortingOrder = 3000;

            _scaler = canvasObj.GetComponent<CanvasScaler>();
            if (_scaler == null)
            {
                _scaler = canvasObj.AddComponent<CanvasScaler>();
            }
            _scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            _scaler.referenceResolution = new Vector2(1920, 1080);
            _scaler.screenMatchMode = CanvasScaler.ScreenMatchMode.MatchWidthOrHeight;
            _scaler.matchWidthOrHeight = 0.5f;

            Transform rawTransform = canvasObj.transform.Find("RawImage_PostFilm");
            GameObject rawObj = rawTransform != null ? rawTransform.gameObject : null;
            if (rawObj == null)
            {
                rawObj = new GameObject("RawImage_PostFilm");
                rawObj.transform.SetParent(canvasObj.transform, false);
            }

            _rawImage = rawObj.GetComponent<RawImage>();
            if (_rawImage == null)
            {
                _rawImage = rawObj.AddComponent<RawImage>();
            }

            _rawImage.rectTransform.anchorMin = Vector2.zero;
            _rawImage.rectTransform.anchorMax = Vector2.one;
            _rawImage.rectTransform.offsetMin = Vector2.zero;
            _rawImage.rectTransform.offsetMax = Vector2.zero;
            _rawImage.raycastTarget = false;

            canvasObj.SetActive(false);
        }
    }
}
