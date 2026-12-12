using System;
using System.Management;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using NHelper.Diagnostics;
using NHelper.Localization;

namespace NHelper.Managers;

public readonly record struct BatteryCalibrationState(
    bool Supported,
    bool IsRunning,
    string Detail);

public readonly record struct BatteryHealthStatus(
    bool Limit80Supported,
    bool Limit80Active,
    bool CalibrationSupported,
    bool CalibrationRunning,
    string Detail,
    bool ProbeSucceeded = true);

public readonly record struct CalibrationCompletionResult(
    bool Completed,
    bool Restored80Limit);

/// <summary>
/// Acer battery health &amp; calibration over root\wmi BatteryControl (function masks 1 and 2).
/// Reads live EC state for both the 80% charge limit (status[0]) and calibration (status[1]),
/// and temporarily disables the 80% charge limit + prevents sleep while calibration is active,
/// restoring both automatically when calibration completes or is cancelled.
/// </summary>
public static class BatteryCalibrationManager
{
    public const string PrevChargeLimitKey = "BatteryCalib_PrevChargeLimit";
    private const byte BatteryNumber = 1;
    private const byte FunctionQueryAll = 1;
    private const byte FunctionMaskChargeLimit = 1;
    private const byte FunctionMaskCalibration = 2;
    private const int MaxRestoreAttempts = 3;
    private static readonly object Gate = new();
    private static int _consecutiveStoppedReads;
    private static int _restoreFailureCount;
    private static bool _probeLogged;

    /// <summary>True while a calibration session started by N-Helper is tracked in registry.</summary>
    public static bool IsSessionTracked => SettingsManager.Get(PrevChargeLimitKey, -1) >= 0;

    public static Task<BatteryCalibrationState> GetStateAsync() => Task.Run(GetState);
    public static Task<BatteryHealthStatus> GetHealthStatusAsync() => Task.Run(GetHealthStatus);

    /// <summary>
    /// Parses uReturn from Acer BatteryControl WMI methods (UInt8Array on GetBatteryHealthControlStatus,
    /// UInt16 on SetBatteryHealthControl, or byte/uint on alternate firmware).
    /// </summary>
    internal static int ParseReturnCode(object? raw) => raw switch
    {
        null => 0,
        byte[] arr => arr.Length > 0 ? arr[0] : 0,
        byte b => b,
        ushort us => us,
        uint ui => unchecked((int)ui),
        int i => i,
        _ => Convert.ToInt32(raw)
    };

    /// <summary>
    /// Parses GetBatteryHealthControlStatus output for both functions:
    /// bit 0 (0x01) = 80% charge limit (status[0]), bit 1 (0x02) = calibration (status[1]).
    /// </summary>
    internal static BatteryHealthStatus ParseBatteryHealthStatus(object? rawReturn, object? rawList, object? rawStatus)
    {
        var ret = ParseReturnCode(rawReturn);
        if (ret != 0)
        {
            return new BatteryHealthStatus(false, false, false, false,
                Loc.IsRussian ? $"Прошивка вернула код {ret}." : $"Firmware returned status {ret}.",
                ProbeSucceeded: false);
        }

        byte functionList = 0;
        if (rawList is not null)
        {
            try { functionList = Convert.ToByte(rawList); }
            catch { functionList = 0; }
        }

        var status = rawStatus as byte[];
        var limitSupported = (functionList & FunctionMaskChargeLimit) != 0;
        var limitActive = limitSupported && status is { Length: > 0 } && status[0] != 0;
        var calibSupported = (functionList & FunctionMaskCalibration) != 0;
        var calibRunning = calibSupported && status is { Length: > 1 } && status[1] != 0;

        var detail = !calibSupported
            ? (Loc.IsRussian
                ? $"Калибровка не заявлена прошивкой (маска 0x{functionList:X2})."
                : $"Calibration not advertised by firmware (mask 0x{functionList:X2}).")
            : calibRunning
                ? (Loc.IsRussian ? "Идёт калибровка батареи." : "Battery calibration in progress.")
                : (Loc.IsRussian ? "Готово к запуску." : "Ready.");

        return new BatteryHealthStatus(limitSupported, limitActive, calibSupported, calibRunning, detail, ProbeSucceeded: true);
    }

    /// <summary>
    /// Parses GetBatteryHealthControlStatus output:
    /// uFunctionList bit 1 (0x02) advertises calibration support; uFunctionStatus[1] holds its active state.
    /// </summary>
    internal static BatteryCalibrationState ParseHealthControlStatus(object? rawReturn, object? rawList, object? rawStatus)
    {
        var full = ParseBatteryHealthStatus(rawReturn, rawList, rawStatus);
        return new BatteryCalibrationState(full.CalibrationSupported, full.CalibrationRunning, full.Detail);
    }

