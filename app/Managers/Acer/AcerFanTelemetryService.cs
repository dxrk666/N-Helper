using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using NHelper.Diagnostics;
using NHelper.Enums;
using NHelper.Helpers;

namespace NHelper.Managers.Acer;

internal sealed class AcerFanTelemetryService
{
    private readonly IAcerWmiTransport _transport;
    private readonly Func<bool> _isTurboSupported;
    private bool _telemetryFailureLogged;

    public AcerFanTelemetryService(
        IAcerWmiTransport transport,
        Func<bool>? isTurboSupported = null)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _isTurboSupported = isTurboSupported ?? (() => false);
    }

    public Task<bool> SetFansAsync(FanProfile profile)
    {
        return Task.Run(() =>
        {
            return _transport.ExecuteLocked(() =>
            {
                switch (profile)
                {
                    case FanProfile.Auto:
                        return _transport.InvokeGaming(AcerWmiProtocol.SetGamingFanBehavior, AcerWmiProtocol.FanBehaviorAuto);

                    case FanProfile.Max:
                        return _transport.InvokeGaming(AcerWmiProtocol.SetGamingFanBehavior, AcerWmiProtocol.FanBehaviorMax);

                    default:
                        // Legacy Quiet/Medium values act as a fixed custom percentage.
                        var speed = FanSafety.Clamp((int)profile);
                        var behavior = _transport.InvokeGaming(AcerWmiProtocol.SetGamingFanBehavior, AcerWmiProtocol.FanBehaviorCustom);
                        var cpu = InvokeFanSpeed(AcerWmiProtocol.CpuFanDevice, speed);
                        var gpuA = InvokeFanSpeed(AcerWmiProtocol.GpuFanDeviceA, speed);
                        var gpuB = InvokeFanSpeed(AcerWmiProtocol.GpuFanDeviceB, speed);
                        return behavior && cpu && gpuA && gpuB;
                }
            });
        });
    }

    public Task<bool> SetCustomFansAsync(int cpuSpeed, int gpuSpeed)
    {
        // Clamp at the hardware boundary as well as in the UI so a stale registry value
        // or curve cannot request 0% or an out-of-range speed.
        cpuSpeed = FanSafety.Clamp(cpuSpeed);
        gpuSpeed = FanSafety.Clamp(gpuSpeed);

        return Task.Run(() =>
        {
            return _transport.ExecuteLocked(() =>
            {
                var behavior = _transport.InvokeGaming(AcerWmiProtocol.SetGamingFanBehavior, AcerWmiProtocol.FanBehaviorCustom);
                var cpu = InvokeFanSpeed(AcerWmiProtocol.CpuFanDevice, cpuSpeed);
                var gpuA = InvokeFanSpeed(AcerWmiProtocol.GpuFanDeviceA, gpuSpeed);
                var gpuB = InvokeFanSpeed(AcerWmiProtocol.GpuFanDeviceB, gpuSpeed);
                return behavior && cpu && gpuA && gpuB;
            });
        });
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
