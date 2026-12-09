using System;
using UnityEngine;

/// <summary>
/// Centralized localization (`en` / `vi`) and theme palette (`dark` / `light` + accent color)
/// for all Race 3D screen overlays (<see cref="UmaYuRaceStaging"/>,
/// <see cref="UmaYuRaceIntro"/>, <see cref="UmaYuRaceHud"/>, <see cref="UmaYuRaceResult"/>).
/// </summary>
public static class UmaYuRaceUiTheme
{
    public const string LangEn = "en";
    public const string LangVi = "vi";
    public const string ThemeDark = "dark";
    public const string ThemeLight = "light";

    public static string Lang { get; private set; } = LangEn;
    public static string ThemeMode { get; private set; } = ThemeDark;
    public static Color AccentRaw { get; private set; } = UmaYuLiveUi.Accent;

    public static bool IsVietnamese => string.Equals(Lang, LangVi, StringComparison.OrdinalIgnoreCase);
    public static bool IsLight => string.Equals(ThemeMode, ThemeLight, StringComparison.OrdinalIgnoreCase);

    /// <summary>Resets preferences to protocol defaults (`en`, `dark`, default accent).</summary>
    public static void ResetToDefaults()
    {
        Lang = LangEn;
        ThemeMode = ThemeDark;
        AccentRaw = UmaYuLiveUi.Accent;
    }

    /// <summary>
    /// Applies any non-null preference fields; unknown `lang`/`theme` fall back cleanly to
    /// `"en"` / `"dark"`, and invalid `accentHex` leaves the current accent untouched.
    /// </summary>
    public static void Apply(string lang, string theme, string accentHex)
    {
        if (lang != null)
        {
            Lang = string.Equals(lang.Trim(), LangVi, StringComparison.OrdinalIgnoreCase)
                ? LangVi
                : LangEn;
        }
        if (theme != null)
        {
            ThemeMode = string.Equals(theme.Trim(), ThemeLight, StringComparison.OrdinalIgnoreCase)
                ? ThemeLight
                : ThemeDark;
        }
        if (!string.IsNullOrWhiteSpace(accentHex))
        {
            string trimmed = accentHex.Trim();
            if (!trimmed.StartsWith("#", StringComparison.Ordinal)) trimmed = "#" + trimmed;
            if (ColorUtility.TryParseHtmlString(trimmed, out Color parsed))
            {
                parsed.a = 1f;
                AccentRaw = parsed;
            }
        }
    }

    // ==========================================
    // PALETTE
    // ==========================================

    public static Color ScrimStaging => IsLight
        ? new Color(0.05f, 0.07f, 0.11f, 0.34f)
        : new Color(0f, 0f, 0f, 0.62f);

    public static Color ScrimResult => IsLight
        ? new Color(0.05f, 0.07f, 0.11f, 0.28f)
        : new Color(0f, 0f, 0f, 0.45f);

    public static Color CardBg => IsLight
        ? new Color32(0xFA, 0xFB, 0xFC, 0xFF)
        : UmaYuLiveUi.BgSidebar;

    public static Color TitleCardBg => IsLight
        ? new Color(0.98f, 0.985f, 0.992f, 0.93f)
        : new Color(0.09f, 0.10f, 0.12f, 0.84f);

    public static Color HudStripBg => IsLight
        ? new Color(0.968f, 0.974f, 0.982f, 0.90f)
        : new Color(0.086f, 0.090f, 0.098f, 0.78f);

    public static Color ToastBg => IsLight
        ? new Color(0.985f, 0.988f, 0.994f, 0.96f)
        : new Color(0.106f, 0.114f, 0.135f, 0.94f);

    public static Color ControlBg => IsLight
        ? new Color32(0xE5, 0xE7, 0xEB, 0xFF)
        : UmaYuLiveUi.BgControl;

    public static Color TrackBg => IsLight
        ? new Color32(0xD1, 0xD5, 0xDB, 0xFF)
        : UmaYuLiveUi.ScrollThumb;

    public static Color Divider => IsLight
        ? new Color(0f, 0f, 0f, 0.10f)
        : new Color(1f, 1f, 1f, 0.08f);

    public static Color TextActive => IsLight
        ? new Color32(0x11, 0x18, 0x27, 0xFF)
        : UmaYuLiveUi.TextActive;

    public static Color TextPrimary => IsLight
        ? new Color32(0x1D, 0x21, 0x29, 0xFF)
        : UmaYuLiveUi.TextPrimary;