    /// <summary>
    /// Formats a human-readable live stage description during calibration using OS power telemetry.
    /// </summary>
    internal static string DescribeCalibrationProgress(
        bool running, int batteryPercent, bool isOnline, bool charging, bool discharging, double watts)
    {
        if (!running)
            return Loc.IsRussian ? "Готово к запуску." : "Ready.";

        var pct = Math.Clamp(batteryPercent, 0, 100);
        if (!isOnline)
        {
            return Loc.IsRussian
                ? $"Калибровка приостановлена — подключите блок питания ({pct}%)."
                : $"Calibration paused — reconnect AC power ({pct}%).";
        }

        if (discharging)
        {
            var rate = watts > 0.2 ? $" · -{watts:0.0} {(Loc.IsRussian ? "Вт" : "W")}" : "";
            return Loc.IsRussian
                ? $"Идёт калибровка: разряд батареи ({pct}%{rate})"
                : $"Calibrating: discharging battery ({pct}%{rate})";
        }

        if (charging)
        {
            var rate = watts > 0.2 ? $" · +{watts:0.0} {(Loc.IsRussian ? "Вт" : "W")}" : "";
            return Loc.IsRussian
                ? $"Идёт калибровка: заряд до 100% ({pct}%{rate})"
                : $"Calibrating: charging to 100% ({pct}%{rate})";
        }

        return Loc.IsRussian
            ? $"Идёт калибровка: удержание / завершение ({pct}%)"
            : $"Calibrating: stabilizing / finishing ({pct}%)";
    }

    public static string GetLiveProgressText(bool running)
    {
        if (!running)
            return Loc.IsRussian ? "Готово к запуску." : "Ready.";

        try
        {
            var ps = System.Windows.Forms.SystemInformation.PowerStatus;
            var pct = (int)Math.Round(ps.BatteryLifePercent * 100f);
            var online = ps.PowerLineStatus == System.Windows.Forms.PowerLineStatus.Online;
            var power = SystemInfoManager.GetBatteryPowerTelemetry();
            var watts = power.Discharging
                ? power.DischargeRateMw / 1000.0
                : power.Charging ? power.ChargeRateMw / 1000.0 : 0.0;
            return DescribeCalibrationProgress(running, pct, online, power.Charging, power.Discharging, watts);
        }
        catch
        {
            return Loc.IsRussian ? "Идёт калибровка батареи." : "Battery calibration in progress.";
        }
    }

    public static BatteryHealthStatus GetHealthStatus()
    {
        lock (Gate)
        {
            try
            {
                using var instance = GetBatteryControlInstance();
                if (instance is null)
                    return new BatteryHealthStatus(false, false, false, false,
                        Loc.IsRussian ? "WMI-класс BatteryControl недоступен." : "BatteryControl WMI unavailable.",
                        ProbeSucceeded: false);

                using var inParams = instance.GetMethodParameters("GetBatteryHealthControlStatus");
                inParams["uBatteryNo"] = BatteryNumber;
                inParams["uFunctionQuery"] = FunctionQueryAll;
                inParams["uReserved"] = new byte[] { 0, 0 }; // MOF MAX=2 (total 4-byte WMI input buffer)

                using var outParams = instance.InvokeMethod("GetBatteryHealthControlStatus", inParams, null);
                var rawReturn = outParams?.Properties["uReturn"]?.Value;
                var rawList = outParams?.Properties["uFunctionList"]?.Value;
                var rawStatus = outParams?.Properties["uFunctionStatus"]?.Value;

                var full = ParseBatteryHealthStatus(rawReturn, rawList, rawStatus);

                if (!_probeLogged && full.ProbeSucceeded)
                {
                    _probeLogged = true;
                    var statusArr = rawStatus as byte[] ?? Array.Empty<byte>();
                    Logger.Info($"Battery calibration: probe ok (ret={ParseReturnCode(rawReturn)}, " +
                                $"list=0x{ParseReturnCode(rawList):X2}, " +
                                $"status=[{string.Join(",", statusArr)}], limit80={full.Limit80Active}, " +
                                $"supported={full.CalibrationSupported}, running={full.CalibrationRunning}).");
                }

                return full;
            }
            catch (Exception ex)
            {
                Logger.Warn("Battery calibration: status probe failed.", ex);
                return new BatteryHealthStatus(false, false, false, false, ex.Message, ProbeSucceeded: false);
            }
        }
    }

