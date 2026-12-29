using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using NHelper.Diagnostics;
using NHelper.Enums;
using NHelper.Simulation;

namespace NHelper.Managers.Acer;

internal enum KeyboardAutoOffWriteStatus
{
    Applied,
    FirmwareRefused,
    TransportUnavailable
}

internal sealed class AcerKeyboardBacklightService
{
    /// <summary>What the five-step backlight offers on a machine that has every step.</summary>
    public static readonly int[] DefaultKeyboardBrightnessLevels = [0, 25, 50, 75, 100];

    private const ulong KeyboardAutoOffFlags = 0x00080002;
    private const int FallbackAutoOffHotkey = 0x84;
    internal const string AcerAgentServiceRegPath = @"SOFTWARE\OEM\AcerAgentService";
    internal const string NitroSense3RegPath = @"SOFTWARE\OEM\NitroSense";
    internal const string BacklightHotkeyValueName = "BK_Hotkey_Number";

    private readonly IAcerWmiTransport _transport;
    private readonly Action<int> _sleep;
    private readonly Func<int>? _hotkeyProvider;
    private readonly Func<(int Brightness, int TimeoutSeconds)?>? _ecHidReadTimeout;
    private readonly Func<int, int, bool>? _ecHidWriteTimeout;
    private readonly Func<int?>? _smbiosHotkeyProvider;
    private readonly Func<string?>? _ecHidVersionProvider;
    private readonly Func<int?>? _registryHotkeyProvider;
    private readonly Func<int?>? _nitroSense3RegistryHotkeyProvider;
    private readonly Func<string?>? _modelProvider;
    private readonly object _flashGate = new();
    internal const int ModeFlashSyncPauseMs = 1550;

    private IReadOnlyList<int> _keyboardBrightnessLevels = DefaultKeyboardBrightnessLevels;
    private bool _keyboardBrightnessLevelsProbed;

    /// <summary>
    /// The second byte of the command. Acer keeps it in the registry and both machines tested use
    /// 132; the constant is the fallback when the key is absent.
    /// </summary>
    private int? _autoOffHotkeyCache;

    /// <summary>
    /// The timeout the firmware reports, cached for a few seconds. Every brightness write carries it,
    /// so reading it per write doubled the ACPI traffic of the sync effect; a short lifetime keeps a
    /// value changed elsewhere (the OEM tool) from being written back for long.
    /// </summary>
    private (int Seconds, DateTime ReadAt)? _backlightTimeoutCache;

