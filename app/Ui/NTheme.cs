using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using NHelper.Enums;
using NHelper.Helpers;
using NHelper.Managers;

namespace NHelper.Ui;

public enum ThemePreference
{
    Dark = 0,
    Light = 1,
    System = 2
}

public enum TrayIconStyle
{
    Logo = 0,
    CpuTemp = 1,
    ModeLetter = 2
}

public enum AccentPreset
{
    NitroOrange = 0,
    NitroRed = 1,
    PredatorBlue = 2,
    Emerald = 3
}

public sealed record NPalette(
    bool IsDark,
    Color Surface,
    Color Card,
    Color Tile,
    Color TileHover,
    Color TilePressed,
    Color InputBg,
    Color Border,
    Color BorderSubtle,
    Color Divider,
    Color TextPrimary,
    Color TextSecondary,
    Color TextMuted,
    Color Accent,
    Color AccentHover,
    Color ChartBg,
    Color ChartGrid,
    Color Success,
    Color Warning,
    Color Danger);

/// <summary>
/// Centralized theme tokens, semantic mode colors, and Windows 11 DWM chrome helpers for N-Helper.
/// Clean-room MIT implementation.
/// </summary>
public static class NTheme
{
    public const string ThemeSettingKey = "UiThemeMode";
    public const string AccentColorKey = "UiAccentPreset";
    public const string TrayIconStyleKey = "TrayIconStyle";
    public const string PinMainPopupKey = "MainPopupPinned";
    public const string AutoHidePopupKey = "MainPopupAutoHide";
    public const string PopupFadeInKey = "PopupFadeIn";

    public static readonly Color NitroOrangeAccent = Color.FromArgb(255, 107, 0);   // #FF6B00
    public static readonly Color NitroRedAccent = Color.FromArgb(229, 26, 46);      // #E51A2E
    public static readonly Color PredatorBlueAccent = Color.FromArgb(0, 168, 255);  // #00A8FF
    public static readonly Color EmeraldAccent = Color.FromArgb(6, 180, 138);       // #06B48A

    // Semantic mode colors (hardware mode-LED style: White / Nitro Orange / Red / Purple + Emerald Eco)
    public static readonly Color EcoColor = Color.FromArgb(6, 180, 138);            // #06B48A
    public static readonly Color QuietColor = Color.FromArgb(240, 242, 245);        // #F0F2F5
    public static readonly Color BalancedColor = NitroOrangeAccent;                 // #FF6B00
    public static readonly Color PerformanceColor = Color.FromArgb(240, 40, 60);    // #F0283C
    public static readonly Color TurboColor = Color.FromArgb(214, 43, 255);         // #D62BFF

    // Semantic UI accent colors for non-mode controls (CPU fan curve, Auto/CoolBoost/Hybrid, Max/Discrete/Quit/Hot temp)
    public static readonly Color InfoBlue = Color.FromArgb(58, 174, 239);           // #3AAEEF
    public static readonly Color HotRed = Color.FromArgb(255, 59, 31);              // #FF3B1F

    public static readonly Color DarkInk = Color.FromArgb(24, 24, 30);              // #18181E

    public static readonly NPalette DarkPalette = new(
        IsDark: true,
        Surface: Color.FromArgb(28, 28, 30),        // #1C1C1E
        Card: Color.FromArgb(36, 36, 40),           // #242428
        Tile: Color.FromArgb(42, 42, 47),           // #2A2A2F
        TileHover: Color.FromArgb(52, 52, 59),      // #34343B
        TilePressed: Color.FromArgb(34, 34, 39),    // #222227
        InputBg: Color.FromArgb(35, 35, 40),        // #232328
        Border: Color.FromArgb(60, 60, 68),         // #3C3C44
        BorderSubtle: Color.FromArgb(47, 47, 54),   // #2F2F36
        Divider: Color.FromArgb(48, 48, 55),        // #303037
        TextPrimary: Color.FromArgb(244, 244, 246), // #F4F4F6
        TextSecondary: Color.FromArgb(164, 164, 174),
        TextMuted: Color.FromArgb(116, 116, 128),
        Accent: Color.FromArgb(255, 107, 0),        // #FF6B00 Nitro Orange
        AccentHover: Color.FromArgb(255, 129, 38),  // #FF8126
        ChartBg: Color.FromArgb(23, 23, 26),        // #17171A
        ChartGrid: Color.FromArgb(46, 46, 54),      // #2E2E36
        Success: Color.FromArgb(6, 180, 138),
        Warning: Color.FromArgb(245, 158, 11),
        Danger: Color.FromArgb(239, 68, 68));

