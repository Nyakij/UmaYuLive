using System;
using System.Collections.Generic;
using Gallop.Live;
using UnityEngine;
using UnityEngine.UI;

/// <summary>One custom subtitle cue, in song time. Mirrors the desktop client's
/// <c>{ start_ms, end_ms, text }</c> payload.</summary>
public sealed class UmaYuSubtitleCue
{
    public float StartSec;
    public float EndSec;
    public string Text;

    public UmaYuSubtitleCue(float startSec, float endSec, string text)
    {
        StartSec = startSec;
        EndSec = endSec;
        Text = text;
    }
}

/// <summary>
/// Owns the Live 3D stage subtitle: it decides whether the stage shows the song's built-in game
/// lyrics or a user-translated custom track, and applies the custom font styling.
///
/// <para>The original <see cref="LiveViewerUI.LyricsText"/> style is snapshotted the first time the
/// controller binds to it, so switching back to game subtitles restores the exact scene font
/// (<c>dynamic01.otf</c>, size 15, line spacing 0.6, original alignment and outline) with no
/// residual difference. Custom subtitles use a bundled SIL OFL 1.1 preset font or any font already
/// installed on the user's PC through Unity's OS font API; nothing is redistributed.</para>
/// </summary>
public sealed class UmaYuSubtitleController : MonoBehaviour
{
    /// <summary>Built-in default family (SIL OFL 1.1, full Vietnamese and Latin coverage).</summary>
    public const string DefaultFontFamily = "Noto Sans";

    /// <summary>Built-in default font size on the 800x600 canvas scaler.</summary>
    public const int DefaultFontSize = 18;

    /// <summary>Accepted custom font size range, matching the desktop client.</summary>
    public const int MinFontSize = 10;
    public const int MaxFontSize = 36;

    /// <summary>Built-in default text color (`#RRGGBB`).</summary>
    public const string DefaultColorHex = "#FFFFFF";

    /// <summary>Line spacing used for custom subtitles: tall enough for stacked Vietnamese and
    /// Japanese diacritics on multi-line translations.</summary>
    private const float CustomLineSpacing = 1.08f;

    /// <summary>Horizontal inset applied on both sides so long sentences wrap inside the frame.</summary>
    private const float CustomSidePadding = 36f;

    /// <summary>Outline offset for custom subtitles, in canvas units.</summary>
    private const float CustomOutlineDistance = 1.25f;

    /// <summary>Alpha of the custom subtitle outline.</summary>
    private const float CustomOutlineAlpha = 0.9f;

    /// <summary>Resources sub-folder holding the bundled licence-clean fonts.</summary>
    private const string BuiltinFontFolder = "Fonts/";

    /// <summary>Built-in SIL OFL 1.1 families, pinned ahead of the user's installed fonts.</summary>
    private static readonly string[] BuiltinFamilies =
    {
        "Noto Sans",
        "Noto Sans CJK",
        "Liberation Sans"
    };

    /// <summary>Resources paths of <see cref="BuiltinFamilies"/>, same order.</summary>
    private static readonly string[] BuiltinResources =
    {
        BuiltinFontFolder + "NotoSans-Regular",
        BuiltinFontFolder + "NotoSansCJKsc-Bold",
        BuiltinFontFolder + "LiberationSans"
    };

    public static UmaYuSubtitleController Instance { get; private set; }

    private Text _text;
    private Outline _outline;
    private bool _outlineAdded;
    private Text _cachedText;

    // Snapshot of the scene's own lyric style, restored verbatim when game subtitles are active.
    private Font _originalFont;
    private int _originalFontSize;
    private FontStyle _originalFontStyle;
    private Color _originalColor;
    private float _originalLineSpacing;
    private HorizontalWrapMode _originalHorizontalOverflow;
    private VerticalWrapMode _originalVerticalOverflow;
    private TextAnchor _originalAlignment;
    private Vector2 _originalOffsetMin;
    private Vector2 _originalOffsetMax;
    private Vector2 _originalAnchoredPosition;
    private Vector2 _originalSizeDelta;
    private bool _originalOutlinePresent;
    private bool _originalOutlineEnabled;
    private Color _originalOutlineColor;
    private Vector2 _originalOutlineDistance;

