using System;
using System.Collections.Generic;
using System.Linq;
using NHelper.Diagnostics;
using NHelper.Engine;
using NHelper.Managers;

namespace NHelper.Managers.Lighting;

/// <summary>
/// Reads the active keyboard lighting preset parameters and restores the saved lighting state
/// when software lighting sync stops or re-applies the preset.
/// </summary>
internal static class LightingPresetRestorer
{
    private const int ZoneCount = AcerKeyboard.ZoneCount;

    /// <summary>
    /// The static colours of the preset in use. Area Static gives each zone its own colour; Global,
    /// an Area animation or anything else gives one colour for all four. Read live so a colour edit
    /// while sync is on takes effect without stopping it.
    /// </summary>
    internal static KeyboardColor[] BaseColors()
    {
        var colors = new KeyboardColor[ZoneCount];
        var area = string.Equals(SettingsManager.Get("KbLightingSource", "Global"), "Area",
                       StringComparison.OrdinalIgnoreCase)
                   && string.Equals(SettingsManager.Get("KbStyle", "Static"), "Static",
                       StringComparison.OrdinalIgnoreCase);

        if (area)
        {
            for (var i = 0; i < ZoneCount; i++)
                colors[i] = KeyboardColor.FromHex(SettingsManager.Get($"KbZone{i + 1}", "#B388FF"));
            return colors;
        }

        var color = KeyboardColor.FromHex(SettingsManager.Get("KbGlobal_Color", "#B388FF"));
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

    /// <summary>The brightness cap of the preset in use: Area's slider or Global's.</summary>
    internal static int BaseBrightness()
    {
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

    /// <summary>The effect sound sync should run: Global's effect, or Area Dynamic's.</summary>
    internal static KeyboardEffect BaseEffect()
    {
        if (AreaDynamic())
            return AcerKeyboard.ParseEffect(SettingsManager.Get("KbEffect", "Breathing"));

        var area = string.Equals(SettingsManager.Get("KbLightingSource", "Global"), "Area",
            StringComparison.OrdinalIgnoreCase);
        return area
            ? KeyboardEffect.Static
            : AcerKeyboard.ParseEffect(SettingsManager.Get("KbGlobal_Effect", "Static"));
    }

    /// <summary>The effect's speed byte; Global stores five steps, Area stores 1-9.</summary>
    internal static int BaseSpeed()
    {
        if (AreaDynamic())
            return Math.Clamp(SettingsManager.Get("KbSpeed", 4),
                AcerKeyboard.MinSpeed, AcerKeyboard.MaxSpeed);

        var step = Math.Clamp(SettingsManager.Get("KbGlobal_Speed", 3), 1, 5);
        return AcerKeyboard.MinSpeed + (step - 1) * 2;
    }

    internal static int ResolveSavedBrightnessLevel(int primaryPct, int legacyLevel) =>
        primaryPct >= 0 ? Math.Clamp(primaryPct, 0, 100) : Math.Clamp(legacyLevel, 0, 100);

    /// <summary>Puts the keyboard back on the preset that was in use before sync started.</summary>
    internal static void RestoreSavedPreset(bool forceNudge = false)
    {
        try
        {
            if (!KeyboardLighting.IsAvailable())
            {
                // A five-step backlight has no controller to restore: the EC level is the lighting.
                // This runs without the sync worker (a mode change or startup), so the worker's own
                // _brightnessOnly flag is not set yet and cannot be used as the gate here.
                RestoreBrightness(forceNudge);
                return;
            }

            var source = SettingsManager.Get("KbLightingSource", "Global");
            if (string.Equals(source, "Area", StringComparison.OrdinalIgnoreCase))
                RestoreArea();
            else
                RestoreGlobal();
        }
        catch (Exception ex)
        {
            Logger.Warn("Lighting sync: could not restore the saved lighting.", ex);
        }
    }

    internal static void RestoreBrightness(bool forceNudge = false)
    {
        var level = ResolveSavedBrightnessLevel(
            SettingsManager.Get(NHelperEngine.KeyboardBrightnessKey, -1),
            SettingsManager.Get("KbBrightLevel", 100));
        if (AcerWmiManager.SetKeyboardBrightness(level, forceNudge: forceNudge))
            Logger.Info($"Lighting sync: restored the backlight to {level}%.");
        else
            Logger.Warn("Lighting sync: could not restore the backlight level.");
    }

    internal static void RestoreGlobal()
    {
        var effect = AcerKeyboard.ParseEffect(SettingsManager.Get("KbGlobal_Effect", "Static"));
        var brightness = Math.Clamp(SettingsManager.Get("KbGlobal_Brightness", 100), 0, 100);
        var color = KeyboardColor.FromHex(SettingsManager.Get("KbGlobal_Color", "#B388FF"));
        var step = Math.Clamp(SettingsManager.Get("KbGlobal_Speed", 3), 1, 5);
        var speed = AcerKeyboard.MinSpeed + (step - 1) * 2;

        if (effect == KeyboardEffect.Static)
            KeyboardLighting.SetZoneColors(Enumerable.Repeat(color, ZoneCount).ToArray(), brightness);
        else
            KeyboardLighting.SetEffect(effect, brightness, speed, leftwards: false, color);

        if (effect is KeyboardEffect.Static or KeyboardEffect.Breathing or KeyboardEffect.Neon)
            AcerKeyboard.SetEffect(effect, brightness, step, leftwards: false, color, AcerKeyboard.LidDevice);
    }

    internal static void RestoreArea()
    {
        var style = SettingsManager.Get("KbStyle", "Static");
        var brightness = Math.Clamp(SettingsManager.Get("KbBrightness", 100), 0, 100);

        if (string.Equals(style, "Dynamic", StringComparison.OrdinalIgnoreCase))
        {
            var effect = AcerKeyboard.ParseEffect(SettingsManager.Get("KbEffect", "Breathing"));
            var speed = Math.Clamp(SettingsManager.Get("KbSpeed", 4), AcerKeyboard.MinSpeed, AcerKeyboard.MaxSpeed);
            var color = KeyboardColor.FromHex(
                SettingsManager.Get("KbZone1", SettingsManager.Get("KbGlobal_Color", "#B388FF")));
            KeyboardLighting.SetEffect(effect, brightness, speed, leftwards: false, color);
        }
        else
        {
            var colors = Enumerable.Range(1, ZoneCount)
                .Select(i => KeyboardColor.FromHex(SettingsManager.Get($"KbZone{i}", "#B388FF")))
                .ToArray();
            KeyboardLighting.SetZoneColors(colors, brightness);
        }

        var logoEffect = AcerKeyboard.ParseEffect(SettingsManager.Get("KbLogo_Effect", "Static"));
        if (logoEffect is KeyboardEffect.Static or KeyboardEffect.Breathing or KeyboardEffect.Neon)
        {
            AcerKeyboard.SetEffect(
                logoEffect,
                Math.Clamp(SettingsManager.Get("KbLogo_Brightness", 100), 0, 100),
                Math.Clamp(SettingsManager.Get("KbLogo_Speed", 3), 1, 5),
                leftwards: false,
                KeyboardColor.FromHex(SettingsManager.Get("KbLogo_Color", "#B388FF")),
                AcerKeyboard.LidDevice);
        }
    }
}
