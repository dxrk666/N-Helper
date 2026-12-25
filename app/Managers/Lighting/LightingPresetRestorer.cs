using System;
using System.Collections.Generic;
using System.Linq;
using NHelper.Diagnostics;
using NHelper.Engine;
using NHelper.Managers;

namespace NHelper.Managers.Lighting;

internal readonly record struct SavedRgbPreset(
    KeyboardEffect Effect,
    KeyboardColor Color,
    int Brightness,
    int Speed,
    int LidStep,
    bool IsLegacyArea,
    bool IsPerZone = false,
    KeyboardColor[]? ZoneColors = null);

/// <summary>
/// Reads the active keyboard lighting preset parameters and restores the saved lighting state
/// when software lighting sync stops or re-applies the preset.
/// </summary>
internal static class LightingPresetRestorer
{
    private const int ZoneCount = AcerKeyboard.DefaultZoneCount;

    /// <summary>
    /// Resolves the saved RGB preset in priority order: primary <c>KeyboardRgb*</c>, legacy Area,
    /// then legacy Global. Returns <c>null</c> when no RGB preset has ever been persisted so
    /// unconfigured keyboards remain untouched.
    /// </summary>
    internal static SavedRgbPreset? TryResolveSavedPreset(
        Func<string[]>? getValueNames = null,
        Func<string, string, string>? getString = null,
        Func<string, int, int>? getInt = null)
    {
        var enumerate = getValueNames ?? SettingsManager.GetValueNames;
        var readStr = getString ?? SettingsManager.Get;
        var readInt = getInt ?? SettingsManager.Get;
        var keys = new HashSet<string>(enumerate(), StringComparer.OrdinalIgnoreCase);

        var hasPrimaryZoneKey = false;
        for (var z = 1; z <= ZoneCount; z++)
        {
            if (keys.Contains(NHelperEngine.RgbZoneKey(z)))
            {
                hasPrimaryZoneKey = true;
                break;
            }
        }

        if (keys.Contains(NHelperEngine.RgbEffectKey) ||
            keys.Contains(NHelperEngine.RgbColorKey) ||
            keys.Contains(NHelperEngine.RgbBrightnessKey) ||
            keys.Contains(NHelperEngine.RgbPerZoneKey) ||
            hasPrimaryZoneKey)
        {
            var effect = AcerKeyboard.ParseEffect(readStr(NHelperEngine.RgbEffectKey, "Static"));
            var baseColor = KeyboardColor.FromHex(readStr(NHelperEngine.RgbColorKey, "#FF6B00"));
            var brightness = Math.Clamp(readInt(NHelperEngine.RgbBrightnessKey, 100), 0, 100);
            var perZone = readInt(NHelperEngine.RgbPerZoneKey, 0) == 1;
            KeyboardColor[]? zoneColors = null;
            if (perZone)
            {
                var fallbackHex = baseColor.ToHex();
                zoneColors = new KeyboardColor[ZoneCount];
                for (var i = 0; i < ZoneCount; i++)
                {
                    var raw = readStr(NHelperEngine.RgbZoneKey(i + 1), fallbackHex);
                    zoneColors[i] = string.IsNullOrWhiteSpace(raw)
                        ? baseColor
                        : KeyboardColor.FromHex(raw);
                }
            }

            return new SavedRgbPreset(
                effect,
                baseColor,
                brightness,
                5,
                3,
                IsLegacyArea: false,
                IsPerZone: perZone,
                ZoneColors: zoneColors);
        }

        if (keys.Contains("KbLightingSource") &&
            string.Equals(readStr("KbLightingSource", "Global"), "Area", StringComparison.OrdinalIgnoreCase) &&
            (keys.Contains("KbStyle") || keys.Contains("KbBrightness") || keys.Contains("KbEffect") ||
             keys.Contains("KbSpeed") || keys.Contains("KbZone1") || keys.Contains("KbZone2") ||
             keys.Contains("KbZone3") || keys.Contains("KbZone4")))
        {
            var style = readStr("KbStyle", "Static");
            var isDynamic = string.Equals(style, "Dynamic", StringComparison.OrdinalIgnoreCase);
            var effect = isDynamic
                ? AcerKeyboard.ParseEffect(readStr("KbEffect", "Breathing"))
                : KeyboardEffect.Static;
            var color = isDynamic
                ? KeyboardColor.FromHex(readStr("KbZone1", readStr("KbGlobal_Color", "#B388FF")))
                : KeyboardColor.FromHex(readStr("KbZone1", "#B388FF"));
            var brightness = Math.Clamp(readInt("KbBrightness", 100), 0, 100);
            var speed = Math.Clamp(readInt("KbSpeed", 4), AcerKeyboard.MinSpeed, AcerKeyboard.MaxSpeed);
            var lidStep = Math.Clamp(readInt("KbLogo_Speed", 3), 1, 5);
            return new SavedRgbPreset(effect, color, brightness, speed, lidStep, IsLegacyArea: true);
        }

        if (keys.Contains("KbGlobal_Effect") ||
            keys.Contains("KbGlobal_Color") ||
            keys.Contains("KbGlobal_Brightness") ||
            keys.Contains("KbGlobal_Speed"))
        {
            var effect = AcerKeyboard.ParseEffect(readStr("KbGlobal_Effect", "Static"));
            var color = KeyboardColor.FromHex(readStr("KbGlobal_Color", "#B388FF"));
            var brightness = Math.Clamp(readInt("KbGlobal_Brightness", 100), 0, 100);
            var step = Math.Clamp(readInt("KbGlobal_Speed", 3), 1, 5);
            var speed = AcerKeyboard.MinSpeed + (step - 1) * 2;
            return new SavedRgbPreset(effect, color, brightness, speed, step, IsLegacyArea: false);
        }

        return null;
    }