    public AcerKeyboardBacklightService(
        IAcerWmiTransport transport,
        Action<int>? sleep = null,
        Func<int>? hotkeyProvider = null,
        Func<(int Brightness, int TimeoutSeconds)?>? ecHidReadTimeout = null,
        Func<int, int, bool>? ecHidWriteTimeout = null,
        Func<int?>? smbiosHotkeyProvider = null,
        Func<string?>? ecHidVersionProvider = null,
        Func<int?>? registryHotkeyProvider = null,
        Func<string?>? modelProvider = null,
        Func<int?>? nitroSense3RegistryHotkeyProvider = null)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _sleep = sleep ?? (static ms => { if (!SimulationRuntime.IsActive) Thread.Sleep(ms); });
        _hotkeyProvider = hotkeyProvider;
        _ecHidReadTimeout = ecHidReadTimeout;
        _ecHidWriteTimeout = ecHidWriteTimeout;
        _smbiosHotkeyProvider = smbiosHotkeyProvider;
        _ecHidVersionProvider = ecHidVersionProvider;
        _registryHotkeyProvider = registryHotkeyProvider;
        _nitroSense3RegistryHotkeyProvider = nitroSense3RegistryHotkeyProvider;
        _modelProvider = modelProvider;
    }

    internal void ResetCacheForSimulation()
    {
        _keyboardBrightnessLevels = DefaultKeyboardBrightnessLevels;
        _keyboardBrightnessLevelsProbed = false;
        BacklightLevelsUnverified = false;
        BacklightLevelReadbackBlind = false;
        _autoOffHotkeyCache = null;
        _backlightTimeoutCache = null;
    }

    /// <summary>
    /// The steps this keyboard actually keeps. Not every five-step model has five: henry's ANV15-41
    /// takes off, 50 and 100 and refuses 25 and 75, which made the box offer values that silently
    /// did nothing and made sound sync write levels the firmware rejected.
    /// </summary>
    public IReadOnlyList<int> KeyboardBrightnessLevels => _keyboardBrightnessLevels;

    /// <summary>
    /// True when this keyboard keeps fewer than five steps; the Fn key already covers that reduced
    /// set, so N-Helper offers no brightness control there.
    /// </summary>
    public bool KeyboardBrightnessStepsReduced =>
        _keyboardBrightnessLevels.Count < DefaultKeyboardBrightnessLevels.Length;

    /// <summary>
    /// Whether the last probe found no level the firmware reports back. A write is still accepted, so
    /// this is the only signal that the control may do nothing on this model.
    /// </summary>
    public bool BacklightLevelsUnverified { get; private set; }

    /// <summary>
    /// Whether the firmware answers the same level whatever is written (gaurav's ANV15-41 answers
    /// 0), so its read-back cannot be trusted as the current level. Set by the step sweep.
    /// </summary>
    public bool BacklightLevelReadbackBlind { get; private set; }

    /// <summary>The nearest level the firmware keeps; anything else is discarded or coerced.</summary>
    public int NearestKeyboardBrightness(int percent) =>
        KeyboardBrightnessLevels.MinBy(level => Math.Abs(level - percent));

    /// <summary>
    /// Selects an adjacent valid brightness step to write before the target level when nudging a
    /// firmware whose cached WMI level drifted out of sync with the EC. Prefers stepping down to
    /// avoid an upward flash; falls back to the closest distinct step (preferring lower on ties).
    /// </summary>
    internal static int? PickNudgeBrightnessLevel(int targetLevel, IReadOnlyList<int> levels)
    {
        if (levels is null || levels.Count < 2) return null;

        var index = -1;
        for (var i = 0; i < levels.Count; i++)
        {
            if (levels[i] == targetLevel)
            {
                index = i;
                break;
            }
        }

        if (index > 0 && levels[index - 1] != targetLevel)
            return levels[index - 1];

        int? closest = null;
        var bestDistance = long.MaxValue;
        for (var i = 0; i < levels.Count; i++)
        {
            var candidate = levels[i];
            if (candidate == targetLevel) continue;

            var distance = Math.Abs((long)candidate - targetLevel);
            if (distance < bestDistance || (distance == bestDistance && candidate < closest!.Value))
            {
                closest = candidate;
                bestDistance = distance;
            }
        }

        return closest;
    }

    /// <summary>
    /// The values the OEM software sends for each mode's flash.
    ///
    /// They are not displayed literally: the controller looks them up in a fixed palette. Verified
    /// on hardware — FF FF FF flashes white, 00 AE C7 orange, 2E 09 C7 red, C7 00 FF violet and
    /// 10 DC 00 green, while a colour that is not an entry (pure red, pure blue, pure green) falls
    /// back to orange. Sending our own colour therefore cannot work; these five can.
    /// </summary>
    internal static KeyboardColor ModeColor(PowerProfile profile) => profile switch
    {
        // Eco's palette selector, read from NitroSense's OPMODE profile after switching to Eco on
        // battery: LightingProfile.ini color=0x00DC10 (COLORREF) -> wire RGB 10 DC 00, green.
        PowerProfile.Eco => new KeyboardColor(0x10, 0xDC, 0x00),
        PowerProfile.Quiet => new KeyboardColor(0xFF, 0xFF, 0xFF),
        PowerProfile.Balanced => new KeyboardColor(0x00, 0xAE, 0xC7),
        PowerProfile.Performance => new KeyboardColor(0x2E, 0x09, 0xC7),
        PowerProfile.Turbo => new KeyboardColor(0xC7, 0x00, 0xFF),
        _ => new KeyboardColor(0xFF, 0xFF, 0xFF)
    };

    /// <summary>
    /// Reads the levels learned on a previous run. Cheap and write-free, so the tray can call it
    /// before starting the beat effect without touching the backlight.
    /// </summary>
    public IReadOnlyList<int> LoadKeyboardBrightnessLevels()
    {
        if (_keyboardBrightnessLevelsProbed) return _keyboardBrightnessLevels;

        // The dashboard runs the sweep and saves the result; the tray only reads it. Carry the
        // "the firmware does not report the level" verdict across processes too, or the tray keeps
        // treating a blind read-back as a refusal.
        BacklightLevelReadbackBlind = SettingsManager.Get("KbBrightnessReadBlind", 0) == 1;

        var saved = SettingsManager.Get("KbBrightnessLevels", "");
        var parsed = saved.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(part => int.TryParse(part, out var value) ? value : -1)
            .Where(value => value is >= 0 and <= 100)
            .Distinct()
            .OrderBy(value => value)
            .ToArray();

        if (parsed.Length >= 2)
        {
            _keyboardBrightnessLevels = parsed;
            _keyboardBrightnessLevelsProbed = true;
            return _keyboardBrightnessLevels;
        }

        try
        {
            var model = _modelProvider != null ? _modelProvider() : SystemInfoManager.GetSystemModel();
            var known = AcerModelProfile.For(model).KeyboardBrightnessLevels;
            if (known is { Length: >= 2 })
            {
                _keyboardBrightnessLevels = known
                    .Where(value => value is >= 0 and <= 100)
                    .Distinct()
                    .OrderBy(value => value)
                    .ToArray();
                if (_keyboardBrightnessLevels.Count >= 2)
                {
                    _keyboardBrightnessLevelsProbed = true;
                    return _keyboardBrightnessLevels;
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Warn("Keyboard: could not resolve model brightness levels profile.", ex);
        }

        _keyboardBrightnessLevels = DefaultKeyboardBrightnessLevels;
        return _keyboardBrightnessLevels;
    }

    /// <summary>
    /// Writes each candidate step once and keeps the ones the firmware reads back, then restores the
    /// level it started on. One-time sweep: the result is saved, so the backlight only cycles on the
    /// first run after an update. Returns the levels in use; the default list when nothing answers,
    /// so a model where writes are refused keeps offering the full range instead of nothing.
    /// </summary>
    public IReadOnlyList<int> ProbeKeyboardBrightnessLevels()
    {
        LoadKeyboardBrightnessLevels();
        if (_keyboardBrightnessLevelsProbed)
            return _keyboardBrightnessLevels;

        var original = GetWmiKeyboardBacklight()?.Brightness;
        var accepted = new List<int>();
        var reported = new List<int>();
        var written = new List<int>();
        var raw = new List<string>();
        var writes = 0;
        var resolvedHotkey = ResolveKeyboardAutoOffHotkey(out _);
        if (resolvedHotkey is not { } hotkey)
        {
            _keyboardBrightnessLevelsProbed = true;
            return _keyboardBrightnessLevels;
        }
        var readInput = (uint)((hotkey << 8) | 0x80001);

        foreach (var candidate in DefaultKeyboardBrightnessLevels)
        {
            var level = NearestKeyboardBrightness(candidate);
            written.Add(level);

            if (!SetWmiKeyboardBrightness(level, verify: false))
            {
                reported.Add(-1);
                continue;
            }

            writes++;
            if (!_transport.TryReadActionFunction(readInput, out var answer) ||
                (answer & AcerWmiProtocol.ByteMask) != 0)
            {
                reported.Add(-1);
                raw.Add("none");
                continue;
            }

            var seen = (int)((answer >> 32) & 0xFF);
            reported.Add(seen);
            raw.Add($"0x{answer:X16}");
            if (seen == level) accepted.Add(level);
        }

        // A firmware that answers the same level for every write cannot confirm a step: the
        // read-back is blind rather than the steps being refused (gaurav's ANV15-41 answers 0
        // whatever is written). Fall back to the steps the model was measured to keep.
        var tracked = reported.Where(value => value >= 0).Distinct().Count() > 1;
        var blind = writes > 0 && !tracked && accepted.Count < 2;
        BacklightLevelReadbackBlind = blind;
        SettingsManager.Save("KbBrightnessReadBlind", blind ? 1 : 0);

        // A blind read-back is the one case where a working write cannot be confirmed, so record
        // what the firmware actually answered and what was sent. One line per sweep.
        Logger.Info($"Keyboard: brightness sweep wrote [{string.Join(", ", written)}], " +
                    $"read back [{string.Join(", ", reported.Select(value => value < 0 ? "none" : value + "%"))}], " +
                    $"raw [{string.Join(", ", raw)}], hotkey 0x{hotkey:X2}, " +
                    $"timeout {CachedBacklightTimeout()} s, {writes}/{written.Count} writes answered.");

        var levels = accepted;
        if (accepted.Count < 2)
        {
            var known = AcerModelProfile.For(SystemInfoManager.GetSystemModel()).KeyboardBrightnessLevels;
            if (blind && known is { Length: >= 2 })
                levels = [.. known];
            else
                BacklightLevelsUnverified = true;
        }

        // With a blind read-back the original level is unknown, and restoring "0" leaves a lit
        // keyboard dark after a sweep that was only meant to learn its steps.
        if (original is { } restore)
            SetWmiKeyboardBrightness(tracked ? restore : DefaultKeyboardBrightnessLevels[^1], verify: false);

        // One sweep per process even when it finds nothing, so a refused model is not swept again
        // every time the dashboard opens.
        _keyboardBrightnessLevelsProbed = true;

        if (levels.Count >= 2)
        {
            _keyboardBrightnessLevels = levels;
            SettingsManager.Save("KbBrightnessLevels", string.Join(",", levels));
            Logger.Info($"Keyboard: brightness steps are [{string.Join(", ", levels)}]" +
                        (tracked ? "." : " (from the model; the firmware does not report the level)."));
        }

        return _keyboardBrightnessLevels;
    }

    /// <summary>The first path that answers, in the order N-Helper prefers.</summary>
    public AcerWmiManager.KeyboardBacklightPath GetKeyboardBacklightPath() =>
        ReadEcHidTimeout() is not null ? AcerWmiManager.KeyboardBacklightPath.EcHid
        : GetWmiKeyboardBacklight() is not null ? AcerWmiManager.KeyboardBacklightPath.Wmi
        : AcerWmiManager.KeyboardBacklightPath.None;

    /// <summary>
    /// The keyboard backlight's brightness and auto-off (seconds, 0 = never), or null when this
    /// model has no EC HID interface or its EC HID version is below 0.6.
    /// </summary>
    public (int Brightness, int TimeoutSeconds)? GetKeyboardBacklightTimeout()
    {
        if (_ecHidVersionProvider != null && !AcerEcHid.SupportsBacklightControl(_ecHidVersionProvider()))
            return null;

        try
        {
            using var hid = AcerEcHid.Open();
            if (hid == null || !hid.SupportsBacklight)
                return null;
            return hid.ReadBacklightTimeout();
        }
        catch (Exception ex)
        {
            Logger.Warn("EC HID: could not read the keyboard backlight timeout.", ex);
            return null;
        }
    }

    /// <summary>
    /// Sets the keyboard backlight auto-off, in seconds (0 = never). The write carries brightness
    /// too, so the controller's current level is read and preserved unless the caller supplies one.
    /// Requires EC HID version &gt;= 0.6.
    /// </summary>
    public bool SetKeyboardBacklightTimeout(int timeoutSeconds, int? brightness = null)
    {
        if (_ecHidVersionProvider != null && !AcerEcHid.SupportsBacklightControl(_ecHidVersionProvider()))
            return false;

        try
        {
            using var hid = AcerEcHid.Open();
            if (hid == null || !hid.SupportsBacklight) return false;

            return brightness is { } level
                ? hid.WriteBacklightTimeout(level, timeoutSeconds)
                : hid.SetBacklightTimeout(timeoutSeconds);
        }
        catch (Exception ex)
        {
            Logger.Warn("EC HID: could not set the keyboard backlight timeout.", ex);
            AcerCapabilitiesProvider.Invalidate();
            return false;
        }
    }

    /// <summary>
    /// The keyboard backlight auto-off as the firmware holds it: true when it turns the backlight off
    /// after inactivity (30 seconds), false when it never does, null when this model does not answer.
    ///
    /// Prefers EC HID (version &gt;= 0.6 on 2024+ models), then falls back to
    /// <c>APGeAction.GetFunction((hotkey &lt;&lt; 8) | 0x80001)</c> where byte 0 is the status (must be 0)
    /// and byte 5 is the timeout in seconds (0x1E = 30 s, 0 = off).
    /// </summary>
    public bool? GetKeyboardAutoOff()
    {
        if (ReadEcHidTimeout() is { } hidReport)
            return hidReport.TimeoutSeconds > 0;

        return GetWmiKeyboardBacklight() is { } wmiReport
            ? wmiReport.TimeoutSeconds > 0
            : null;
    }

    /// <summary>
    /// Enables or disables the 30-second keyboard backlight auto-off over EC HID (version &gt;= 0.6)
    /// or <c>APGeAction</c>, distinguishing explicit firmware refusal from an absent or unreadable
    /// transport so callers only latch <c>KbTimeoutRefused</c> on real firmware refusal.
    /// </summary>
    public KeyboardAutoOffWriteStatus SetKeyboardAutoOffDetailed(bool enabled, int? brightness = null) =>
        SetKeyboardAutoOffDetailed(enabled, brightness, out _);

    public KeyboardAutoOffWriteStatus SetKeyboardAutoOffDetailed(
        bool enabled,
        int? brightness,
        out int? observedBrightness)
    {
        observedBrightness = null;

        // Path 1: EC HID (2024+ models with EC_HID_Version >= 0.6)
        if (ReadEcHidTimeout() is { } before)
        {
            var level = brightness is { } requested
                ? NearestKeyboardBrightness(requested)
                : Math.Clamp(before.Brightness, 0, 100);
            var seconds = enabled ? 30 : 0;

            if (!WriteEcHidTimeout(level, seconds))
                return KeyboardAutoOffWriteStatus.FirmwareRefused;

            var after = ReadEcHidTimeout();
            if (after is { } report)
            {
                if ((report.TimeoutSeconds > 0) == enabled)
                {
                    observedBrightness = Math.Clamp(report.Brightness, 0, 100);
                    return KeyboardAutoOffWriteStatus.Applied;
                }

                return KeyboardAutoOffWriteStatus.FirmwareRefused;
            }

            return KeyboardAutoOffWriteStatus.TransportUnavailable;
        }

        // Path 2: APGeAction WMI
        var wmiBefore = GetWmiKeyboardBacklight();
        if (wmiBefore is null && !_transport.IsActionClassPresent())
            return KeyboardAutoOffWriteStatus.TransportUnavailable;

        var resolvedHotkey = ResolveKeyboardAutoOffHotkey(out _);
        if (resolvedHotkey is not { } hotkey)
            return KeyboardAutoOffWriteStatus.TransportUnavailable;

        var wmiLevel = brightness is { } requestedWmi
            ? NearestKeyboardBrightness(requestedWmi)
            : (wmiBefore.HasValue ? Math.Clamp(wmiBefore.Value.Brightness, 0, 100) : 100);
        var wmiSeconds = enabled ? 30 : 0;
        var value = BuildKeyboardBacklightCommand(wmiLevel, hotkey, wmiSeconds);

        _backlightTimeoutCache = null;

        if (!_transport.TryWriteActionFunction(value))
        {
            return wmiBefore.HasValue
                ? KeyboardAutoOffWriteStatus.FirmwareRefused
                : KeyboardAutoOffWriteStatus.TransportUnavailable;
        }

        var wmiAfter = GetWmiKeyboardBacklight();
        if (wmiAfter is null)
            return KeyboardAutoOffWriteStatus.TransportUnavailable;

        _backlightTimeoutCache = (wmiAfter.Value.TimeoutSeconds, DateTime.UtcNow);
        if ((wmiAfter.Value.TimeoutSeconds > 0) == enabled)
        {
            if (!BacklightLevelReadbackBlind)
                observedBrightness = Math.Clamp(wmiAfter.Value.Brightness, 0, 100);
            return KeyboardAutoOffWriteStatus.Applied;
        }

        return KeyboardAutoOffWriteStatus.FirmwareRefused;
    }

    /// <summary>
    /// Resyncs the EC HID 30-second keyboard backlight counter after a LightingHID (<c>0xFF5A</c>)
    /// RGB restore on models with <c>EC_HID &gt;= 0.6</c>: reads <c>GetDeviceStatus</c> (up to 5
    /// retries with 5 ms delay) and writes <c>SetDeviceStatus</c> with <paramref name="activeBrightness"/>
    /// and the EC's current timeout.
    /// </summary>
    public bool ResyncEcHidBacklightTimer(int activeBrightness)
    {
        if (_ecHidVersionProvider != null && !AcerEcHid.SupportsBacklightControl(_ecHidVersionProvider()))
            return false;

        var clampedBrightness = Math.Clamp(activeBrightness, 0, 100);

        if (_ecHidReadTimeout != null || _ecHidWriteTimeout != null)
        {
            for (var attempt = 0; attempt < 5; attempt++)
            {
                if (attempt > 0) _sleep(5);
                if (ReadEcHidTimeout() is { } current)
                    return WriteEcHidTimeout(clampedBrightness, current.TimeoutSeconds);
            }
            return false;
        }

        try
        {
            using var hid = AcerEcHid.Open();
            if (hid == null || !hid.SupportsBacklight)
                return false;

            for (var attempt = 0; attempt < 5; attempt++)
            {
                if (attempt > 0) _sleep(5);
                if (hid.ReadBacklightTimeout() is { } current)
                {
                    var ok = hid.WriteBacklightTimeout(clampedBrightness, current.TimeoutSeconds);
                    if (ok)
                        Logger.Info($"EC HID: resynced keyboard backlight timer after LightingHID restore (brightness={clampedBrightness}%, timeout={current.TimeoutSeconds}s).");
                    else
                        Logger.Warn($"EC HID: failed to resync keyboard backlight timer (brightness={clampedBrightness}%, timeout={current.TimeoutSeconds}s).");
                    return ok;
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Warn("EC HID: could not resync keyboard backlight timer.", ex);
        }

        return false;
    }

    /// <summary>
    /// Enables or disables the 30-second keyboard backlight auto-off. The write carries the brightness
    /// as well, so the level in use is preserved instead of resetting the keyboard to full.
    /// </summary>
    public bool SetKeyboardAutoOff(bool enabled, int? brightness = null) =>
        SetKeyboardAutoOffDetailed(enabled, brightness) == KeyboardAutoOffWriteStatus.Applied;

    /// <summary>
    /// The brightness and timeout <c>APGeAction</c> keeps (byte 4 and byte 5 of the answer, requiring
    /// status byte 0 == 0), or null when this model does not answer. Powers the WMI-only models
    /// (ANV15-41 and similar).
    /// </summary>
    public (int Brightness, int TimeoutSeconds)? GetWmiKeyboardBacklight()
    {
        var resolvedHotkey = ResolveKeyboardAutoOffHotkey(out var probedRaw);
        if (resolvedHotkey is not { } hotkey)
            return null;

        ulong raw;
        if (probedRaw.HasValue)
        {
            raw = probedRaw.Value;
        }
        else if (!_transport.TryReadActionFunction((uint)((hotkey << 8) | 0x80001), out raw))
        {
            return null;
        }

        if ((raw & AcerWmiProtocol.ByteMask) != 0)
            return null;

        return ((int)((raw >> 32) & 0xFF), (int)((raw >> 40) & 0xFF));
    }

    /// <summary>
    /// Sets the brightness through <c>APGeAction</c>, keeping the timeout it reports, and verifies the
    /// level by reading it back. When <paramref name="forceNudge"/> is true, writes an adjacent step
    /// first so firmware whose WMI cache drifted from the EC still applies <paramref name="brightness"/>.
    /// </summary>
    public bool SetWmiKeyboardBrightness(int brightness, bool verify = true, bool forceNudge = false)
    {
        var resolvedHotkey = ResolveKeyboardAutoOffHotkey(out _);
        if (resolvedHotkey is not { } hotkey)
            return false;

        var level = NearestKeyboardBrightness(brightness);
        if (forceNudge) _backlightTimeoutCache = null;
        var timeout = CachedBacklightTimeout();

        if (forceNudge)
        {
            var nudge = PickNudgeBrightnessLevel(level, KeyboardBrightnessLevels);
            if (nudge.HasValue)
            {
                if (_transport.TryWriteActionFunction(BuildKeyboardBacklightCommand(nudge.Value, hotkey, timeout)))
                {
                    Logger.Info($"WMI: nudged keyboard backlight via {nudge.Value}% before setting {level}%.");
                    _sleep(60);
                }
                else
                {
                    _backlightTimeoutCache = null;
                    Logger.Warn($"WMI: keyboard backlight nudge write ({nudge.Value}%) failed.");
                }
            }
        }

        var value = BuildKeyboardBacklightCommand(level, hotkey, timeout);

        if (!_transport.TryWriteActionFunction(value))
        {
            _backlightTimeoutCache = null;
            return false;
        }

        // The read-back is a third ACPI round-trip. Callers driving an animation at several levels
        // per second can skip it; a level the firmware refused is corrected by the next step. A
        // firmware whose read-back never tracks the write (it answers 0 for everything) cannot
        // confirm anything either, so it is skipped rather than reported as a refusal.
        if (!verify || BacklightLevelReadbackBlind) return true;

        var after = GetWmiKeyboardBacklight();
        if (after is { } report && report.Brightness == level) return true;

        // Say which way it failed: a firmware that accepts the write but reports a different level is
        // a different problem from one that refuses the call outright.
        Logger.Warn($"WMI: the backlight was set to {level}% but reads back " +
                    $"{(after is { } seen ? $"{seen.Brightness}%" : "nothing")}.");
        return false;
    }

    /// <summary>
    /// Sets the keyboard brightness on whichever path this model has: the EC HID interface first
    /// (requires EC HID version &gt;= 0.6), then <c>APGeAction</c>. The level is snapped to what
    /// the firmware keeps.
    /// </summary>
    public bool SetKeyboardBrightness(int brightness, bool verify = true, bool forceNudge = false)
    {
        var level = NearestKeyboardBrightness(brightness);

        if (_ecHidVersionProvider == null || AcerEcHid.SupportsBacklightControl(_ecHidVersionProvider()))
        {
            try
            {
                using var hid = AcerEcHid.Open();
                if (hid != null && hid.SupportsBacklight)
                {
                    // The write carries the timeout too, so keep the one the controller reports.
                    var timeout = hid.ReadBacklightTimeout()?.TimeoutSeconds ?? 0;
                    if (hid.WriteBacklightTimeout(level, timeout)) return true;
                }
            }
            catch (Exception ex)
            {
                Logger.Warn("Keyboard: could not set the brightness over the EC HID.", ex);
                AcerCapabilitiesProvider.Invalidate();
            }
        }

        return SetWmiKeyboardBrightness(level, verify, forceNudge);
    }

    /// <summary>
    /// The controller's own mode-change acknowledgment: it blinks the keyboard and, through the
    /// firmware, brings the power/mode key and the cover logo with it. That is the shape the OEM
    /// software has.
    ///
    /// Its colour comes from a fixed palette selected by the colour bytes, not from the bytes
    /// themselves (see <see cref="ModeColor"/>). With the right values the blink is white, orange,
    /// red, violet and green exactly as NitroSense shows it, including the mode key.
    /// </summary>
    public void FlashForMode(PowerProfile profile)
    {
        if (!AcerKeyboard.IsAvailable()) return;

        // Keep the software sync off the LEDs while the controller plays the ~1.5 s acknowledgement.
        LightingSync.Pause(ModeFlashSyncPauseMs);

        lock (_flashGate)
        {
            try
            {
                if (AcerKeyboard.Blink(ModeColor(profile)))
                    Logger.Info($"Keyboard: mode-change flash for {profile} sent.");
                else
                    Logger.Warn($"Keyboard: the mode-change flash was refused for {profile}.");
            }
            catch (Exception ex)
            {
                Logger.Warn($"Keyboard: the mode-change flash for {profile} failed.", ex);
            }
        }
    }

    private (int Brightness, int TimeoutSeconds)? ReadEcHidTimeout()
    {
        if (_ecHidVersionProvider != null && !AcerEcHid.SupportsBacklightControl(_ecHidVersionProvider()))
            return null;

        return _ecHidReadTimeout != null ? _ecHidReadTimeout() : GetKeyboardBacklightTimeout();
    }

    private bool WriteEcHidTimeout(int brightness, int timeoutSeconds)
    {
        if (_ecHidVersionProvider != null && !AcerEcHid.SupportsBacklightControl(_ecHidVersionProvider()))
            return false;

        return _ecHidWriteTimeout != null
            ? _ecHidWriteTimeout(brightness, timeoutSeconds)
            : SetKeyboardBacklightTimeout(timeoutSeconds, brightness);
    }

    private static ulong BuildKeyboardBacklightCommand(int level, int hotkey, int timeoutSeconds) =>
        ((ulong)level << 32) | ((ulong)hotkey << 8) | ((ulong)timeoutSeconds << 40) | KeyboardAutoOffFlags;

    internal static int? ReadRegistryBacklightHotkey(string subKeyPath)
    {
        if (SimulationRuntime.IsActive)
            return null;

        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(subKeyPath);
            if (key?.GetValue(BacklightHotkeyValueName) is int value && value is > 0 and <= 0xFF)
                return value;
        }
        catch
        {
            // Absent or unreadable on machines without Acer OEM software.
        }

        return null;
    }

    internal static int? ResolveBacklightHotkeyPriority(
        int? smbiosHotkey,
        int? acerAgentRegistryHotkey,
        int? nitroSense3RegistryHotkey,
        Func<int, (bool Ok, ulong Raw)>? probeFallback0x84,
        out ulong? probedRaw)
    {
        probedRaw = null;

        if (smbiosHotkey is > 0 and <= 0xFF)
            return smbiosHotkey.Value;

        if (acerAgentRegistryHotkey is > 0 and <= 0xFF)
            return acerAgentRegistryHotkey.Value;

        if (nitroSense3RegistryHotkey is > 0 and <= 0xFF)
            return nitroSense3RegistryHotkey.Value;

        if (probeFallback0x84 != null)
        {
            var (ok, raw) = probeFallback0x84(FallbackAutoOffHotkey);
            if (ok && (raw & AcerWmiProtocol.ByteMask) == 0)
            {
                probedRaw = raw;
                return FallbackAutoOffHotkey;
            }
        }

        return null;
    }

    internal int? ResolveKeyboardAutoOffHotkey() => ResolveKeyboardAutoOffHotkey(out _);

    internal int? ResolveKeyboardAutoOffHotkey(out ulong? probedRaw)
    {
        probedRaw = null;

        // Read once: sound sync calls this on every brightness step, and opening the registry key
        // per step was pure overhead next to the ACPI work it was feeding.
        if (_autoOffHotkeyCache is { } cached) return cached;

        if (_hotkeyProvider != null)
        {
            var provided = _hotkeyProvider();
            _autoOffHotkeyCache = provided;
            return provided;
        }

        int? smbiosHotkey = null;
        try
        {
            smbiosHotkey = _smbiosHotkeyProvider != null
                ? _smbiosHotkeyProvider()
                : AcerCapabilitiesProvider.Current.Smbios.BacklightHotkey;
        }
        catch
        {
            // Fall through to registry or probed fallback 0x84.
        }

        int? acerAgentHotkey = null;
        if (smbiosHotkey is not (> 0 and <= 0xFF))
        {
            try
            {
                acerAgentHotkey = _registryHotkeyProvider != null
                    ? _registryHotkeyProvider()
                    : ReadRegistryBacklightHotkey(AcerAgentServiceRegPath);
            }
            catch
            {
                // Fall through to NitroSense 3.1 registry or probed fallback 0x84.
            }
        }

        int? nitroSense3Hotkey = null;
        if (smbiosHotkey is not (> 0 and <= 0xFF) && acerAgentHotkey is not (> 0 and <= 0xFF))
        {
            try
            {
                if (_nitroSense3RegistryHotkeyProvider != null)
                {
                    nitroSense3Hotkey = _nitroSense3RegistryHotkeyProvider();
                }
                else if (_registryHotkeyProvider == null)
                {
                    nitroSense3Hotkey = ReadRegistryBacklightHotkey(NitroSense3RegPath);
                }
            }
            catch
            {
                // Fall through to probed fallback 0x84.
            }
        }

        var resolved = ResolveBacklightHotkeyPriority(
            smbiosHotkey,
            acerAgentHotkey,
            nitroSense3Hotkey,
            fallback =>
            {
                var ok = _transport.TryReadActionFunction((uint)((fallback << 8) | 0x80001), out var raw);
                return (ok, raw);
            },
            out probedRaw);

        if (resolved.HasValue)
            _autoOffHotkeyCache = resolved.Value;

        return resolved;
    }

    private int CachedBacklightTimeout()
    {
        var now = DateTime.UtcNow;
        if (_backlightTimeoutCache is { } cached && (now - cached.ReadAt).TotalSeconds < 10)
            return cached.Seconds;

        var seconds = GetWmiKeyboardBacklight()?.TimeoutSeconds ?? 0;
        _backlightTimeoutCache = (seconds, now);
        return seconds;
    }
}
