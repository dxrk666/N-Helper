using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NHelper.Diagnostics;
using NHelper.Enums;
using NHelper.Helpers;

namespace NHelper.Managers.Acer;

internal sealed class AcerFanTelemetryService
{
    internal const int PowerModeFanSettleMs = 120;
    internal const int AutoReadbackSettleMs = 28;
    internal const int AutoRetryDelayMs = 30;

    private readonly IAcerWmiTransport _transport;
    private readonly Func<bool> _isTurboSupported;
    private readonly Func<int, CancellationToken, Task> _delayAsync;
    private readonly object _readbackCacheGate = new();
    private bool? _hasGetGamingFanBehavior;
    private bool _unrecognizedAutoReadbackLogged;
    private bool _cpuOnlyAutoReadbackLogged;
    private bool _telemetryFailureLogged;

    private readonly record struct AutoReadbackOutcome(
        uint QueryInput,
        ulong? Raw,
        bool? Interpreted,
        bool CpuOnlyVerified);

    public AcerFanTelemetryService(
        IAcerWmiTransport transport,
        Func<bool>? isTurboSupported = null,
        Func<int, CancellationToken, Task>? delayAsync = null)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _isTurboSupported = isTurboSupported ?? (() => false);
        _delayAsync = delayAsync ?? (static (ms, ct) => Task.Delay(ms, ct));
    }

    public async Task<bool> SetFansAsync(FanProfile profile, int settleDelayMs = 0, CancellationToken ct = default)
    {
        if (settleDelayMs > 0)
            await _delayAsync(settleDelayMs, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        var writeOk = await Task.Run(() =>
        {
            return _transport.ExecuteLocked(() =>
            {
                switch (profile)
                {
                    case FanProfile.Auto:
                        return InvokeFanBehaviorLocked(AcerWmiProtocol.FanBehaviorAuto);

                    case FanProfile.Max:
                        return InvokeFanBehaviorLocked(AcerWmiProtocol.FanBehaviorMax);

                    default:
                        // Legacy Quiet/Medium values act as a fixed custom percentage.
                        var speed = FanSafety.Clamp((int)profile);
                        if (!InvokeFanBehaviorLocked(AcerWmiProtocol.FanBehaviorCustom))
                            return false;
                        var cpu = InvokeFanSpeed(AcerWmiProtocol.CpuFanDevice, speed);
                        var gpuA = InvokeFanSpeed(AcerWmiProtocol.GpuFanDeviceA, speed);
                        var gpuB = InvokeFanSpeed(AcerWmiProtocol.GpuFanDeviceB, speed);
                        return cpu && gpuA && gpuB;
                }
            });
        }).ConfigureAwait(false);

        if (!writeOk || profile != FanProfile.Auto || ct.IsCancellationRequested || !SupportsFanBehaviorReadback())
            return writeOk;

        try
        {
            await _delayAsync(AutoReadbackSettleMs, ct).ConfigureAwait(false);
            var readback = await Task.Run(() =>
                _transport.ExecuteLocked(ReadAutoFanBehaviorLocked)).ConfigureAwait(false);
            if (readback.Interpreted == true)
            {
                if (readback.CpuOnlyVerified)
                    LogCpuOnlyAutoReadbackOnce(readback.Raw);
                return true;
            }

            if (readback.Interpreted == null)
            {
                bool shouldLog;
                lock (_readbackCacheGate)
                {
                    shouldLog = !_unrecognizedAutoReadbackLogged;
                    _unrecognizedAutoReadbackLogged = true;
                }

                if (shouldLog)
                {
                    Logger.Info(
                        $"WMI: GetGamingFanBehavior(0x{readback.QueryInput:X}) returned {(readback.Raw is { } r ? $"0x{r:X}" : "null")} " +
                        "after Auto write; readback format unrecognized/unsupported, skipping retry.");
                }

                return true;
            }

            Logger.Warn(
                $"WMI: SetGamingFanBehavior(Auto) readback mismatch (gmInput=0x{readback.QueryInput:X}, gmOutput=0x{readback.Raw!.Value:X}); retrying Auto once.");

            await _delayAsync(AutoRetryDelayMs, ct).ConfigureAwait(false);
            var retryWriteOk = await Task.Run(() =>
                _transport.ExecuteLocked(() => InvokeFanBehaviorLocked(AcerWmiProtocol.FanBehaviorAuto))).ConfigureAwait(false);
            if (!retryWriteOk)
                return false;

            await _delayAsync(AutoReadbackSettleMs, ct).ConfigureAwait(false);
            var retryReadback = await Task.Run(() =>
                _transport.ExecuteLocked(ReadAutoFanBehaviorLocked)).ConfigureAwait(false);
            if (retryReadback.Interpreted == false)
            {
                Logger.Warn(
                    $"WMI: SetGamingFanBehavior(Auto) still mismatched after retry (gmInput=0x{retryReadback.QueryInput:X}, gmOutput=0x{retryReadback.Raw!.Value:X}).");
            }
            else if (retryReadback.Interpreted == true && retryReadback.CpuOnlyVerified)
            {
                LogCpuOnlyAutoReadbackOnce(retryReadback.Raw);
            }

            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    public async Task<bool> SetCustomFansAsync(int cpuSpeed, int gpuSpeed, int settleDelayMs = 0, CancellationToken ct = default)
    {
        // Clamp at the hardware boundary as well as in the UI so a stale registry value
        // or curve cannot request 0% or an out-of-range speed.
        cpuSpeed = FanSafety.Clamp(cpuSpeed);
        gpuSpeed = FanSafety.Clamp(gpuSpeed);

        if (settleDelayMs > 0)
            await _delayAsync(settleDelayMs, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        return await Task.Run(() =>
        {
            return _transport.ExecuteLocked(() =>
            {
                if (!InvokeFanBehaviorLocked(AcerWmiProtocol.FanBehaviorCustom))
                    return false;
                var cpu = InvokeFanSpeed(AcerWmiProtocol.CpuFanDevice, cpuSpeed);
                var gpuA = InvokeFanSpeed(AcerWmiProtocol.GpuFanDeviceA, gpuSpeed);
                var gpuB = InvokeFanSpeed(AcerWmiProtocol.GpuFanDeviceB, gpuSpeed);
                return cpu && gpuA && gpuB;
            });
        }).ConfigureAwait(false);
    }

    internal static bool? TryInterpretAutoReadback(ulong? raw)
    {
        if (raw is not { } value)
            return null;
        if ((value & AcerWmiProtocol.ByteMask) != 0)
            return null;
        if ((value >> 16) != 0)
            return null;

        var modeByte = (byte)((value >> 8) & 0xFF);
        if (modeByte == 0x00 || (modeByte & 0x3C) != 0)
            return null;

        var cpuMode = modeByte & 0x03;
        var gpuMode = (modeByte >> 6) & 0x03;

        if (cpuMode is 2 or 3 || gpuMode is 2 or 3)
            return false;
        if (cpuMode == 1 || gpuMode == 1)
            return true;

        return null;
    }

    private bool InvokeFanBehaviorLocked(ulong payload)
    {
        if (!_transport.TryInvokeGamingRaw(AcerWmiProtocol.SetGamingFanBehavior, payload, out var raw))
            return false;

        if (raw is { } value && (value & AcerWmiProtocol.ByteMask) != 0)
        {
            Logger.Warn($"WMI: SetGamingFanBehavior(0x{payload:X}) rejected by firmware (gmOutput=0x{value:X}).");
            return false;
        }

        return true;
    }

    private bool SupportsFanBehaviorReadback()
    {
        lock (_readbackCacheGate)
        {
            if (_hasGetGamingFanBehavior is { } cached)
                return cached;
        }

        // Probe outside _readbackCacheGate so _transport._gate is never nested under it.
        if (!_transport.TryGetClassMethods(AcerWmiProtocol.GamingClass, out var methods))
            return false;

        var present = false;
        foreach (var method in methods)
        {
            if (string.Equals(method, AcerWmiProtocol.GetGamingFanBehavior, StringComparison.OrdinalIgnoreCase))
            {
                present = true;
                break;
            }
        }

        lock (_readbackCacheGate)
        {
            _hasGetGamingFanBehavior = present;
        }

        return present;
    }

    private AutoReadbackOutcome ReadAutoFanBehaviorLocked()
    {
        var allRaw = _transport.ReadGamingMethod(
            AcerWmiProtocol.GetGamingFanBehavior,
            AcerWmiProtocol.FanBehaviorQueryAll,
            logFailure: false);
        if (!(allRaw is { } allValue && (allValue & AcerWmiProtocol.ByteMask) != 0))
        {
            return new AutoReadbackOutcome(
                AcerWmiProtocol.FanBehaviorQueryAll,
                allRaw,
                TryInterpretAutoReadback(allRaw),
                CpuOnlyVerified: false);
        }

        // 0x0F rejected with a non-zero status byte: fall back to CPU (0x01), then verify GPU (0x04 / 0x02).
        var cpuRaw = _transport.ReadGamingMethod(
            AcerWmiProtocol.GetGamingFanBehavior,
            AcerWmiProtocol.FanBehaviorQueryCpu,
            logFailure: false);
        var cpuInterpreted = TryInterpretAutoReadback(cpuRaw);
        if (cpuInterpreted != true)
        {
            return new AutoReadbackOutcome(
                AcerWmiProtocol.FanBehaviorQueryCpu,
                cpuRaw,
                cpuInterpreted,
                CpuOnlyVerified: false);
        }

        var gpuBRaw = _transport.ReadGamingMethod(
            AcerWmiProtocol.GetGamingFanBehavior,
            AcerWmiProtocol.FanBehaviorQueryGpuB,
            logFailure: false);
        var gpuBInterpreted = TryInterpretAutoReadback(gpuBRaw);
        if (gpuBInterpreted.HasValue)
        {
            return new AutoReadbackOutcome(
                AcerWmiProtocol.FanBehaviorQueryGpuB,
                gpuBRaw,
                gpuBInterpreted,
                CpuOnlyVerified: false);
        }

        var gpuARaw = _transport.ReadGamingMethod(
            AcerWmiProtocol.GetGamingFanBehavior,
            AcerWmiProtocol.FanBehaviorQueryGpuA,
            logFailure: false);
        var gpuAInterpreted = TryInterpretAutoReadback(gpuARaw);
        if (gpuAInterpreted.HasValue)
        {
            return new AutoReadbackOutcome(
                AcerWmiProtocol.FanBehaviorQueryGpuA,
                gpuARaw,
                gpuAInterpreted,
                CpuOnlyVerified: false);
        }

        return new AutoReadbackOutcome(
            AcerWmiProtocol.FanBehaviorQueryCpu,
            cpuRaw,
            Interpreted: true,
            CpuOnlyVerified: true);
    }

    private void LogCpuOnlyAutoReadbackOnce(ulong? cpuRaw)
    {
        bool shouldLog;
        lock (_readbackCacheGate)
        {
            shouldLog = !_cpuOnlyAutoReadbackLogged;
            _cpuOnlyAutoReadbackLogged = true;
        }

        if (shouldLog)
        {
            Logger.Info(
                $"WMI: GetGamingFanBehavior(0x{AcerWmiProtocol.FanBehaviorQueryAll:X}) failed and fallback " +
                $"0x{AcerWmiProtocol.FanBehaviorQueryCpu:X} returned {(cpuRaw is { } r ? $"0x{r:X}" : "null")} " +
                "(confirmed CPU fan Auto only; GPU fan state unverified via 0x4/0x2).");
        }
    }

    public (int CpuTemp, int CpuRpm, int GpuTemp, int GpuRpm) GetSystemTelemetry()
    {
        return _transport.ExecuteLocked<(int CpuTemp, int CpuRpm, int GpuTemp, int GpuRpm)>(() =>
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    if (!_transport.IsGamingAvailable()) return default;

                    var cpuTemp = ReadSensor(AcerWmiProtocol.CpuTemperature, AcerWmiProtocol.ByteMask);
                    var cpuRpm = ReadSensor(AcerWmiProtocol.CpuFanRpm, AcerWmiProtocol.WordMask);
                    var gpuRpm = ReadSensor(AcerWmiProtocol.GpuFanRpm, AcerWmiProtocol.WordMask);

                    var gpuTemp = ReadSensor(AcerWmiProtocol.GpuTemperaturePrimary, AcerWmiProtocol.ByteMask);
                    if (gpuTemp is null or 0) gpuTemp = ReadSensor(AcerWmiProtocol.GpuTemperatureFallbackA, AcerWmiProtocol.ByteMask);
                    if (gpuTemp is null or 0) gpuTemp = ReadSensor(AcerWmiProtocol.GpuTemperatureFallbackB, AcerWmiProtocol.ByteMask);

                    if (cpuTemp == null && cpuRpm == null && gpuTemp == null && gpuRpm == null)
                        throw new InvalidOperationException("All Acer sensor reads failed.");

                    _telemetryFailureLogged = false;
                    return (cpuTemp ?? 0, cpuRpm ?? 0, gpuTemp ?? 0, gpuRpm ?? 0);
                }
                catch (Exception ex)
                {
                    _transport.InvalidateGaming();
                    if (attempt == 0) continue;

                    if (!_telemetryFailureLogged)
                    {
                        Logger.Warn("WMI: telemetry read failed; will retry on the next poll.", ex);
                        _telemetryFailureLogged = true;
                    }
                }
            }

            return default;
        });
    }

    public Dictionary<string, object?> GetDiagnosticsSnapshot()
    {
        var result = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        var errors = new List<string>();

        try { result["hardwareSupported"] = _transport.IsHardwareSupported(); }
        catch (Exception ex) { errors.Add($"hardwareSupported: {ex.Message}"); }

        try { result["turboSupported"] = _isTurboSupported(); }
        catch (Exception ex) { errors.Add($"turboSupported: {ex.Message}"); }

        try
        {
            var telemetry = GetSystemTelemetry();
            result["telemetry"] = new Dictionary<string, object?>
            {
                ["cpuTemperatureC"] = telemetry.CpuTemp,
                ["cpuFanRpm"] = telemetry.CpuRpm,
                ["gpuTemperatureC"] = telemetry.GpuTemp,
                ["gpuFanRpm"] = telemetry.GpuRpm
            };
        }
        catch (Exception ex)
        {
            errors.Add($"telemetry: {ex.Message}");
            Logger.Warn("WMI: diagnostics telemetry read failed.", ex);
        }

        result["gamingClassAvailable"] = false;
        result["batteryClassAvailable"] = false;

        _transport.ExecuteLocked(() =>
        {
            try
            {
                var gaming = _transport.ProbeGamingClass();
                result["gamingClassAvailable"] = gaming.Available;
                if (gaming.Available)
                {
                    result["gamingClassPath"] = gaming.ClassPath;
                    result["gamingMethods"] = gaming.Methods;
                    result["supportedProfiles"] = ReadSupportedProfiles();

                    var probes = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                    AddSensorProbe(probes, "cpuTemperature",
                        AcerWmiProtocol.CpuTemperature, AcerWmiProtocol.ByteMask);
                    AddSensorProbe(probes, "cpuFanRpm",
                        AcerWmiProtocol.CpuFanRpm, AcerWmiProtocol.WordMask);
                    AddSensorProbe(probes, "gpuTemperaturePrimary",
                        AcerWmiProtocol.GpuTemperaturePrimary, AcerWmiProtocol.ByteMask);
                    AddSensorProbe(probes, "gpuTemperatureFallbackA",
                        AcerWmiProtocol.GpuTemperatureFallbackA, AcerWmiProtocol.ByteMask);
                    AddSensorProbe(probes, "gpuTemperatureFallbackB",
                        AcerWmiProtocol.GpuTemperatureFallbackB, AcerWmiProtocol.ByteMask);
                    AddSensorProbe(probes, "gpuFanRpm",
                        AcerWmiProtocol.GpuFanRpm, AcerWmiProtocol.WordMask);
                    result["sensorProbes"] = probes;
                }
            }
            catch (Exception ex)
            {
                _transport.InvalidateGaming();
                errors.Add($"gamingClass: {ex.Message}");
                Logger.Warn("WMI: diagnostics gaming-class probe failed.", ex);
            }

            try
            {
                var battery = _transport.ProbeBatteryClass();
                result["batteryClassAvailable"] = battery.Available;
                if (battery.Available)
                {
                    result["batteryClassPath"] = battery.ClassPath;
                    result["batteryMethods"] = battery.Methods;
                }
            }
            catch (Exception ex)
            {
                _transport.InvalidateBattery();
                errors.Add($"batteryClass: {ex.Message}");
                Logger.Warn("WMI: diagnostics battery-class probe failed.", ex);
            }

            return true;
        });

        result["errors"] = errors;
        return result;
    }

    private Dictionary<string, object?>? ReadSupportedProfiles()
    {
        try
        {
            var rawValue = _transport.ReadGamingMethod(
                AcerWmiProtocol.GetGamingMiscSetting,
                AcerWmiProtocol.SupportedProfilesSetting,
                logFailure: false);
            if (rawValue is not { } raw) return null;

            var bitmap = (int)((raw >> 8) & 0xFF);
            return new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["raw"] = raw,
                ["bitmap"] = bitmap,
                ["turboBit"] = AcerWmiProtocol.TurboProfileBit,
                ["turboSupported"] = (bitmap & (1 << AcerWmiProtocol.TurboProfileBit)) != 0
            };
        }
        catch (Exception ex)
        {
            Logger.Warn("WMI: diagnostics supported-profile query failed.", ex);
            return null;
        }
    }

    private void AddSensorProbe(
        Dictionary<string, object?> probes,
        string name,
        uint address,
        ulong bitmask)
    {
        probes[$"{name}Value"] = ReadSensor(address, bitmask);
        probes[$"{name}Address"] = $"0x{address:X4}";
    }

    private int? ReadSensor(uint address, ulong bitmask) =>
        _transport.ReadGamingSensorRaw(address) is { } v ? (int)((v >> 8) & bitmask) : null;

    private bool InvokeFanSpeed(ulong deviceMask, int percent)
    {
        var payload = AcerWmiProtocol.FanSpeedPayload(deviceMask, percent);
        if (!_transport.InvokeGaming(AcerWmiProtocol.SetGamingFanSpeed, payload))
        {
            Logger.Warn($"WMI: failed to set fan speed for device {deviceMask} to {percent}%.");
            return false;
        }

        return true;
    }
}