    // Subtitle source and song-scoped cue table.
    private string _source = "game";
    private int _musicId;
    private string _trackLabel = "";
    private readonly List<UmaYuSubtitleCue> _cues = new List<UmaYuSubtitleCue>();

    // Style requested by the desktop client.
    private string _fontFamily = DefaultFontFamily;
    private int _fontSize = DefaultFontSize;
    private bool _bold = true;
    private bool _italic;
    private Color _color = Color.white;

    private readonly Dictionary<string, Font> _fontCache = new Dictionary<string, Font>();
    private readonly List<Font> _dynamicFonts = new List<Font>();

    /// <summary>Cached, sorted list of the fonts installed on this machine (Unity's OS font API).</summary>
    private static string[] _systemFonts;

    /// <summary>Active subtitle source (`"game"` or `"custom"`), as instructed by the client.</summary>
    public string Source => _source;

    /// <summary>Label of the custom track currently applied (empty while game subtitles are shown).</summary>
    public string TrackLabel => _source == "custom" ? _trackLabel : "";

    /// <summary>Custom font family currently requested.</summary>
    public string FontFamily => _fontFamily;

    /// <summary>Custom font size currently requested.</summary>
    public int FontSize => _fontSize;

    /// <summary>Whether custom subtitles render bold.</summary>
    public bool Bold => _bold;

    /// <summary>Whether custom subtitles render italic.</summary>
    public bool Italic => _italic;

    /// <summary>Custom subtitle color as `#RRGGBB`.</summary>
    public string ColorHex => ColorToHex(_color);

    /// <summary>Music id the loaded custom cues belong to (0 when none are applied).</summary>
    public int CustomMusicId => _musicId;

    /// <summary>Whether a custom track with at least one cue is active.</summary>
    public bool HasCustomCues => _cues.Count > 0;

    /// <summary>Attaches (or reuses) the controller on the live viewer's object and binds the lyric
    /// label of the current scene.</summary>
    public static UmaYuSubtitleController Ensure(LiveViewerUI liveUi)
    {
        if (liveUi == null) return Instance;

        var controller = Instance;
        if (controller == null || controller.gameObject != liveUi.gameObject)
        {
            controller = liveUi.GetComponent<UmaYuSubtitleController>();
            if (controller == null) controller = liveUi.gameObject.AddComponent<UmaYuSubtitleController>();
        }

        controller.Bind(liveUi.LyricsText);
        return controller;
    }

    /// <summary>Clears the song-scoped cues when the stage is torn down. The user's font style is
    /// kept so the next song with custom subtitles inherits it immediately.</summary>
    public static void ClearSongScope()
    {
        var controller = Instance;
        if (controller == null) return;

        controller._cues.Clear();
        controller._musicId = 0;
        controller._trackLabel = "";
        controller._source = "game";
        controller.ApplyStyle();
        controller.Refresh();
    }

    /// <summary>The bundled SIL OFL 1.1 families (pinned) and the user's installed fonts (sorted,
    /// de-duplicated, built-ins removed).</summary>
    public static void AvailableFonts(out List<string> builtin, out List<string> system)
    {
        builtin = new List<string>();
        for (int i = 0; i < BuiltinFamilies.Length; i++)
        {
            if (Resources.Load<Font>(BuiltinResources[i]) != null) builtin.Add(BuiltinFamilies[i]);
        }

        if (_systemFonts == null) _systemFonts = EnumerateSystemFonts();
        system = new List<string>(_systemFonts);
        for (int i = system.Count - 1; i >= 0; i--)
        {
            if (builtin.Contains(system[i])) system.RemoveAt(i);
        }
    }