    /// <summary>
    /// The static colours of the preset in use. Reads primary 4-zone keys when
    /// <c>KeyboardRgbPerZone</c> is enabled, then primary <c>KeyboardRgbColor</c>, falling back to
    /// legacy Area Static zones or <c>KbGlobal_Color</c> when unset.
    /// </summary>
    internal static KeyboardColor[] BaseColors() =>
        ResolveBaseColors(SettingsManager.Get, SettingsManager.Get);

    internal static KeyboardColor[] ResolveBaseColors(
        Func<string, string, string> getString,
        Func<string, int, int> getInt)
    {
        var colors = new KeyboardColor[ZoneCount];
        if (getInt(NHelperEngine.RgbPerZoneKey, 0) == 1)
        {
            var fallbackRaw = getString(NHelperEngine.RgbColorKey, string.Empty);
            var fallback = string.IsNullOrWhiteSpace(fallbackRaw)
                ? KeyboardColor.FromHex("#FF6B00")
                : KeyboardColor.FromHex(fallbackRaw);
            var fallbackHex = fallback.ToHex();
            for (var i = 0; i < ZoneCount; i++)
            {
                var raw = getString(NHelperEngine.RgbZoneKey(i + 1), fallbackHex);
                colors[i] = string.IsNullOrWhiteSpace(raw) ? fallback : KeyboardColor.FromHex(raw);
            }
            return colors;
        }

        var primaryColor = getString(NHelperEngine.RgbColorKey, string.Empty);
        if (!string.IsNullOrWhiteSpace(primaryColor))
        {
            var parsed = KeyboardColor.FromHex(primaryColor);
            for (var i = 0; i < ZoneCount; i++) colors[i] = parsed;
            return colors;
        }

        var area = string.Equals(getString("KbLightingSource", "Global"), "Area",
                       StringComparison.OrdinalIgnoreCase)
                   && string.Equals(getString("KbStyle", "Static"), "Static",
                       StringComparison.OrdinalIgnoreCase);

        if (area)
        {
            for (var i = 0; i < ZoneCount; i++)
                colors[i] = KeyboardColor.FromHex(getString($"KbZone{i + 1}", "#B388FF"));
            return colors;
        }

        var color = KeyboardColor.FromHex(getString("KbGlobal_Color", "#B388FF"));
        for (var i = 0; i < ZoneCount; i++) colors[i] = color;
        return colors;
    }

    internal static KeyboardColor AverageColor(IReadOnlyList<KeyboardColor> colors)
    {
        if (colors.Count == 0) return KeyboardColor.White;

        long red = 0, green = 0, blue = 0;
        foreach (var color in colors)
        {
            red += color.R;
            green += color.G;
            blue += color.B;
        }

        return new KeyboardColor(
            (byte)(red / colors.Count), (byte)(green / colors.Count), (byte)(blue / colors.Count));
    }

    /// <summary>The brightness cap of the preset in use: primary <c>KeyboardRgbBrightness</c> or legacy slider.</summary>
    internal static int BaseBrightness()
    {
        var primary = SettingsManager.Get(NHelperEngine.RgbBrightnessKey, -1);
        if (primary >= 0)
            return Math.Clamp(primary, 0, 100);

        var area = string.Equals(SettingsManager.Get("KbLightingSource", "Global"), "Area",
            StringComparison.OrdinalIgnoreCase);
        return Math.Clamp(
            SettingsManager.Get(area ? "KbBrightness" : "KbGlobal_Brightness", 100), 0, 100);
    }

