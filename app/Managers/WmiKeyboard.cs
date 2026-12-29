using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using NHelper.Diagnostics;

namespace NHelper.Managers;

/// <summary>
/// The four-zone keyboard on Nitros whose embedded controller owns the LEDs and exposes them
/// through Acer's WMI gaming class (<c>AcerGamingFunction</c>).
///
/// Static per-zone writes follow the official AcerECKeyboardController sequence:
/// <c>SetGamingLED</c> (array 8/12/16 bytes by SMBIOS version, with scalar fallback only where
/// the BIOS declares a scalar) + 30 ms -> <c>SetGamingKBBacklight</c> (16-byte record with
/// official <c>[8]=0x03, [9]=0x01</c> footer) + 30 ms -> <c>SetGamingRgbKb</c> per zone + 30 ms.
/// </summary>
internal static class WmiKeyboard
{
    internal const int DefaultSettleMs = 30;
    private const byte KeyboardLedGroup = 0x08;

    /// <summary>The effect codes this interface takes, which are not the ENEK controller's.</summary>
    private static byte EffectCode(KeyboardEffect effect) => effect switch
    {
        KeyboardEffect.Breathing => 1,
        KeyboardEffect.Neon => 2,
        KeyboardEffect.Wave => 3,
        KeyboardEffect.Shifting => 4,
        KeyboardEffect.Zoom => 5,
        KeyboardEffect.Meteor => 6,
        KeyboardEffect.Twinkling => 7,
        _ => 0 // Static
    };

    /// <summary>Neon and Wave draw their own colours, so the record carries none for them.</summary>
    private static bool TakesColor(KeyboardEffect effect) =>
        effect is not (KeyboardEffect.Static or KeyboardEffect.Neon or KeyboardEffect.Wave);

    /// <summary>Only Wave and Shifting have a direction in the NitroSense layout.</summary>
    private static bool TakesDirection(KeyboardEffect effect) =>
        effect is KeyboardEffect.Wave or KeyboardEffect.Shifting;

    private static bool? _available;
    private static bool _effectWritable;
    private static bool _unsupportedEffectLogged;
    private static bool _ledInputIsArray;
    private static int _ledArrayLength = 8;
    private static int _zones = AcerWmiProtocol.KeyboardZones;
    private static bool _isLegacyWriteOnly;
    private static bool _isLegacy31Protocol;
    private static bool _hasGetBacklightMethod;
    private static bool _backlightReadUnavailable;

    /// <summary>
    /// The record and zone mask last written, so a high-FPS sync loop that rewrites the same
    /// effect/brightness/mask avoids redundant writes while static or forced writes always go out.
    /// </summary>
    private static readonly object RecordGate = new();
    private static byte[]? _writtenRecord;
    private static byte? _writtenZoneMask;
    private static int _lastBrightness = -1;

    internal static Func<bool>? IsHardwareSupportedOverride { get; set; }
    internal static Func<string, bool>? HasGamingMethodOverride { get; set; }
    internal static Func<string, ulong, ulong?>? ReadGamingScalarOverride { get; set; }
    internal static Func<string, bool>? GamingInputIsArrayOverride { get; set; }
    internal static Func<string, byte[]?>? ReadGamingArrayOverride { get; set; }
    internal static Func<string, byte[], bool>? WriteGamingArrayOverride { get; set; }
    internal static Func<string, ulong, bool>? WriteGamingScalarOverride { get; set; }
    internal static Action<int>? SleepOverride { get; set; }

    /// <summary>
    /// Clears cached lighting write state (<c>_writtenRecord</c> and <c>_writtenZoneMask</c>).
    /// Must be called on system resume so post-sleep restores are never deduplicated away.
    /// </summary>
    public static void InvalidateCache()
    {
        lock (RecordGate)
        {
            _writtenRecord = null;
            _writtenZoneMask = null;
            _lastBrightness = -1;
        }
    }

    internal static bool HasCachedRecordForTest
    {
        get
        {
            lock (RecordGate)
                return _writtenRecord != null;
        }
    }

    internal static void ResetRecordCacheForTest() => InvalidateCache();

    internal static void ResetProbeStateForTest()
    {
        _available = null;
        _effectWritable = false;
        _unsupportedEffectLogged = false;
        _ledInputIsArray = false;
        _ledArrayLength = 8;
        _zones = AcerWmiProtocol.KeyboardZones;
        _isLegacyWriteOnly = false;
        _isLegacy31Protocol = false;
        _hasGetBacklightMethod = false;
        _backlightReadUnavailable = false;
        InvalidateCache();
    }