    public static Color TextMuted => IsLight
        ? new Color32(0x5D, 0x65, 0x72, 0xFF)
        : UmaYuLiveUi.TextMuted;

    public static Color Accent => EnsureAccentContrast(AccentRaw, CardBg);
    public static Color AccentOnHud => EnsureAccentContrast(AccentRaw, HudStripBg);
    public static Color AccentFill => AccentRaw;
    public static Color OnAccent => RelativeLuminance(AccentFill) > 0.35f
        ? new Color32(0x14, 0x16, 0x1B, 0xFF)
        : Color.white;

    public static Color RowHighlight
    {
        get
        {
            Color a = Accent;
            return new Color(a.r, a.g, a.b, IsLight ? 0.13f : 0.18f);
        }
    }

    public static Color MedalGold => UmaYuLiveUi.Yellow;
    public static Color MedalSilver => new Color(0.78f, 0.81f, 0.85f);
    public static Color MedalBronze => new Color(0.80f, 0.55f, 0.35f);

    public static Color MedalColor(int order)
    {
        if (order == 1) return MedalGold;
        if (order == 2) return MedalSilver;
        if (order == 3) return MedalBronze;
        return ControlBg;
    }

    public static Color MedalRankTextColor(int order)
    {
        return order <= 3 ? new Color32(0x1E, 0x1F, 0x22, 0xFF) : TextPrimary;
    }

    private static float RelativeLuminance(Color c)
    {
        float Linear(float ch) => ch <= 0.03928f ? ch / 12.92f : Mathf.Pow((ch + 0.055f) / 1.055f, 2.4f);
        return 0.2126f * Linear(c.r) + 0.7152f * Linear(c.g) + 0.0722f * Linear(c.b);
    }

    private static float ContrastRatio(Color a, Color b)
    {
        float la = RelativeLuminance(a);
        float lb = RelativeLuminance(b);
        return (Mathf.Max(la, lb) + 0.05f) / (Mathf.Min(la, lb) + 0.05f);
    }

    private static Color EnsureAccentContrast(Color accent, Color surface)
    {
        Color opaqueSurface = new Color(surface.r, surface.g, surface.b, 1f);
        if (ContrastRatio(accent, opaqueSurface) >= 3.6f) return accent;

        Color target = RelativeLuminance(opaqueSurface) > 0.5f
            ? new Color(0.06f, 0.08f, 0.12f, 1f)
            : new Color(0.95f, 0.96f, 0.98f, 1f);
        for (int step = 1; step <= 10; step++)
        {
            Color candidate = Color.Lerp(accent, target, step * 0.1f);
            if (ContrastRatio(candidate, opaqueSurface) >= 4.5f) return candidate;
        }
        return target;
    }

    // ==========================================
    // LOCALIZATION (EN / VI)
    // ==========================================

    public static string StagingTitle(bool isPaddock)
    {
        if (isPaddock) return "PADDOCK";
        return IsVietnamese ? "XUẤT PHÁT" : "ENTRY";
    }

    public static string StagingReady() => IsVietnamese ? "SẴN SÀNG" : "READY";

    public static string StagingStartsIn(float remainingSecs)
    {
        string prefix = IsVietnamese ? "BẮT ĐẦU SAU " : "STARTS IN ";
        return prefix + Mathf.Max(0f, remainingSecs).ToString("0.0") + "s";
    }

    public static string StagingGateHeader() => IsVietnamese ? "Ô" : "GATE";
    public static string StagingNameHeader() => IsVietnamese ? "TÊN" : "NAME";
    public static string StagingStrategyHeader() => IsVietnamese ? "CHIẾN THUẬT" : "STRATEGY";
    public static string StagingFooter() => IsVietnamese
        ? "Thứ tự xuất phát lấy từ Race sim · UmaYu Race 3D"
        : "Starting order from Race sim · UmaYu Race 3D";

    public static string StrategyName(int strategy)
    {
        if (IsVietnamese)
        {
            switch (strategy)
            {
                case 1: return "Nige · Tiên phong";
                case 2: return "Senkou · Bám trước";
                case 3: return "Sasi · Bám sau";
                case 4: return "Oikomi · Đuổi cuối";
                case 5: return "Oonige · Bứt phá";
                default: return "—";
            }
        }
        switch (strategy)
        {
            case 1: return "Front Runner";
            case 2: return "Pace Chaser";
            case 3: return "Late Surger";
            case 4: return "End Closer";
            case 5: return "Runaway";
            default: return "—";
        }
    }