    public static BatteryCalibrationState GetState()
    {
        var full = GetHealthStatus();
        return new BatteryCalibrationState(full.CalibrationSupported, full.CalibrationRunning, full.Detail);
    }

    /// <summary>
    /// Pure confirmation logic for background completion: ignores failed WMI probes and requires
    /// two consecutive confirmed stopped reads so a single transient glitch never prematurely
    /// re-enables the 80% charge limit mid-calibration.
    /// </summary>
    internal static bool ShouldCompleteSession(BatteryHealthStatus status, ref int consecutiveStoppedReads)
    {
        if (!status.ProbeSucceeded || !status.CalibrationSupported)
            return false;

        if (status.CalibrationRunning)
        {
            consecutiveStoppedReads = 0;
            return false;
        }

        return ++consecutiveStoppedReads >= 2;
    }

    /// <summary>
    /// Called periodically by the tray while a calibration session is tracked via PrevChargeLimitKey.
    /// When the EC confirms calibration has finished (2 consecutive reads), restores the 80% limit.
    /// Sleep prevention (SetThreadExecutionState) is managed on the tray's persistent UI thread.
    /// </summary>
    public static CalibrationCompletionResult CheckBackgroundCompletion()
    {
        lock (Gate)
        {
            var prev = SettingsManager.Get(PrevChargeLimitKey, -1);
            if (prev < 0)
            {
                _consecutiveStoppedReads = 0;
                _restoreFailureCount = 0;
                return new CalibrationCompletionResult(false, false);
            }

            var status = GetHealthStatus();
            if (!ShouldCompleteSession(status, ref _consecutiveStoppedReads))
                return new CalibrationCompletionResult(false, false);

            var restored80 = RestoreSavedChargeLimit();
            if (prev == 1 && !restored80)
            {
                _restoreFailureCount++;
                if (_restoreFailureCount < MaxRestoreAttempts)
                {
                    // Retry on the next 60 s poll without spamming completion toasts yet.
                    _consecutiveStoppedReads = 1;
                    Logger.Warn($"Battery calibration: retry {_restoreFailureCount}/{MaxRestoreAttempts} pending for 80% charge limit restore.");
                    return new CalibrationCompletionResult(false, false);
                }

                // Exhausted retries: preserve ChargeLimit=1 preference for the next AC/DC or boot
                // re-assert and end calibration tracking so KeepAwake releases cleanly.
                SettingsManager.Save("ChargeLimit", 1);
                SettingsManager.Delete(PrevChargeLimitKey);
                Logger.Warn($"Battery calibration: EC refused restoring 80% charge limit after {MaxRestoreAttempts} attempts; keeping ChargeLimit=1 preference and finishing session.");
            }

            _consecutiveStoppedReads = 0;
            _restoreFailureCount = 0;
            Logger.Info($"Battery calibration: background watcher detected completion (restored80={restored80}).");
            return new CalibrationCompletionResult(true, restored80);
        }
    }

    public static Task<(bool Ok, string Message)> StartAsync() => Task.Run(Start);
    public static Task<(bool Ok, string Message)> StopAsync() => Task.Run(Stop);

    private static (bool Ok, string Message) Start()
    {
        lock (Gate)
        {
            var savedPrev = false;
            var hadChargeLimit = false;
            try
            {
                var isOnline = System.Windows.Forms.SystemInformation.PowerStatus.PowerLineStatus ==
                               System.Windows.Forms.PowerLineStatus.Online;
                if (!isOnline)
                    return (false, Loc.IsRussian
                        ? "Подключите блок питания перед запуском калибровки батареи."
                        : "Connect the AC power adapter before starting battery calibration.");

                // Save and pause 80% charge limit so calibration can charge to 100%.
                hadChargeLimit = SettingsManager.Get("ChargeLimit", 0) == 1;
                if (hadChargeLimit)
                {
                    var disabled = AcerWmiManager.SetChargeLimitAsync(false).GetAwaiter().GetResult();
                    if (!disabled)
                    {
                        return (false, Loc.IsRussian
                            ? "Не удалось временно снять лимит заряда 80% перед запуском калибровки."
                            : "Could not temporarily disable the 80% charge limit before starting calibration.");
                    }
                }

                SettingsManager.Save(PrevChargeLimitKey, hadChargeLimit ? 1 : 0);
                savedPrev = true;

                if (!WriteCalibrationFlag(true, out var err))
                {
                    if (!RestoreSavedChargeLimit())
                    {
                        if (hadChargeLimit) SettingsManager.Save("ChargeLimit", 1);
                        SettingsManager.Delete(PrevChargeLimitKey);
                    }
                    return (false, err);
                }

                _consecutiveStoppedReads = 0;
                _restoreFailureCount = 0;
                Logger.Info("Battery calibration: started.");
                return (true, Loc.IsRussian
                    ? "Калибровка батареи запущена. Не отключайте зарядное устройство."
                    : "Battery calibration started. Keep AC adapter plugged in.");
            }
            catch (Exception ex)
            {
                if (savedPrev)
                {
                    try
                    {
                        if (!RestoreSavedChargeLimit())
                        {
                            if (hadChargeLimit) SettingsManager.Save("ChargeLimit", 1);
                            SettingsManager.Delete(PrevChargeLimitKey);
                        }
                    }
                    catch
                    {
                        if (hadChargeLimit) SettingsManager.Save("ChargeLimit", 1);
                        SettingsManager.Delete(PrevChargeLimitKey);
                    }
                }
                Logger.Warn("Battery calibration: start failed.", ex);
                return (false, ex.Message);
            }
        }
    }