    internal static void ResetForSimulation() => ResetProbeStateForTest();

    internal static bool WriteRecordForTest(
        KeyboardEffect effect, int brightness, int speed, bool leftwards, KeyboardColor color, bool force = false) =>
        WriteRecord(effect, brightness, speed, leftwards, color, force);

    internal static bool WriteZonesForTest(
        IReadOnlyList<KeyboardColor> colors,
        int? zoneCountOverride = null,
        int settleMs = DefaultSettleMs) =>
        WriteZones(colors, zoneCountOverride ?? _zones, settleMs);

    /// <summary>The number of RGB zones this WMI controller exposes (typically 4).</summary>
    public static int ZoneCount => IsAvailable() ? _zones : AcerWmiProtocol.KeyboardZones;

    /// <summary>
    /// Whether this machine is a WMI zoned keyboard: SMBIOS says RGB, the keyboard type is one
    /// the zoned controls reach, and <c>GetGamingRgbKb(1)</c> answers with status byte 0.
    /// </summary>
    public static bool IsAvailable()
    {
        if (_available is { } known) return known;

        _available = Probe();
        return _available.Value;
    }

    /// <summary>False where this BIOS declares the record's input as a number, leaving only zone colours.</summary>
    public static bool EffectWritable => IsAvailable() && _effectWritable;

    /// <summary>
    /// True on legacy NitroSense 3.1 firmware where <c>GetGamingRgbKb</c> is absent or returns a
    /// non-zero status, making the 4-zone WMI RGB interface write-only.
    /// </summary>
    public static bool IsLegacyWriteOnly => IsAvailable() && _isLegacyWriteOnly;

    /// <summary>
    /// True when legacy NitroSense 3.1 <c>SetGamingKBBacklight</c> packet layout and
    /// <c>KBBacklight -> LED -> RgbKb</c> write order apply (<c>GamingVersion &lt; 2.86</c> or
    /// <c>GetGamingRgbKb</c> absent from MOF).
    /// </summary>
    internal static bool IsLegacy31Protocol => IsAvailable() && _isLegacy31Protocol;

    private static bool HasGamingMethod(AcerCapabilities caps, string methodName)
    {
        if (HasGamingMethodOverride != null)
            return HasGamingMethodOverride(methodName);

        if (caps.Wmi.GamingClassPresent)
            return caps.Wmi.GamingMethods.Contains(methodName, StringComparer.Ordinal);

        if (IsHardwareSupportedOverride != null)
            return true;

        if (AcerWmiManager.Transport.TryGetClassMethods(AcerWmiProtocol.GamingClass, out var methods) &&
            methods is { Length: > 0 })
        {
            return methods.Contains(methodName, StringComparer.Ordinal);
        }

        return false;
    }