    public static readonly NPalette LightPalette = new(
        IsDark: false,
        Surface: Color.FromArgb(243, 243, 246),     // #F3F3F6
        Card: Color.FromArgb(255, 255, 255),        // #FFFFFF
        Tile: Color.FromArgb(255, 255, 255),        // #FFFFFF
        TileHover: Color.FromArgb(237, 237, 243),   // #EDEDF3
        TilePressed: Color.FromArgb(226, 226, 234), // #E2E2EA
        InputBg: Color.FromArgb(255, 255, 255),     // #FFFFFF
        Border: Color.FromArgb(212, 212, 222),      // #D4D4DE
        BorderSubtle: Color.FromArgb(228, 228, 236),
        Divider: Color.FromArgb(222, 222, 231),
        TextPrimary: Color.FromArgb(24, 24, 27),    // #18181B
        TextSecondary: Color.FromArgb(94, 94, 108),
        TextMuted: Color.FromArgb(138, 138, 152),
        Accent: Color.FromArgb(232, 93, 0),         // #E85D00
        AccentHover: Color.FromArgb(255, 107, 0),   // #FF6B00
        ChartBg: Color.FromArgb(250, 250, 253),     // #FAFAFD
        ChartGrid: Color.FromArgb(226, 226, 235),   // #E2E2EB
        Success: Color.FromArgb(5, 150, 114),
        Warning: Color.FromArgb(217, 119, 6),
        Danger: Color.FromArgb(220, 38, 38));

    private static ThemePreference? _overrideForCapture;
    private static AccentPreset? _accentOverrideForCapture;

    public static ThemePreference Preference
    {
        get
        {
            if (_overrideForCapture.HasValue) return _overrideForCapture.Value;
            var raw = SettingsManager.Get(ThemeSettingKey, "Dark");
            return raw.ToLowerInvariant() switch
            {
                "light" => ThemePreference.Light,
                "system" => ThemePreference.System,
                _ => ThemePreference.Dark
            };
        }
    }

    public static AccentPreset Accent
    {
        get
        {
            if (_accentOverrideForCapture.HasValue) return _accentOverrideForCapture.Value;
            var raw = SettingsManager.Get(AccentColorKey, "NitroOrange");
            return ParseAccentPreset(raw);
        }
    }

    public static AccentPreset ParseAccentPreset(string? raw) => (raw ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "nitrored" or "red" => AccentPreset.NitroRed,
        "predatorblue" or "predator" or "blue" => AccentPreset.PredatorBlue,
        "emerald" or "green" => AccentPreset.Emerald,
        _ => AccentPreset.NitroOrange
    };

    public static void SetAccent(AccentPreset preset)
    {
        var str = preset switch
        {
            AccentPreset.NitroRed => "NitroRed",
            AccentPreset.PredatorBlue => "PredatorBlue",
            AccentPreset.Emerald => "Emerald",
            _ => "NitroOrange"
        };
        SettingsManager.Save(AccentColorKey, str);
        AppEvents.RaiseAppearanceChanged();
    }

    public static void SetPreference(ThemePreference pref)
    {
        var str = pref switch
        {
            ThemePreference.Light => "Light",
            ThemePreference.System => "System",
            _ => "Dark"
        };
        SettingsManager.Save(ThemeSettingKey, str);
        AppEvents.RaiseAppearanceChanged();
    }

    internal static void SetCaptureOverride(ThemePreference? pref) => _overrideForCapture = pref;
    internal static void SetAccentCaptureOverride(AccentPreset? preset) => _accentOverrideForCapture = preset;

    public static bool IsDarkMode => Preference switch
    {
        ThemePreference.Light => false,
        ThemePreference.System => IsWindowsAppsDark(),
        _ => true
    };

