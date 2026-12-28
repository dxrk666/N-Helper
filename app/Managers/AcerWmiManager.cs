using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NHelper.Enums;
using NHelper.Managers.Acer;

namespace NHelper.Managers;

/// <summary>Power-off USB charging: on or off, and the battery level it stops at (null: none).</summary>
public readonly record struct UsbChargingState(bool On, int? Floor);

/// <summary>
/// Thin static facade over the Acer WMI transport and domain services in <see cref="Acer"/>.
/// </summary>
public static class AcerWmiManager
{
    internal static IAcerWmiTransport Transport { get; } = new AcerWmiTransport();

    private static readonly AcerPowerModeService PowerModes = new(Transport);
    private static readonly AcerFanTelemetryService FanTelemetry = new(Transport, PowerModes.IsTurboModeSupported);
    private static readonly AcerBatteryWmiService Battery = new(Transport);
    private static readonly AcerKeyboardBacklightService KeyboardBacklight = new(Transport);
    private static readonly AcerDisplayMuxWmiService DisplayMux = new(Transport);

    /// <summary>Where the backlight brightness can be set on this model.</summary>
    public enum KeyboardBacklightPath
    {
        None,
        EcHid,
        Wmi
    }

    /// <summary>What the five-step backlight offers on a machine that has every step.</summary>
    public static readonly int[] DefaultKeyboardBrightnessLevels =
        AcerKeyboardBacklightService.DefaultKeyboardBrightnessLevels;

    // Transport

    public static void InvalidateConnections() => Transport.InvalidateConnections();

    public static bool IsHardwareSupported() => Transport.IsHardwareSupported();

    internal static ulong? ReadGamingScalar(string methodName, ulong input) =>
        Transport.ReadGamingScalar(methodName, input);

    internal static bool WriteGamingScalar(string methodName, ulong input) =>
        Transport.WriteGamingScalar(methodName, input);

    internal static bool TryReadGamingMiscRaw(uint setting, out ulong? raw)
    {
        ulong? captured = null;
        var ok = Transport.ExecuteLocked(() =>
            Transport.TryInvokeGamingRaw(AcerWmiProtocol.GetGamingMiscSetting, setting, out captured));
        raw = captured;
        return ok;
    }

    internal static bool TryWriteGamingMiscRaw(ulong payload, out ulong? raw)
    {
        ulong? captured = null;
        var ok = Transport.ExecuteLocked(() =>
            Transport.TryInvokeGamingRaw(AcerWmiProtocol.SetGamingMiscSetting, payload, out captured));
        raw = captured;
        return ok;
    }

    internal static bool WriteGamingArray(string methodName, byte[] input) =>
        Transport.WriteGamingArray(methodName, input);

    internal static byte[]? ReadGamingArray(string methodName, bool logFailure = true, bool invalidateOnError = true) =>
        Transport.ReadGamingArray(methodName, logFailure, invalidateOnError);

    internal static bool GamingInputIsArray(string methodName) =>
        Transport.GamingInputIsArray(methodName);

    internal static string GamingInputShape(string methodName) =>
        Transport.GamingInputShape(methodName);

    // Power modes & CoolBoost

    public static bool IsTurboModeSupported() => PowerModes.IsTurboModeSupported();

    public static bool IsEcoModeSupported() => PowerModes.IsEcoModeSupported();

    public static IReadOnlyList<PowerProfile> SupportedProfileChoices() =>
        PowerModes.SupportedProfileChoices();

    public static IReadOnlyList<PowerProfile> AllowedProfileChoices(bool isOnline) =>
        PowerModes.AllowedProfileChoices(isOnline);

    public static bool IsModeAllowed(PowerProfile profile, bool isOnline) =>
        PowerModes.IsModeAllowed(profile, isOnline);

    public static PowerProfile ClampModeForSource(PowerProfile profile, bool isOnline) =>
        PowerModes.ClampModeForSource(profile, isOnline);

    public static bool FansLockedForMode(PowerProfile profile) =>
        PowerModes.FansLockedForMode(profile);

    public static Task SetPowerModeAsync(PowerProfile profile) =>
        PowerModes.SetPowerModeAsync(profile);

    public static PowerProfile? GetEcPowerMode() => PowerModes.GetEcPowerMode();

    public static PowerProfile? GetWindowsPowerPlanMode() => PowerModes.GetWindowsPowerPlanMode();

    public static bool CoolBoostSupported => PowerModes.CoolBoostSupported;

    public static bool? GetCoolBoost() => PowerModes.GetCoolBoost();

    public static bool SetCoolBoost(bool on) => PowerModes.SetCoolBoost(on);

    // Fans & telemetry

    public static Task<bool> SetFansAsync(FanProfile profile) =>
        FanTelemetry.SetFansAsync(profile);

    internal static Task<bool> SetFansAsync(FanProfile profile, int settleDelayMs, CancellationToken ct = default) =>
        FanTelemetry.SetFansAsync(profile, settleDelayMs, ct);

    public static Task<bool> SetCustomFansAsync(int cpuSpeed, int gpuSpeed) =>
        FanTelemetry.SetCustomFansAsync(cpuSpeed, gpuSpeed);

    internal static Task<bool> SetCustomFansAsync(int cpuSpeed, int gpuSpeed, int settleDelayMs, CancellationToken ct = default) =>
        FanTelemetry.SetCustomFansAsync(cpuSpeed, gpuSpeed, settleDelayMs, ct);

    public static (int CpuTemp, int CpuRpm, int GpuTemp, int GpuRpm) GetSystemTelemetry() =>
        FanTelemetry.GetSystemTelemetry();