    private static bool Probe()
    {
        try
        {
            var caps = AcerCapabilitiesProvider.Current;
            var smbios = caps.Smbios;

            // Strict single-color guard: KeyboardColor == 1 (e.g. ANV16-41) NEVER misdetects as RGB
            // even if SMBIOS Type 0xAB or SetGamingRgbKb exists.
            bool isRgbBySmbios = smbios.KeyboardColor == 2 ||
                (smbios.KeyboardColor != 1 && smbios.LegacyRgbKeyboard);
            if (!isRgbBySmbios)
                return false;

            // SMBIOS 0xAC record 0x08 == 0 explicitly identifies a per-key USB keyboard (not EC WMI zoned).
            // Legacy BIOSes missing record 0x08 report null or 5 and default to 4 zones below.
            if (smbios.KeyboardType == 0)
                return false;

            _zones = smbios.KeyboardType is 1 or 3 or 4
                ? smbios.KeyboardType.Value
                : AcerWmiProtocol.KeyboardZones;

            if (!(IsHardwareSupportedOverride ?? AcerWmiManager.IsHardwareSupported)())
                return false;

            bool hasSetRgb = HasGamingMethod(caps, AcerWmiProtocol.SetGamingRgbKb);
            bool hasSetBacklight = HasGamingMethod(caps, AcerWmiProtocol.SetGamingKBBacklight);
            if (!hasSetRgb || !hasSetBacklight)
            {
                Logger.Info(
                    $"Keyboard: WMI 4-zone RGB methods missing (SetGamingRgbKb={hasSetRgb}, " +
                    $"SetGamingKBBacklight={hasSetBacklight}).");
                return false;
            }

            bool hasGetGamingRgbKb = HasGamingMethod(caps, AcerWmiProtocol.GetGamingRgbKb);
            bool isLegacyVersion = smbios.IsLegacyGamingVersion;

            ulong? zoneAnswer = null;
            bool getRgbSucceeded = false;
            if (hasGetGamingRgbKb)
            {
                zoneAnswer = (ReadGamingScalarOverride ?? AcerWmiManager.ReadGamingScalar)(
                    AcerWmiProtocol.GetGamingRgbKb, AcerWmiProtocol.KeyboardZoneQuery(1));
                getRgbSucceeded = zoneAnswer is { } ans && (ans & AcerWmiProtocol.ByteMask) == 0;
            }

            if (!getRgbSucceeded)
            {
                if (!hasGetGamingRgbKb || isLegacyVersion)
                {
                    _isLegacyWriteOnly = true;
                }
                else
                {
                    return false;
                }
            }
            else
            {
                _isLegacyWriteOnly = false;
            }

            _isLegacy31Protocol = !hasGetGamingRgbKb || isLegacyVersion;

            var checkArray = GamingInputIsArrayOverride ?? AcerWmiManager.GamingInputIsArray;
            _effectWritable = checkArray(AcerWmiProtocol.SetGamingKBBacklight);
            if (!_effectWritable && GamingInputIsArrayOverride == null)
            {
                Logger.Info(
                    $"Keyboard: WMI SetGamingKBBacklight input is not reported as array " +
                    $"(shape={AcerWmiManager.GamingInputShape(AcerWmiProtocol.SetGamingKBBacklight)}).");
            }

            _ledArrayLength = smbios.LedArrayLength;
            _ledInputIsArray = checkArray(AcerWmiProtocol.SetGamingLED);

            string zoneSummary;
            if (getRgbSucceeded && zoneAnswer is { } validAnswer)
            {
                var (r, g, b) = AcerWmiProtocol.KeyboardZoneAnswer(validAnswer);
                zoneSummary = $"zone 1 #{r:X2}{g:X2}{b:X2}";
            }
            else
            {
                zoneSummary = "write-only legacy 3.1";
            }

            _hasGetBacklightMethod = HasGamingMethod(caps, AcerWmiProtocol.GetGamingKBBacklight);
            _backlightReadUnavailable = false;

            byte[]? record = null;
            if (!_isLegacyWriteOnly)
            {
                if (!_hasGetBacklightMethod)
                {
                    _backlightReadUnavailable = true;
                }
                else
                {
                    try
                    {
                        record = ReadRecord(quiet: true);
                    }
                    catch
                    {
                        record = null;
                    }

                    if (record is not { Length: >= 3 })
                        _backlightReadUnavailable = true;
                }
            }

            Logger.Info($"Keyboard: WMI {_zones}-zone lighting ({zoneSummary}, " +
                        $"protocol={(_isLegacy31Protocol ? "legacy-3.1" : "modern")}), " +
                        $"record {(record is null ? "unreadable" : Convert.ToHexString(record))}, " +
                        $"effect record {(_effectWritable ? "writable" : "not writable here, colours only")}, " +
                        $"zone switches {(_ledInputIsArray ? $"array ({_ledArrayLength}B)" : _ledArrayLength <= 8 ? "scalar (8B)" : $"array ({_ledArrayLength}B)")}.");
            return true;
        }
        catch (Exception ex)
        {
            Logger.Warn("Keyboard: the WMI lighting interface could not be probed.", ex);
            return false;
        }
    }

    internal static byte ComputeZoneMask(IReadOnlyList<KeyboardColor> colors, int zoneCount)
    {
        var count = Math.Clamp(zoneCount, 1, AcerWmiProtocol.KeyboardZones);
        byte mask = 0;
        for (var i = 0; i < count; i++)
        {
            var c = i < colors.Count ? colors[i] : KeyboardColor.White;
            if (c.R != 0 || c.G != 0 || c.B != 0)
                mask |= (byte)(1 << i);
        }
        return mask;
    }

    internal static byte[] BuildLedArray(int arrayLength, byte zoneMask)
    {
        var length = arrayLength switch
        {
            >= 16 => 16,
            >= 12 => 12,
            _ => 8
        };
        var buf = new byte[length];
        buf[0] = KeyboardLedGroup;
        buf[5] = zoneMask;
        return buf;
    }