    internal static bool AreaDynamic() =>
        string.Equals(SettingsManager.Get("KbLightingSource", "Global"), "Area",
            StringComparison.OrdinalIgnoreCase) &&
        string.Equals(SettingsManager.Get("KbStyle", "Static"), "Dynamic",
            StringComparison.OrdinalIgnoreCase);

    /// <summary>The effect sound sync should run: primary <c>KeyboardRgbEffect</c>, or legacy Global / Area Dynamic.</summary>
    internal static KeyboardEffect BaseEffect()
    {
        var primaryEffect = SettingsManager.Get(NHelperEngine.RgbEffectKey, string.Empty);
        if (!string.IsNullOrWhiteSpace(primaryEffect))
            return AcerKeyboard.ParseEffect(primaryEffect);

        if (AreaDynamic())
            return AcerKeyboard.ParseEffect(SettingsManager.Get("KbEffect", "Breathing"));

        var area = string.Equals(SettingsManager.Get("KbLightingSource", "Global"), "Area",
            StringComparison.OrdinalIgnoreCase);
        return area
            ? KeyboardEffect.Static
            : AcerKeyboard.ParseEffect(SettingsManager.Get("KbGlobal_Effect", "Static"));
    }

    /// <summary>The effect's speed byte; primary uses 5, legacy Global uses five steps, Area uses 1-9.</summary>
    internal static int BaseSpeed()
    {
        if (!string.IsNullOrWhiteSpace(SettingsManager.Get(NHelperEngine.RgbEffectKey, string.Empty)) ||
            !string.IsNullOrWhiteSpace(SettingsManager.Get(NHelperEngine.RgbColorKey, string.Empty)) ||
            SettingsManager.Get(NHelperEngine.RgbBrightnessKey, -1) >= 0 ||
            SettingsManager.Get(NHelperEngine.RgbPerZoneKey, 0) == 1)
        {
            return 5;
        }

        if (AreaDynamic())
            return Math.Clamp(SettingsManager.Get("KbSpeed", 4),
                AcerKeyboard.MinSpeed, AcerKeyboard.MaxSpeed);

        var step = Math.Clamp(SettingsManager.Get("KbGlobal_Speed", 3), 1, 5);
        return AcerKeyboard.MinSpeed + (step - 1) * 2;
    }

    internal static int ResolveSavedBrightnessLevel(int primaryPct, int legacyLevel) =>
        primaryPct >= 0 ? Math.Clamp(primaryPct, 0, 100) : Math.Clamp(legacyLevel, 0, 100);

    internal static int? TryResolveSavedBrightnessLevel(int primaryPct, int legacyLevel) =>
        primaryPct >= 0
            ? Math.Clamp(primaryPct, 0, 100)
            : legacyLevel >= 0
                ? Math.Clamp(legacyLevel, 0, 100)
                : null;

    internal static (bool UsedPerZone, KeyboardColor[]? ZoneColors, KeyboardEffect Effect, int Brightness) ResolveRestorePayload(
        SavedRgbPreset preset,
        bool effectsWritable)
    {
        var brightness = Math.Clamp(preset.Brightness, 0, 100);
        if (preset.Effect == KeyboardEffect.Static || !effectsWritable)
        {
            if (preset.IsPerZone && preset.ZoneColors is { Length: > 0 })
            {
                var zones = new KeyboardColor[ZoneCount];
                for (var i = 0; i < ZoneCount; i++)
                    zones[i] = i < preset.ZoneColors.Length ? preset.ZoneColors[i] : preset.Color;
                return (UsedPerZone: true, ZoneColors: zones, Effect: KeyboardEffect.Static, Brightness: brightness);
            }

            return (
                UsedPerZone: false,
                ZoneColors: Enumerable.Repeat(preset.Color, ZoneCount).ToArray(),
                Effect: KeyboardEffect.Static,
                Brightness: brightness);
        }

        return (UsedPerZone: false, ZoneColors: null, Effect: preset.Effect, Brightness: brightness);
    }