    private static (bool Ok, string Message) Stop()
    {
        lock (Gate)
        {
            try
            {
                var ok = WriteCalibrationFlag(false, out var err);
                var confirmedStopped = ok || GetHealthStatus() is { ProbeSucceeded: true, CalibrationRunning: false };
                if (confirmedStopped)
                {
                    _consecutiveStoppedReads = 0;
                    _restoreFailureCount = 0;
                    if (!RestoreSavedChargeLimit())
                    {
                        if (SettingsManager.Get(PrevChargeLimitKey, -1) == 1)
                            SettingsManager.Save("ChargeLimit", 1);
                        SettingsManager.Delete(PrevChargeLimitKey);
                    }
                }

                Logger.Info($"Battery calibration: stopped (ok={ok}, confirmedStopped={confirmedStopped}).");
                return ok
                    ? (true, Loc.IsRussian ? "Калибровка батареи остановлена." : "Battery calibration stopped.")
                    : (false, err);
            }
            catch (Exception ex)
            {
                Logger.Warn("Battery calibration: stop failed.", ex);
                return (false, ex.Message);
            }
        }
    }

    private static bool WriteCalibrationFlag(bool enable, out string error)
    {
        error = string.Empty;
        using var instance = GetBatteryControlInstance();
        if (instance is null)
        {
            error = Loc.IsRussian ? "WMI-объект BatteryControl недоступен." : "BatteryControl WMI instance unavailable.";
            return false;
        }

        using var inParams = instance.GetMethodParameters("SetBatteryHealthControl");
        inParams["uBatteryNo"] = BatteryNumber;
        inParams["uFunctionMask"] = FunctionMaskCalibration;
        inParams["uFunctionStatus"] = enable ? (byte)1 : (byte)0;
        inParams["uReservedIn"] = new byte[] { 0, 0, 0, 0, 0 };

        using var outParams = instance.InvokeMethod("SetBatteryHealthControl", inParams, null);
        var ret = ParseReturnCode(outParams?.Properties["uReturn"]?.Value);
        if (ret != 0)
        {
            error = Loc.IsRussian
                ? $"Прошивка отклонила изменение калибровки (код {ret})."
                : $"Firmware rejected calibration change (status {ret}).";
            return false;
        }

        return true;
    }

    private static bool RestoreSavedChargeLimit()
    {
        var prev = SettingsManager.Get(PrevChargeLimitKey, -1);
        if (prev < 0) return false;

        if (prev == 1)
        {
            try
            {
                var restored = AcerWmiManager.SetChargeLimitAsync(true).GetAwaiter().GetResult();
                if (!restored)
                {
                    Logger.Warn("Battery calibration: EC rejected restoring 80% charge limit; keeping saved preference.");
                    return false;
                }

                SettingsManager.Save("ChargeLimit", 1);
                SettingsManager.Delete(PrevChargeLimitKey);
                Logger.Info("Battery calibration: restored 80% charge limit.");
                return true;
            }
            catch (Exception ex)
            {
                Logger.Warn("Battery calibration: failed restoring 80% charge limit.", ex);
                return false;
            }
        }

        SettingsManager.Delete(PrevChargeLimitKey);
        return false;
    }

    private static ManagementObject? GetBatteryControlInstance()
    {
        using var searcher = new ManagementObjectSearcher(@"root\wmi", "SELECT * FROM BatteryControl");
        using var results = searcher.Get();
        foreach (ManagementObject obj in results)
            return obj;
        return null;
    }
}