    public static (Color Accent, Color AccentHover) GetAccentPair(AccentPreset preset, bool isDark) => (preset, isDark) switch
    {
        (AccentPreset.NitroRed, true) => (Color.FromArgb(229, 26, 46), Color.FromArgb(244, 63, 94)),
        (AccentPreset.NitroRed, false) => (Color.FromArgb(209, 20, 42), Color.FromArgb(229, 26, 46)),
        (AccentPreset.PredatorBlue, true) => (Color.FromArgb(0, 168, 255), Color.FromArgb(56, 189, 248)),
        (AccentPreset.PredatorBlue, false) => (Color.FromArgb(0, 134, 214), Color.FromArgb(0, 168, 255)),
        (AccentPreset.Emerald, true) => (Color.FromArgb(6, 180, 138), Color.FromArgb(16, 185, 129)),
        (AccentPreset.Emerald, false) => (Color.FromArgb(5, 150, 114), Color.FromArgb(6, 180, 138)),
        (_, true) => (Color.FromArgb(255, 107, 0), Color.FromArgb(255, 129, 38)),
        (_, false) => (Color.FromArgb(232, 93, 0), Color.FromArgb(255, 107, 0))
    };

    public static Color BrandAccent => GetAccentPair(Accent, isDark: true).Accent;

    public static NPalette GetPalette(bool isDark, AccentPreset accent)
    {
        var basePalette = isDark ? DarkPalette : LightPalette;
        var (acc, hover) = GetAccentPair(accent, isDark);
        return basePalette with { Accent = acc, AccentHover = hover };
    }

    public static NPalette Current => GetPalette(IsDarkMode, Accent);

    public static TrayIconStyle TrayStyle
    {
        get
        {
            var raw = SettingsManager.Get(TrayIconStyleKey, "Logo");
            return raw.ToLowerInvariant() switch
            {
                "cputemp" => TrayIconStyle.CpuTemp,
                "modeletter" => TrayIconStyle.ModeLetter,
                _ => TrayIconStyle.Logo
            };
        }
    }

    public static void SetTrayStyle(TrayIconStyle style)
    {
        var str = style switch
        {
            TrayIconStyle.CpuTemp => "CpuTemp",
            TrayIconStyle.ModeLetter => "ModeLetter",
            _ => "Logo"
        };
        SettingsManager.Save(TrayIconStyleKey, str);
        AppEvents.RaiseAppearanceChanged();
    }

    public static Color GetModeColor(PowerProfile profile) => profile switch
    {
        PowerProfile.Eco => EcoColor,
        PowerProfile.Quiet => QuietColor,
        PowerProfile.Balanced => BalancedColor,
        PowerProfile.Performance => PerformanceColor,
        PowerProfile.Turbo => TurboColor,
        _ => BrandAccent
    };

    public static string GetModeShortLetter(PowerProfile profile) => profile switch
    {
        PowerProfile.Eco => "E",
        PowerProfile.Quiet => "Q",
        PowerProfile.Balanced => "B",
        PowerProfile.Performance => "P",
        PowerProfile.Turbo => "T",
        _ => "N"
    };

    public static Color WithAlpha(Color color, int alpha) =>
        Color.FromArgb(Math.Clamp(alpha, 0, 255), color.R, color.G, color.B);

    public static Color Blend(Color bg, Color fg, float amount)
    {
        amount = Math.Clamp(amount, 0f, 1f);
        int r = (int)Math.Round(bg.R + (fg.R - bg.R) * amount);
        int g = (int)Math.Round(bg.G + (fg.G - bg.G) * amount);
        int b = (int)Math.Round(bg.B + (fg.B - bg.B) * amount);
        return Color.FromArgb(255, Math.Clamp(r, 0, 255), Math.Clamp(g, 0, 255), Math.Clamp(b, 0, 255));
    }