    /// <summary>Reads the font families installed on this machine once per process.</summary>
    private static string[] EnumerateSystemFonts()
    {
        string[] names;
        try
        {
            names = Font.GetOSInstalledFontNames();
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[subtitle] OS font enumeration failed: " + ex.Message);
            return new string[0];
        }

        var unique = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        if (names != null)
        {
            for (int i = 0; i < names.Length; i++)
            {
                string name = names[i];
                if (!string.IsNullOrWhiteSpace(name)) unique.Add(name.Trim());
            }
        }
        var list = new List<string>(unique);
        return list.ToArray();
    }

    /// <summary>Parks the given `#RRGGBB` color, keeping the current one when it cannot be parsed.</summary>
    public static bool TryParseColor(string hex, out Color color)
    {
        color = Color.white;
        if (string.IsNullOrEmpty(hex)) return false;

        string value = hex.Trim();
        if (value.Length > 0 && value[0] == '#') value = value.Substring(1);
        if (value.Length != 6) return false;

        int r, g, b;
        if (!int.TryParse(value.Substring(0, 2), System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture, out r)) return false;
        if (!int.TryParse(value.Substring(2, 2), System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture, out g)) return false;
        if (!int.TryParse(value.Substring(4, 2), System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture, out b)) return false;

        color = new Color(r / 255f, g / 255f, b / 255f, 1f);
        return true;
    }

    /// <summary>Formats a color as uppercase `#RRGGBB`.</summary>
    public static string ColorToHex(Color color)
    {
        int r = Mathf.Clamp(Mathf.RoundToInt(color.r * 255f), 0, 255);
        int g = Mathf.Clamp(Mathf.RoundToInt(color.g * 255f), 0, 255);
        int b = Mathf.Clamp(Mathf.RoundToInt(color.b * 255f), 0, 255);
        return "#" + r.ToString("X2") + g.ToString("X2") + b.ToString("X2");
    }

    /// <summary>Whether a font size is inside the accepted range.</summary>
    public static bool IsSupportedFontSize(int size)
    {
        return size >= MinFontSize && size <= MaxFontSize;
    }

    /// <summary>Binds the lyric label of the current scene and snapshots its original style. Called
    /// every frame from the viewer, so an already-bound label is a no-op.</summary>
    private void Bind(Text text)
    {
        Instance = this;
        if (text == null || text == _text) return;

        _text = text;
        if (_cachedText != text)
        {
            CacheOriginalStyle(text);
            _cachedText = text;
        }
        ApplyStyle();
    }

    /// <summary>Records the scene's own lyric style so game subtitles can be restored exactly.</summary>
    private void CacheOriginalStyle(Text text)
    {
        _originalFont = text.font;
        _originalFontSize = text.fontSize;
        _originalFontStyle = text.fontStyle;
        _originalColor = text.color;
        _originalLineSpacing = text.lineSpacing;
        _originalHorizontalOverflow = text.horizontalOverflow;
        _originalVerticalOverflow = text.verticalOverflow;
        _originalAlignment = text.alignment;

        RectTransform rect = text.rectTransform;
        if (rect != null)
        {
            _originalOffsetMin = rect.offsetMin;
            _originalOffsetMax = rect.offsetMax;
            _originalAnchoredPosition = rect.anchoredPosition;
            _originalSizeDelta = rect.sizeDelta;
        }

        _outline = text.GetComponent<Outline>();
        _outlineAdded = _outline == null;
        _originalOutlinePresent = !_outlineAdded;
        if (_outline != null)
        {
            _originalOutlineEnabled = _outline.enabled;
            _originalOutlineColor = _outline.effectColor;
            _originalOutlineDistance = _outline.effectDistance;
        }
    }