    public static Dictionary<string, object?> GetDiagnosticsSnapshot() =>
        FanTelemetry.GetDiagnosticsSnapshot();

    // Battery & USB charging

    public static Task<bool> SetChargeLimitAsync(bool enable) =>
        Battery.SetChargeLimitAsync(enable);

    public static BatteryHealthStatus? GetBatteryHealthControlStatus() =>
        Battery.GetBatteryHealthControlStatus();

    public static (bool Supported, bool Active)? GetBatteryCalibration() =>
        Battery.GetBatteryCalibration();

    public static Task<bool> SetBatteryCalibrationAsync(bool enable) =>
        Battery.SetBatteryCalibrationAsync(enable);

    public static UsbChargingState? GetUsbCharging() => Battery.GetUsbCharging();

    public static bool SetUsbCharging(bool on, int floor) =>
        Battery.SetUsbCharging(on, floor);

    // Keyboard backlight

    public static IReadOnlyList<int> KeyboardBrightnessLevels =>
        KeyboardBacklight.KeyboardBrightnessLevels;

    public static bool KeyboardBrightnessStepsReduced =>
        KeyboardBacklight.KeyboardBrightnessStepsReduced;

    public static bool BacklightLevelsUnverified =>
        KeyboardBacklight.BacklightLevelsUnverified;

    public static bool BacklightLevelReadbackBlind =>
        KeyboardBacklight.BacklightLevelReadbackBlind;

    public static int NearestKeyboardBrightness(int percent) =>
        KeyboardBacklight.NearestKeyboardBrightness(percent);

    internal static int? PickNudgeBrightnessLevel(int targetLevel, IReadOnlyList<int> levels) =>
        AcerKeyboardBacklightService.PickNudgeBrightnessLevel(targetLevel, levels);

    public static IReadOnlyList<int> LoadKeyboardBrightnessLevels() =>
        KeyboardBacklight.LoadKeyboardBrightnessLevels();

    public static IReadOnlyList<int> ProbeKeyboardBrightnessLevels() =>
        KeyboardBacklight.ProbeKeyboardBrightnessLevels();

    public static KeyboardBacklightPath GetKeyboardBacklightPath() =>
        KeyboardBacklight.GetKeyboardBacklightPath();

    public static (int Brightness, int TimeoutSeconds)? GetKeyboardBacklightTimeout() =>
        KeyboardBacklight.GetKeyboardBacklightTimeout();

    public static bool SetKeyboardBacklightTimeout(int timeoutSeconds, int? brightness = null) =>
        KeyboardBacklight.SetKeyboardBacklightTimeout(timeoutSeconds, brightness);

    public static bool? GetKeyboardAutoOff() => KeyboardBacklight.GetKeyboardAutoOff();

    internal static KeyboardAutoOffWriteStatus SetKeyboardAutoOffDetailed(bool enabled, int? brightness = null) =>
        KeyboardBacklight.SetKeyboardAutoOffDetailed(enabled, brightness);

    internal static KeyboardAutoOffWriteStatus SetKeyboardAutoOffDetailed(
        bool enabled,
        int? brightness,
        out int? observedBrightness) =>
        KeyboardBacklight.SetKeyboardAutoOffDetailed(enabled, brightness, out observedBrightness);

    public static bool SetKeyboardAutoOff(bool enabled, int? brightness = null) =>
        KeyboardBacklight.SetKeyboardAutoOff(enabled, brightness);

    internal static bool ResyncEcHidBacklightTimer(int activeBrightness) =>
        KeyboardBacklight.ResyncEcHidBacklightTimer(activeBrightness);

    public static (int Brightness, int TimeoutSeconds)? GetKeyboardBacklightState() =>
        GetKeyboardBacklightTimeout() ?? GetWmiKeyboardBacklight();

    public static (int Brightness, int TimeoutSeconds)? GetWmiKeyboardBacklight() =>
        KeyboardBacklight.GetWmiKeyboardBacklight();

    public static bool SetWmiKeyboardBrightness(int brightness, bool verify = true, bool forceNudge = false) =>
        KeyboardBacklight.SetWmiKeyboardBrightness(brightness, verify, forceNudge);

    public static bool SetKeyboardBrightness(int brightness, bool verify = true, bool forceNudge = false) =>
        KeyboardBacklight.SetKeyboardBrightness(brightness, verify, forceNudge);

    internal static void FlashForMode(PowerProfile profile) =>
        KeyboardBacklight.FlashForMode(profile);

    // Display & GPU MUX

    public static bool? GetHardwareWinLock() => DisplayMux.GetHardwareWinLock();

    public static bool SetHardwareWinLock(bool locked) => DisplayMux.SetHardwareWinLock(locked);

    public static (bool Supported, bool On)? GetLcdOverdrive() =>
        DisplayMux.GetLcdOverdrive();

    public static bool SetLcdOverdrive(bool on) => DisplayMux.SetLcdOverdrive(on);

    public static (bool AnimationEnabled, bool SoundMuted)? GetBootSound(bool supportsMute) =>
        DisplayMux.GetBootSound(supportsMute);

    public static bool SetBootSound(bool animationEnabled, bool soundMuted, bool supportsMute) =>
        DisplayMux.SetBootSound(animationEnabled, soundMuted, supportsMute);

    public static Task<(byte Mask, byte Mode)?> ReadGpuMuxAsync() =>
        DisplayMux.ReadGpuMuxAsync();

    public static Task<(bool Ok, byte Status, byte Stored)> SetGpuMuxAsync(byte mode) =>
        DisplayMux.SetGpuMuxAsync(mode);
}