    /// <summary>
    /// One colour per zone in Static mode.
    /// Modern 2.86+ sequence: <c>SetGamingLED</c> -> <c>SetGamingKBBacklight</c> -> <c>SetGamingRgbKb</c> per zone.
    /// Legacy NitroSense 3.1 sequence: <c>SetGamingKBBacklight</c> -> <c>SetGamingLED</c> -> <c>SetGamingRgbKb</c> per zone.
    /// Pass <c>settleMs: 0</c> for high-FPS lighting sync frames.
    /// </summary>
    public static bool SetZoneColors(
        IReadOnlyList<KeyboardColor> colors,
        int brightness,
        bool force = false,
        int? settleMs = null)
    {
        if (!IsAvailable()) return false;

        var pauseMs = settleMs ?? DefaultSettleMs;
        var clampedBrightness = Math.Clamp(brightness, 0, 100);
        var zoneMask = ComputeZoneMask(colors, _zones);
        var ok = true;

        bool wakingFromZero;
        bool shouldWriteLed;
        lock (RecordGate)
        {
            wakingFromZero = _lastBrightness == 0 && clampedBrightness > 0;
            shouldWriteLed = force || wakingFromZero || pauseMs > 0 || _writtenZoneMask != zoneMask;
        }

        bool forceRecord = force || wakingFromZero;

        if (_isLegacy31Protocol)
        {
            if (_effectWritable)
                ok &= WriteRecord(KeyboardEffect.Static, clampedBrightness, 0, leftwards: false, default, forceRecord);

            if (shouldWriteLed)
                ok &= WriteLedSwitches(zoneMask, pauseMs);

            ok &= WriteZones(colors, _zones, pauseMs);
        }
        else
        {
            if (shouldWriteLed)
                ok &= WriteLedSwitches(zoneMask, pauseMs);

            if (_effectWritable)
                ok &= WriteRecord(KeyboardEffect.Static, clampedBrightness, 0, leftwards: false, default, forceRecord);

            ok &= WriteZones(colors, _zones, pauseMs);
        }

        if (ok)
        {
            lock (RecordGate)
            {
                _lastBrightness = clampedBrightness;
            }
        }

        return ok;
    }

    /// <summary>
    /// Sets 4-zone RGB brightness through <c>SetGamingKBBacklight</c>. In Static mode sends
    /// <c>SetGamingKBBacklight(pct &lt;&lt; 16)</c> directly, and when waking from <c>0%</c> (or cold-start /
    /// post-resume / post-Fn+F9) to <c>&gt;0%</c> re-applies <c>SetGamingLED</c> + <c>SetGamingRgbKb</c>
    /// in protocol order with the preserved per-zone colors.
    /// In Dynamic mode re-sends the active dynamic effect packet with the new brightness.
    /// </summary>
    public static bool SetBrightness(
        int brightness,
        KeyboardEffect activeEffect,
        IReadOnlyList<KeyboardColor> zoneColors,
        KeyboardColor effectColor,
        int speed = 5,
        bool leftwards = false,
        bool previousWasZero = false)
    {
        if (!IsAvailable()) return false;

        var clamped = Math.Clamp(brightness, 0, 100);
        bool wakingFromZero;
        lock (RecordGate)
        {
            wakingFromZero = (_lastBrightness <= 0 || previousWasZero) && clamped > 0;
        }

        if (activeEffect == KeyboardEffect.Static || !_effectWritable)
        {
            if (wakingFromZero || !_effectWritable)
                return SetZoneColors(zoneColors, clamped, force: true);

            return WriteRecord(KeyboardEffect.Static, clamped, 0, leftwards: false, default, force: true);
        }

        return SetEffect(activeEffect, clamped, speed, leftwards, effectColor, force: true);
    }

    /// <summary>
    /// The same with a brightness per zone, which this interface has no byte for: the peak becomes
    /// the record's brightness and each zone's colour is scaled to its own level.
    /// </summary>
    public static bool SetZoneColors(
        IReadOnlyList<KeyboardColor> colors,
        IReadOnlyList<int> levels,
        int? settleMs = null)
    {
        if (!IsAvailable()) return false;

        var peak = levels.Count == 0 ? 100 : Math.Clamp(levels.Max(), 0, 100);
        var scaled = new KeyboardColor[colors.Count];

        for (var i = 0; i < colors.Count; i++)
        {
            var level = i < levels.Count ? Math.Clamp(levels[i], 0, 100) : peak;
            var factor = peak == 0 ? 0 : level / (double)peak;
            var color = colors[i];
            scaled[i] = new KeyboardColor(
                (byte)Math.Round(color.R * factor),
                (byte)Math.Round(color.G * factor),
                (byte)Math.Round(color.B * factor));
        }

        return SetZoneColors(scaled, peak, force: false, settleMs: settleMs);
    }

