using System.Collections.Generic;

namespace NHelper.Managers;

/// <summary>
/// The keyboard's lighting, whichever controller this model has.
///
/// Two exist and they share nothing: the LightingHID / ENEK interface (<c>0xFF5A</c>, which also
/// drives the lid logo and mode-key blink when advertised), and the Acer WMI gaming class on
/// older zoned models (<see cref="WmiKeyboard"/>). LightingHID wins where both exist.
/// </summary>
internal static class KeyboardLighting
{
    /// <summary>Whether a lighting controller N-Helper can drive is present at all.</summary>
    public static bool IsAvailable() => AcerKeyboard.IsAvailable() || WmiKeyboard.IsAvailable();

    /// <summary>The number of RGB lighting zones exposed by the active controller.</summary>
    public static int ZoneCount => AcerKeyboard.IsAvailable() ? AcerKeyboard.ZoneCount : WmiKeyboard.ZoneCount;

    /// <summary>Whether the lid logo device (<c>0x83</c>) was confirmed by LightingHID Report <c>0xA1</c>.</summary>
    public static bool HasLidDevice => AcerKeyboard.HasLidDevice;

    /// <summary>
    /// Whether effects and the brightness slider reach the LEDs. False on a WMI BIOS that declares
    /// the record's input as a number: the zone colours still work, the rest has nowhere to go.
    /// </summary>
    public static bool EffectsWritable => AcerKeyboard.IsAvailable() || WmiKeyboard.EffectWritable;

    public static bool SetZoneColors(
        IReadOnlyList<KeyboardColor> colors,
        int brightness,
        bool force = false,
        int? settleMs = null) =>
        AcerKeyboard.IsAvailable()
            ? AcerKeyboard.SetZoneColors(colors, brightness, interZoneDelayMs: settleMs)
            : WmiKeyboard.SetZoneColors(colors, brightness, force, settleMs);

    public static bool SetZoneColors(
        IReadOnlyList<KeyboardColor> colors,
        IReadOnlyList<int> brightness,
        int? settleMs = null) =>
        AcerKeyboard.IsAvailable()
            ? AcerKeyboard.SetZoneColors(colors, brightness, interZoneDelayMs: settleMs)
            : WmiKeyboard.SetZoneColors(colors, brightness, settleMs);

    /// <summary>Whether the backend present implements this effect.</summary>
    public static bool SupportsEffect(KeyboardEffect effect) =>
        AcerKeyboard.IsAvailable() || WmiKeyboard.SupportsEffect(effect);

    public static bool SetEffect(
        KeyboardEffect effect, int brightness, int speed, bool leftwards, KeyboardColor color,
        bool force = false) =>
        AcerKeyboard.IsAvailable()
            ? AcerKeyboard.SetEffect(effect, brightness, speed, leftwards, color)
            : WmiKeyboard.SetEffect(effect, brightness, speed, leftwards, color, force);
}