    public static string ResultToggleLabel(bool visible)
    {
        if (IsVietnamese) return visible ? "ẨN BẢNG" : "HIỆN BẢNG";
        return visible ? "HIDE BOARD" : "SHOW BOARD";
    }

    public static string ResultTitle() => IsVietnamese ? "KẾT QUẢ" : "RESULT";
    public static string ResultRankHeader() => IsVietnamese ? "HẠNG" : "RANK";
    public static string ResultNameHeader() => IsVietnamese ? "TÊN" : "NAME";
    public static string ResultMarginHeader() => IsVietnamese ? "CÁCH" : "MARGIN";
    public static string ResultTimeHeader() => IsVietnamese ? "THỜI GIAN" : "TIME";
    public static string ResultWinLabel() => IsVietnamese ? "Thắng" : "Win";
    public static string ResultFooter() => IsVietnamese
        ? "Thời gian theo đồng hồ game · thứ hạng lấy từ trace của simulator · UmaYu Race 3D"
        : "Game-clock times · standings from simulator trace · UmaYu Race 3D";

    private static readonly string[] GroundsEn = { "Firm", "Good", "Soft", "Heavy" };
    private static readonly string[] GroundsVi = { "Tốt", "Khá", "Mềm", "Nặng" };
    private static readonly string[] WeathersEn = { "Sunny", "Cloudy", "Rainy", "Snowy" };
    private static readonly string[] WeathersVi = { "Nắng", "Nhiều mây", "Mưa", "Tuyết" };
    private static readonly string[] SeasonsEn = { "Spring", "Summer", "Autumn", "Winter" };
    private static readonly string[] SeasonsVi = { "Xuân", "Hạ", "Thu", "Đông" };

    public static string SurfaceLabel(int surface)
    {
        if (surface == 1) return IsVietnamese ? "Cỏ" : "Turf";
        if (surface == 2) return IsVietnamese ? "Đất" : "Dirt";
        return null;
    }

    public static string TurnLabel(int turn)
    {
        if (turn == 1) return IsVietnamese ? "Phải" : "Right";
        if (turn == 2) return IsVietnamese ? "Trái" : "Left";
        if (turn == 3 || turn == 4) return IsVietnamese ? "Thẳng" : "Straight";
        return null;
    }

    public static string InoutLabel(int inout)
    {
        if (inout == 1) return IsVietnamese ? "Vòng trong" : "Inner";
        if (inout == 2) return IsVietnamese ? "Vòng ngoài" : "Outer";
        return null;
    }

    public static string GroundLabel(int code)
    {
        string[] table = IsVietnamese ? GroundsVi : GroundsEn;
        return code >= 1 && code <= table.Length ? table[code - 1] : null;
    }

    public static string WeatherLabel(int code)
    {
        string[] table = IsVietnamese ? WeathersVi : WeathersEn;
        return code >= 1 && code <= table.Length ? table[code - 1] : null;
    }

    public static string SeasonLabel(int code)
    {
        string[] table = IsVietnamese ? SeasonsVi : SeasonsEn;
        return code >= 1 && code <= table.Length ? table[code - 1] : null;
    }

    public static string TimeLabel(int time)
    {
        if (time == 2) return IsVietnamese ? "Trưa" : "Midday";
        if (time == 3) return IsVietnamese ? "Chiều" : "Evening";
        if (time == 4) return IsVietnamese ? "Tối" : "Night";
        return null;
    }

    public static string CourseFallback(int courseId)
    {
        return (IsVietnamese ? "Đường đua " : "Course ") + courseId;
    }

    public static string UmasCount(int count)
    {
        return IsVietnamese ? (count + " uma") : (count + " umas");
    }

    public static string HudLastSpurt() => IsVietnamese ? "NƯỚC RÚT" : "LAST SPURT";
    public static string HudStart() => IsVietnamese ? "XUẤT PHÁT" : "START";
    public static string HudGoal() => IsVietnamese ? "ĐÍCH" : "GOAL";

    public static string HudRemainingMetres(int metres)
    {
        return IsVietnamese ? ("còn " + metres + " m") : (metres + " m left");
    }

    public static string HudRankOrdinal(int rank)
    {
        if (IsVietnamese) return "Hạng " + rank;
        int tail = rank % 100;
        int suffix = tail >= 11 && tail <= 13 ? 0 : rank % 10;
        string ending = suffix == 1 ? "st" : suffix == 2 ? "nd" : suffix == 3 ? "rd" : "th";
        return rank + ending;
    }
}