    /// <summary>
    /// The effects this WMI firmware family supports: Static plus Breathing through Zoom (0..5).
    /// </summary>
    public static bool SupportsEffect(KeyboardEffect effect) =>
        effect is KeyboardEffect.Static
            or KeyboardEffect.Breathing
            or KeyboardEffect.Neon
            or KeyboardEffect.Wave
            or KeyboardEffect.Shifting
            or KeyboardEffect.Zoom;

    /// <summary>One effect across all zones.</summary>
    public static bool SetEffect(
        KeyboardEffect effect, int brightness, int speed, bool leftwards, KeyboardColor color, bool force = false)
    {
        if (!EffectWritable) return false;

        if (!SupportsEffect(effect))
        {
            if (!_unsupportedEffectLogged)
            {
                _unsupportedEffectLogged = true;
                Logger.Info($"Keyboard: WMI 4-zone firmware does not support effect {effect}; write skipped.");
            }

            return false;
        }

        return WriteRecord(effect, brightness, speed, leftwards, color, force);
    }

    /// <summary>The current effect, speed and brightness, and the effect's colour, when the firmware answers.</summary>
    public static byte[]? ReadRecord() => ReadRecord(quiet: false);

    private static byte[]? ReadRecord(bool quiet)
    {
        if (ReadGamingArrayOverride != null)
            return ReadGamingArrayOverride(AcerWmiProtocol.GetGamingKBBacklight);

        return AcerWmiManager.ReadGamingArray(
            AcerWmiProtocol.GetGamingKBBacklight,
            logFailure: !quiet,
            invalidateOnError: !quiet);
    }

    /// <summary>
    /// Reads the live 4-zone WMI RGB brightness byte (<c>record[2]</c>, 0..100) from
    /// <c>GetGamingKBBacklight</c>. Returns <see langword="null"/> when unavailable, legacy write-only,
    /// missing from MOF, or unreadable, latching unavailability without spamming logs or invalidating WMI.
    /// </summary>
    internal static int? ReadBrightness()
    {
        if (!IsAvailable() || IsLegacyWriteOnly || _backlightReadUnavailable)
            return null;

        if (!_hasGetBacklightMethod)
        {
            _backlightReadUnavailable = true;
            return null;
        }

        byte[]? record;
        try
        {
            record = ReadRecord(quiet: true);
        }
        catch (Exception ex)
        {
            _backlightReadUnavailable = true;
            Logger.Info($"Keyboard: WMI GetGamingKBBacklight read failed ({ex.Message}); disabling brightness readback for this session.");
            return null;
        }

        if (record is not { Length: >= 3 })
        {
            _backlightReadUnavailable = true;
            Logger.Info("Keyboard: WMI GetGamingKBBacklight returned no valid brightness record; disabling brightness readback for this session.");
            return null;
        }

        int pct = Math.Clamp((int)record[2], 0, 100);
        lock (RecordGate)
        {
            _lastBrightness = pct;
        }
        return pct;
    }

    private static bool WriteLedSwitches(byte zoneMask, int settleMs)
    {
        bool ok;
        if (_ledInputIsArray || _ledArrayLength > 8)
        {
            var payload = BuildLedArray(_ledArrayLength, zoneMask);
            ok = (WriteGamingArrayOverride ?? AcerWmiManager.WriteGamingArray)(
                AcerWmiProtocol.SetGamingLED, payload);

            // Preserve scalar fallback only on < 2.86 BIOSes if the array invocation was rejected
            // because the WMI MOF parameter is scalar rather than UInt8[].
            if (!ok && _ledArrayLength <= 8 && WriteGamingArrayOverride == null)
            {
                ok = (WriteGamingScalarOverride ?? AcerWmiManager.WriteGamingScalar)(
                    AcerWmiProtocol.SetGamingLED,
                    KeyboardLedGroup | ((ulong)zoneMask << 40));
            }
        }
        else
        {
            ok = (WriteGamingScalarOverride ?? AcerWmiManager.WriteGamingScalar)(
                AcerWmiProtocol.SetGamingLED,
                KeyboardLedGroup | ((ulong)zoneMask << 40));
        }

        if (ok)
        {
            lock (RecordGate)
            {
                _writtenZoneMask = zoneMask;
            }
        }

        if (settleMs > 0)
            (SleepOverride ?? Thread.Sleep)(settleMs);

        return ok;
    }