    /// <summary>Binary-searches the active cue: the last one starting at or before `time`, and only
    /// while `time` is still inside it (instrumental gaps render nothing).</summary>
    private string ActiveCueText(float time)
    {
        if (_cues.Count == 0) return "";

        int low = 0;
        int high = _cues.Count - 1;
        int found = -1;
        while (low <= high)
        {
            int mid = (low + high) / 2;
            if (_cues[mid].StartSec <= time)
            {
                found = mid;
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }
        if (found < 0) return "";

        UmaYuSubtitleCue cue = _cues[found];
        return time < cue.EndSec ? cue.Text : "";
    }

    /// <summary>Whether the loaded custom cues belong to the song the director is playing.</summary>
    private bool CuesMatchCurrentSong()
    {
        if (_musicId == 0) return false;
        Director director = Director.instance;
        if (director == null || !director._isLiveSetup) return false;
        return director.MusicId == _musicId;
    }

    /// <summary>The lyric line to show at `time`: the custom cue when a matching custom track is
    /// active, otherwise the song's own game lyrics.</summary>
    public string EvaluateText(float time, List<UmaLyricsData> gameLyrics)
    {
        if (_source == "custom" && _cues.Count > 0 && CuesMatchCurrentSong())
        {
            return ActiveCueText(time);
        }

        if (gameLyrics == null) return "";
        return UmaUtility.GetCurrentLyrics(time, gameLyrics);
    }

    /// <summary>Recomputes the visible lyric at the director's current time. Used by the IPC
    /// handlers so a paused frame updates the moment a subtitle or style arrives.</summary>
    public void Refresh()
    {
        if (_text == null) return;

        Director director = Director.instance;
        float time = director != null ? director._liveCurrentTime : 0f;
        List<UmaLyricsData> gameLyrics = LiveViewerUI.Instance != null
            ? LiveViewerUI.Instance.CurrentLyrics
            : null;

        ApplyStyle();
        _text.text = EvaluateText(time, gameLyrics);
    }

    /// <summary>Applies the custom track (or switches back to game subtitles).</summary>
    public void SetCustomLyrics(int musicId, string source, string trackLabel,
        List<UmaYuSubtitleCue> cues)
    {
        _source = source == "custom" ? "custom" : "game";
        if (_source == "custom")
        {
            _musicId = musicId;
            _trackLabel = trackLabel ?? "";
            _cues.Clear();
            if (cues != null) _cues.AddRange(cues);
        }
        Refresh();
    }

    /// <summary>Applies a custom font style; `null` fields keep their current value.</summary>
    public void SetStyle(string fontFamily, int? fontSize, bool? bold, bool? italic, string colorHex)
    {
        if (!string.IsNullOrWhiteSpace(fontFamily)) _fontFamily = fontFamily.Trim();

        if (fontSize.HasValue && IsSupportedFontSize(fontSize.Value)) _fontSize = fontSize.Value;

        if (bold.HasValue) _bold = bold.Value;
        if (italic.HasValue) _italic = italic.Value;

        Color parsed;
        if (TryParseColor(colorHex, out parsed)) _color = parsed;

        Refresh();
    }

    /// <summary>Restores the requested style on the bound label.</summary>
    private void ApplyStyle()
    {
        if (_text == null) return;

        if (_source != "custom")
        {
            RestoreOriginalStyle();
            return;
        }

        _text.font = ResolveFont(_fontFamily, _fontSize);
        _text.fontSize = _fontSize;
        _text.fontStyle = _bold
            ? (_italic ? FontStyle.BoldAndItalic : FontStyle.Bold)
            : (_italic ? FontStyle.Italic : FontStyle.Normal);
        _text.color = _color;
        _text.lineSpacing = CustomLineSpacing;
        _text.horizontalOverflow = HorizontalWrapMode.Wrap;
        _text.verticalOverflow = VerticalWrapMode.Overflow;
        _text.alignment = _originalAlignment;

        RectTransform rect = _text.rectTransform;
        if (rect != null)
        {
            Vector2 min = rect.offsetMin;
            Vector2 max = rect.offsetMax;
            min.x = CustomSidePadding;
            max.x = -CustomSidePadding;
            rect.offsetMin = min;
            rect.offsetMax = max;
        }

        EnsureOutline();
        if (_outline != null)
        {
            _outline.enabled = true;
            _outline.effectColor = new Color(0f, 0f, 0f, CustomOutlineAlpha);
            _outline.effectDistance = new Vector2(CustomOutlineDistance, -CustomOutlineDistance);
        }
    }

    /// <summary>Puts the label back exactly the way the scene authored it.</summary>
    private void RestoreOriginalStyle()
    {
        _text.font = _originalFont;
        _text.fontSize = _originalFontSize;
        _text.fontStyle = _originalFontStyle;
        _text.color = _originalColor;
        _text.lineSpacing = _originalLineSpacing;
        _text.horizontalOverflow = _originalHorizontalOverflow;
        _text.verticalOverflow = _originalVerticalOverflow;
        _text.alignment = _originalAlignment;

        RectTransform rect = _text.rectTransform;
        if (rect != null)
        {
            rect.offsetMin = _originalOffsetMin;
            rect.offsetMax = _originalOffsetMax;
            rect.anchoredPosition = _originalAnchoredPosition;
            rect.sizeDelta = _originalSizeDelta;
        }

        if (_outline != null)
        {
            if (_originalOutlinePresent)
            {
                _outline.enabled = _originalOutlineEnabled;
                _outline.effectColor = _originalOutlineColor;
                _outline.effectDistance = _originalOutlineDistance;
            }
            else
            {
                _outline.enabled = false;
            }
        }
    }

    /// <summary>Makes sure the lyric label carries an <see cref="Outline"/> for custom text.</summary>
    private void EnsureOutline()
    {
        if (_outline == null && _text != null) _outline = _text.GetComponent<Outline>();
        if (_outline == null && _text != null)
        {
            _outline = _text.gameObject.AddComponent<Outline>();
            _outlineAdded = true;
        }
    }

    /// <summary>Resolves a bundled SIL OFL 1.1 family from Resources, or creates (and caches) a
    /// dynamic font from a family installed on this machine. Falls back to Noto Sans.</summary>
    private Font ResolveFont(string family, int size)
    {
        int builtinIndex = Array.IndexOf(BuiltinFamilies, family);
        if (builtinIndex >= 0)
        {
            Font bundled = Resources.Load<Font>(BuiltinResources[builtinIndex]);
            if (bundled != null) return bundled;
        }
        else if (!string.IsNullOrEmpty(family))
        {
            string key = family + "|" + size;
            Font cached;
            if (_fontCache.TryGetValue(key, out cached) && cached != null) return cached;

            Font dynamicFont = null;
            try
            {
                dynamicFont = Font.CreateDynamicFontFromOSFont(family, size);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[subtitle] OS font '" + family + "' failed: " + ex.Message);
            }
            if (dynamicFont != null)
            {
                ReleaseDynamicFonts();
                _fontCache[key] = dynamicFont;
                _dynamicFonts.Add(dynamicFont);
                return dynamicFont;
            }
        }

        Font fallback = Resources.Load<Font>(BuiltinResources[0]);
        if (fallback != null) return fallback;
        return _originalFont;
    }

    /// <summary>Destroys the dynamic fonts of the previous family so their atlases do not leak.</summary>
    private void ReleaseDynamicFonts()
    {
        for (int i = 0; i < _dynamicFonts.Count; i++)
        {
            if (_dynamicFonts[i] != null) Destroy(_dynamicFonts[i]);
        }
        _dynamicFonts.Clear();
        _fontCache.Clear();
    }

    private void OnDestroy()
    {
        ReleaseDynamicFonts();
        if (Instance == this) Instance = null;
    }
}
