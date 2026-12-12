using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Xml.Linq;
using NHelper.Diagnostics;
using NHelper.Helpers;
using NHelper.Managers;

namespace NHelper.Localization;

/// <summary>
/// Lightweight bilingual localization engine (Russian / English, auto-detected from OS locale on first run).
/// Parses embedded Strings.{ru|en}.xml directly via XDocument with zero WPF dependency.
/// </summary>
public static class Loc
{
    public const string SettingKey = "UiLanguage";
    public const string Russian = "ru";
    public const string English = "en";

    private static readonly object Gate = new();
    private static readonly Dictionary<string, Dictionary<string, string>> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static string? _captureOverride;
    private static string _current = LoadSavedLanguage();

    public static event Action<string>? LanguageChanged;

    public static string CurrentLanguage => _captureOverride ?? _current;
    public static bool IsRussian => string.Equals(CurrentLanguage, Russian, StringComparison.OrdinalIgnoreCase);

    public static string Normalize(string? lang) =>
        string.Equals(lang?.Trim(), Russian, StringComparison.OrdinalIgnoreCase) ? Russian : English;

    /// <summary>
    /// Detects default UI language from OS UI culture when no explicit user choice is saved.
    /// Russian Windows locales (ru-RU, ru-KZ, ru-BY, etc.) default to "ru"; all others default to "en".
    /// </summary>
    public static string DetectDefaultLanguage(CultureInfo? culture = null)
    {
        var ui = culture ?? CultureInfo.CurrentUICulture;
        return string.Equals(ui.TwoLetterISOLanguageName, Russian, StringComparison.OrdinalIgnoreCase)
            ? Russian
            : English;
    }

    private static string LoadSavedLanguage()
    {
        var saved = SettingsManager.Get(SettingKey, "");
        return string.IsNullOrWhiteSpace(saved)
            ? DetectDefaultLanguage()
            : Normalize(saved);
    }

    /// <summary>
    /// Overrides the active language in-memory for offscreen UI captures and unit tests
    /// without mutating HKCU\Software\NHelper.
    /// </summary>
    internal static void SetCaptureOverride(string? lang)
    {
        lock (Gate)
        {
            _captureOverride = string.IsNullOrWhiteSpace(lang) ? null : Normalize(lang);
        }
    }

    public static void ReloadFromSettings()
    {
        lock (Gate) _current = LoadSavedLanguage();
    }

    public static string Get(string key)
    {
        var dict = LoadMap(CurrentLanguage);
        if (dict.TryGetValue(key, out var val)) return val;

        var fallback = LoadMap(English);
        if (fallback.TryGetValue(key, out var enVal)) return enVal;

        return key;
    }

    public static string Format(string key, params object[] args)
    {
        try { return string.Format(Get(key), args); }
        catch { return Get(key); }
    }

    internal static IReadOnlyDictionary<string, string> LoadMap(string lang)
    {
        var normalized = Normalize(lang);
        lock (Gate)
        {
            if (Cache.TryGetValue(normalized, out var existing))
                return existing;

            var parsed = ParseEmbeddedResource(normalized);
            Cache[normalized] = parsed;
            return parsed;
        }
    }

    public static void SetLanguage(string lang)
    {
        var normalized = Normalize(lang);
        lock (Gate)
        {
            _current = normalized;
        }

        SettingsManager.Save(SettingKey, normalized);
        LanguageChanged?.Invoke(normalized);
        AppEvents.RaiseLanguageChanged();
    }

    private static Dictionary<string, string> ParseEmbeddedResource(string lang)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        var resourceName = $"NHelper.Localization.Strings.{lang}.xml";
        try
        {
            var assembly = Assembly.GetExecutingAssembly();
            using var stream = assembly.GetManifestResourceStream(resourceName);
            if (stream == null)
            {
                Logger.Warn($"Loc: embedded resource '{resourceName}' not found.");
                return map;
            }

            using var reader = new StreamReader(stream);
            var doc = XDocument.Load(reader);
            if (doc.Root == null) return map;

            XNamespace xNs = "http://schemas.microsoft.com/winfx/2006/xaml";
            foreach (var elem in doc.Root.Elements())
            {
                var key = elem.Attribute(xNs + "Key")?.Value ?? elem.Attribute("Key")?.Value;
                if (string.IsNullOrWhiteSpace(key)) continue;
                map[key] = elem.Value;
            }
        }
        catch (Exception ex)
        {
            Logger.Warn($"Loc: failed to parse '{resourceName}'.", ex);
        }

        return map;
    }
}
