using System;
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
    private static readonly SwitchableAcerWmiTransport SwitchableTransport = new(new AcerWmiTransport());
    internal static IAcerWmiTransport Transport => SwitchableTransport;

    private static readonly AcerPowerModeService PowerModes = new(Transport);
    private static readonly AcerFanTelemetryService FanTelemetry = new(Transport, PowerModes.IsTurboModeSupported);
    private static readonly AcerBatteryWmiService Battery = new(Transport);
    private static readonly AcerKeyboardBacklightService KeyboardBacklight = new(Transport);
    private static readonly AcerDisplayMuxWmiService DisplayMux = new(Transport);

    internal static IDisposable UseTransportForSimulation(IAcerWmiTransport transport)
    {
        ArgumentNullException.ThrowIfNull(transport);
        var previous = SwitchableTransport.Swap(transport);
        ResetServicesForSimulation(previous, transport);
        return new SimulationTransportScope(transport, previous);
    }

    private static void ResetServicesForSimulation(IAcerWmiTransport outgoing, IAcerWmiTransport incoming)
    {
        outgoing.InvalidateConnections();
        incoming.InvalidateConnections();
        PowerModes.ResetCacheForSimulation();
        FanTelemetry.ResetCacheForSimulation();
        Battery.ResetCacheForSimulation();
        KeyboardBacklight.ResetCacheForSimulation();
    }

    private sealed class SimulationTransportScope : IDisposable
    {
        private readonly IAcerWmiTransport _installed;
        private readonly IAcerWmiTransport _previous;
        private int _disposed;

        public SimulationTransportScope(IAcerWmiTransport installed, IAcerWmiTransport previous)
        {
            _installed = installed;
            _previous = previous;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            if (SwitchableTransport.RestoreIfCurrent(_installed, _previous))
                ResetServicesForSimulation(_installed, _previous);
        }
    }

    private sealed class SwitchableAcerWmiTransport : IAcerWmiTransport
    {
        private readonly object _swapGate = new();
        private volatile IAcerWmiTransport _inner;

        public SwitchableAcerWmiTransport(IAcerWmiTransport initial)
        {
            _inner = initial ?? throw new ArgumentNullException(nameof(initial));
        }

        public IAcerWmiTransport Swap(IAcerWmiTransport next)
        {
            lock (_swapGate)
            {
                var previous = _inner;
                _inner = next;
                return previous;
            }
        }

        public bool RestoreIfCurrent(IAcerWmiTransport expected, IAcerWmiTransport previous)
        {
            lock (_swapGate)
            {
                if (!ReferenceEquals(_inner, expected))
                    return false;
                _inner = previous;
                return true;
            }
        }

        public bool IsHardwareSupported() => _inner.IsHardwareSupported();
        public void InvalidateConnections() => _inner.InvalidateConnections();
        public void InvalidateGaming() => _inner.InvalidateGaming();
        public void InvalidateBattery() => _inner.InvalidateBattery();
        public T ExecuteLocked<T>(Func<T> action) => _inner.ExecuteLocked(action);
        public bool IsGamingAvailable() => _inner.IsGamingAvailable();
        public bool InvokeGaming(string methodName, ulong input) => _inner.InvokeGaming(methodName, input);
        public ulong? InvokeGamingRaw(string methodName, ulong input) => _inner.InvokeGamingRaw(methodName, input);
        public bool TryInvokeGamingRaw(string methodName, ulong input, out ulong? output) =>
            _inner.TryInvokeGamingRaw(methodName, input, out output);
        public ulong? ReadGamingMethod(string methodName, uint input, bool logFailure = true) =>
            _inner.ReadGamingMethod(methodName, input, logFailure);
        public ulong? ReadGamingSensorRaw(uint address) => _inner.ReadGamingSensorRaw(address);
        public ulong? ReadGamingScalar(string methodName, ulong input) => _inner.ReadGamingScalar(methodName, input);
        public bool WriteGamingScalar(string methodName, ulong input) => _inner.WriteGamingScalar(methodName, input);
        public bool WriteGamingArray(string methodName, byte[] input) => _inner.WriteGamingArray(methodName, input);
        public byte[]? ReadGamingArray(string methodName) => _inner.ReadGamingArray(methodName);
        public byte[]? ReadGamingArray(string methodName, bool logFailure, bool invalidateOnError) =>
            _inner.ReadGamingArray(methodName, logFailure, invalidateOnError);
        public bool GamingInputIsArray(string methodName) => _inner.GamingInputIsArray(methodName);
        public string GamingInputShape(string methodName) => _inner.GamingInputShape(methodName);
        public bool TryReadActionFunction(uint input, out ulong value) => _inner.TryReadActionFunction(input, out value);
        public bool TryWriteActionFunction(ulong value) => _inner.TryWriteActionFunction(value);
        public BatteryWriteResult TrySetBatteryHealthControl(byte batteryNo, byte functionMask, byte functionStatus) =>
            _inner.TrySetBatteryHealthControl(batteryNo, functionMask, functionStatus);
        public BatteryCalibrationStatusRaw? GetBatteryHealthControlStatus(byte batteryNo, byte functionQuery) =>
            _inner.GetBatteryHealthControlStatus(batteryNo, functionQuery);
        public WmiClassInfo ProbeGamingClass() => _inner.ProbeGamingClass();
        public WmiClassInfo ProbeBatteryClass() => _inner.ProbeBatteryClass();
        public bool TryGetClassMethods(string className, out string[] methods) =>
            _inner.TryGetClassMethods(className, out methods);
        public bool IsActionClassPresent() => _inner.IsActionClassPresent();
        public string[] GetClassMethods(string className) => _inner.GetClassMethods(className);
    }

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