    /// <summary>Puts the keyboard back on the preset that was in use before sync started.</summary>
    internal static bool RestoreSavedPreset(bool forceNudge = false, bool respectDynamicLighting = false)
    {
        try
        {
            if (!KeyboardLighting.IsAvailable())
            {
                // A five-step backlight has no controller to restore: the EC level is the lighting.
                // This runs without the sync worker (a mode change or startup), so the worker's own
                // _brightnessOnly flag is not set yet and cannot be used as the gate here.
                return RestoreBrightness(forceNudge);
            }

            if (respectDynamicLighting && WindowsDynamicLighting.IsEnabled())
            {
                Logger.Info("Lighting sync: Windows 11 Dynamic Lighting is active; skipping automatic RGB restore.");
                return false;
            }

            var preset = TryResolveSavedPreset();
            if (preset is null)
            {
                Logger.Info("Lighting sync: no saved RGB preset configured; skipping restore.");
                return false;
            }

            int appliedBrightness;
            if (preset.Value.IsLegacyArea)
            {
                appliedBrightness = RestoreArea(force: forceNudge);
            }
            else
            {
                var p = preset.Value;
                var payload = ResolveRestorePayload(p, KeyboardLighting.EffectsWritable);
                appliedBrightness = payload.Brightness;
                if (payload.ZoneColors is { Length: > 0 })
                    KeyboardLighting.SetZoneColors(payload.ZoneColors, payload.Brightness, force: forceNudge);
                else
                    KeyboardLighting.SetEffect(payload.Effect, payload.Brightness, p.Speed, leftwards: false, p.Color, force: forceNudge);

                if (KeyboardLighting.HasLidDevice &&
                    p.Effect is KeyboardEffect.Static or KeyboardEffect.Breathing or KeyboardEffect.Neon)
                {
                    var lidColor = payload.UsedPerZone && payload.ZoneColors is { Length: > 0 }
                        ? AverageColor(payload.ZoneColors)
                        : p.Color;
                    AcerKeyboard.SetEffect(p.Effect, payload.Brightness, p.LidStep, leftwards: false, lidColor, AcerKeyboard.LidDevice);
                }
            }

            // On LightingHID (0xFF5A) + EC HID >= 0.6, resync the EC HID 30s backlight counter
            // with active brightness and current EC timeout (Section 2.2).
            if (AcerKeyboard.IsAvailable())
                AcerWmiManager.ResyncEcHidBacklightTimer(appliedBrightness);

            return true;
        }
        catch (Exception ex)
        {
            Logger.Warn("Lighting sync: could not restore the saved lighting.", ex);
            return false;
        }
    }

    internal static bool RestoreBrightness(
        bool forceNudge = false,
        Func<string, int, int>? getInt = null,
        Func<int, bool, bool>? setBrightness = null)
    {
        var readInt = getInt ?? SettingsManager.Get;
        var level = TryResolveSavedBrightnessLevel(
            readInt(NHelperEngine.KeyboardBrightnessKey, -1),
            readInt("KbBrightLevel", -1));

        if (level is not { } savedLevel)
        {
            Logger.Info("Lighting sync: no saved backlight brightness key; leaving firmware/Fn brightness untouched.");
            return false;
        }

        var write = setBrightness ?? ((lvl, nudge) => AcerWmiManager.SetKeyboardBrightness(lvl, forceNudge: nudge));
        if (write(savedLevel, forceNudge))
        {
            Logger.Info($"Lighting sync: restored the backlight to {savedLevel}%.");
            return true;
        }

        Logger.Warn("Lighting sync: could not restore the backlight level.");
        return false;
    }

    internal static int RestoreArea(bool force = false)
    {
        var style = SettingsManager.Get("KbStyle", "Static");
        var brightness = Math.Clamp(SettingsManager.Get("KbBrightness", 100), 0, 100);

        if (string.Equals(style, "Dynamic", StringComparison.OrdinalIgnoreCase))
        {
            var effect = AcerKeyboard.ParseEffect(SettingsManager.Get("KbEffect", "Breathing"));
            var speed = Math.Clamp(SettingsManager.Get("KbSpeed", 4), AcerKeyboard.MinSpeed, AcerKeyboard.MaxSpeed);
            var color = KeyboardColor.FromHex(
                SettingsManager.Get("KbZone1", SettingsManager.Get("KbGlobal_Color", "#B388FF")));
            KeyboardLighting.SetEffect(effect, brightness, speed, leftwards: false, color, force: force);
        }
        else
        {
            var colors = Enumerable.Range(1, ZoneCount)
                .Select(i => KeyboardColor.FromHex(SettingsManager.Get($"KbZone{i}", "#B388FF")))
                .ToArray();
            KeyboardLighting.SetZoneColors(colors, brightness, force: force);
        }

        var logoEffect = AcerKeyboard.ParseEffect(SettingsManager.Get("KbLogo_Effect", "Static"));
        if (KeyboardLighting.HasLidDevice &&
            logoEffect is KeyboardEffect.Static or KeyboardEffect.Breathing or KeyboardEffect.Neon)
        {
            AcerKeyboard.SetEffect(
                logoEffect,
                Math.Clamp(SettingsManager.Get("KbLogo_Brightness", 100), 0, 100),
                Math.Clamp(SettingsManager.Get("KbLogo_Speed", 3), 1, 5),
                leftwards: false,
                KeyboardColor.FromHex(SettingsManager.Get("KbLogo_Color", "#B388FF")),
                AcerKeyboard.LidDevice);
        }

        return brightness;
    }
}