    private static bool WriteZones(IReadOnlyList<KeyboardColor> colors, int zoneCount, int settleMs)
    {
        var count = Math.Clamp(zoneCount, 1, AcerWmiProtocol.KeyboardZones);
        var ok = true;
        for (var zone = 1; zone <= count; zone++)
        {
            var color = zone <= colors.Count ? colors[zone - 1] : KeyboardColor.White;
            ok &= (WriteGamingScalarOverride ?? AcerWmiManager.WriteGamingScalar)(
                AcerWmiProtocol.SetGamingRgbKb,
                AcerWmiProtocol.KeyboardZoneColor(zone, color.R, color.G, color.B));
            if (settleMs > 0)
                (SleepOverride ?? Thread.Sleep)(settleMs);
        }

        return ok;
    }

    /// <summary>
    /// Builds the 16-byte <c>SetGamingKBBacklight</c> record for either the modern (2.86+ with
    /// <c>GetGamingRgbKb</c>) or legacy NitroSense 3.1 protocol:
    /// <list type="bullet">
    /// <item>Modern: <c>[3]=0</c> for Wave, <c>[8]=0x03, [9]=0x01, [10..15]=0x00</c>.</item>
    /// <item>Legacy 3.1: <c>[3]=0x08</c> for Wave, <c>[8]=[0], [9]=0x01, [10..15]=[2..7]</c>.</item>
    /// </list>
    /// </summary>
    internal static byte[] BuildRecord(
        KeyboardEffect effect,
        int brightness,
        int speed,
        bool leftwards,
        KeyboardColor color,
        bool isLegacy31Protocol)
    {
        var record = new byte[16];
        record[0] = EffectCode(effect);
        record[1] = (byte)(effect == KeyboardEffect.Static
            ? 0
            : Math.Clamp(speed, AcerKeyboard.MinSpeed, AcerKeyboard.MaxSpeed));
        record[2] = (byte)Math.Clamp(brightness, 0, 100);
        record[3] = (byte)(isLegacy31Protocol && effect == KeyboardEffect.Wave ? 0x08 : 0x00);
        record[4] = (byte)(TakesDirection(effect) ? (leftwards ? 2 : 1) : 0);

        if (TakesColor(effect))
        {
            record[5] = color.R;
            record[6] = color.G;
            record[7] = color.B;
        }

        if (isLegacy31Protocol)
        {
            record[8] = record[0];
            record[9] = 0x01;
            for (var i = 0; i < 6; i++)
                record[10 + i] = record[2 + i];
        }
        else
        {
            record[8] = 0x03;
            record[9] = 0x01;
        }

        return record;
    }

    /// <summary>
    /// The 16-byte NitroSense <c>SetGamingKBBacklight</c> record using the currently probed protocol.
    /// </summary>
    internal static byte[] Record(
        KeyboardEffect effect, int brightness, int speed, bool leftwards, KeyboardColor color) =>
        BuildRecord(effect, brightness, speed, leftwards, color, _isLegacy31Protocol);

    private static bool WriteRecord(
        KeyboardEffect effect, int brightness, int speed, bool leftwards, KeyboardColor color, bool force = false)
    {
        var clampedBrightness = Math.Clamp(brightness, 0, 100);
        var record = Record(effect, clampedBrightness, speed, leftwards, color);

        // A sync frame rewrites the same record 25 times a second; only a different one (or a forced write) goes out.
        lock (RecordGate)
        {
            if (!force && _writtenRecord is { } previous && record.AsSpan().SequenceEqual(previous))
                return true;
        }

        var ok = (WriteGamingArrayOverride ?? AcerWmiManager.WriteGamingArray)(
            AcerWmiProtocol.SetGamingKBBacklight, record);
        if (!ok) return false;

        lock (RecordGate)
        {
            _writtenRecord = record;
            _lastBrightness = clampedBrightness;
        }

        // Acer's service waits 30 ms before the next lighting write on the same controller.
        (SleepOverride ?? Thread.Sleep)(DefaultSettleMs);
        return true;
    }
}