    /// <summary>
    /// Computes WCAG 2.1 relative luminance in the range [0, 1].
    /// </summary>
    public static double GetRelativeLuminance(Color color)
    {
        static double Linearize(byte channel)
        {
            double c = channel / 255.0;
            return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Linearize(color.R) +
               0.7152 * Linearize(color.G) +
               0.0722 * Linearize(color.B);
    }

    /// <summary>
    /// Computes WCAG 2.1 contrast ratio in the range [1, 21].
    /// </summary>
    public static double GetContrastRatio(Color first, Color second)
    {
        double l1 = GetRelativeLuminance(first);
        double l2 = GetRelativeLuminance(second);
        double lighter = Math.Max(l1, l2);
        double darker = Math.Min(l1, l2);
        return (lighter + 0.05) / (darker + 0.05);
    }

    /// <summary>
    /// Returns true for light surfaces/badges (such as Quiet #F0F2F5) that require dark ink
    /// foreground glyphs instead of white.
    /// </summary>
    public static bool IsLightColor(Color color) => GetRelativeLuminance(color) >= 0.5;

    /// <summary>
    /// Picks crisp dark ink (#18181E) on light fills/badges and pure white on saturated or dark colors.
    /// </summary>
    public static Color GetContrastingForeground(Color background) =>
        IsLightColor(background) ? DarkInk : Color.White;

    /// <summary>
    /// Returns <paramref name="foreground"/> unchanged when it already satisfies
    /// <paramref name="minContrast"/> against <paramref name="background"/>; otherwise blends
    /// minimally toward dark slate (on light backgrounds) or off-white (on dark backgrounds).
    /// </summary>
    public static Color EnsureContrast(Color foreground, Color background, double minContrast)
    {
        if (minContrast <= 1.0 || GetContrastRatio(foreground, background) >= minContrast)
            return foreground;

        Color target = IsLightColor(background)
            ? Color.FromArgb(24, 28, 36)
            : Color.FromArgb(244, 244, 246);

        float lo = 0f;
        float hi = 1f;
        Color best = target;
        for (int i = 0; i < 12; i++)
        {
            float mid = (lo + hi) * 0.5f;
            var candidate = Blend(foreground, target, mid);
            if (GetContrastRatio(candidate, background) >= minContrast)
            {
                best = candidate;
                hi = mid;
            }
            else
            {
                lo = mid;
            }
        }

        return best;
    }

    internal static Color WarningOnSurface(NPalette palette) => EnsureContrast(palette.Warning, palette.Surface, 4.5);

    /// <summary>
    /// Walks up the parent chain to find the first opaque background color (never Color.Transparent,
    /// which paints white in GDI+ FillRectangle / DrawToBitmap).
    /// </summary>
    public static Color ResolveOpaqueBg(System.Windows.Forms.Control? parent, NPalette palette)
    {
        var cur = parent;
        while (cur != null)
        {
            if (cur.BackColor.A == 255 && cur.BackColor != Color.Transparent)
                return cur.BackColor;
            cur = cur.Parent;
        }
        return palette.Surface;
    }

    public static GraphicsPath CreateRoundedRect(RectangleF rect, float radius)
    {
        var path = new GraphicsPath();
        float r = Math.Max(0.5f, Math.Min(radius, Math.Min(rect.Width, rect.Height) / 2f));
        float d = r * 2f;
        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    public static bool IsWindowsAppsDark()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            var val = key?.GetValue("AppsUseLightTheme");
            return val is int i && i == 0;
        }
        catch
        {
            return true;
        }
    }

    public static void ApplyDwmChrome(IntPtr hwnd, NPalette palette)
    {
        if (hwnd == IntPtr.Zero) return;
        try
        {
            int dark = palette.IsDark ? 1 : 0;
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));

            int corner = DWMWCP_ROUND;
            DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));

            // Seamless title bar matching Surface background on Windows 11
            int captionColorRef = ColorTranslator.ToWin32(palette.Surface);
            DwmSetWindowAttribute(hwnd, DWMWA_CAPTION_COLOR, ref captionColorRef, sizeof(int));

            int borderColorRef = ColorTranslator.ToWin32(palette.Border);
            DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref borderColorRef, sizeof(int));

            SetWindowTheme(hwnd, palette.IsDark ? "DarkMode_Explorer" : "Explorer", null);
        }
        catch
        {
            // Non-Windows 11 or restricted DWM session; fail gracefully.
        }
    }

    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_BORDER_COLOR = 34;
    private const int DWMWA_CAPTION_COLOR = 35;
    private const int DWMWCP_ROUND = 2;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
    private static extern int SetWindowTheme(IntPtr hwnd, string pszSubAppName, string? pszSubIdList);
}
