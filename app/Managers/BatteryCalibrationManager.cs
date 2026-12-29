using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NHelper.Diagnostics;
using NHelper.Engine;
using NHelper.Localization;
using NHelper.Simulation;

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

public readonly record struct CalibrationStopResult(
    bool Ok,
    bool ConfirmedStopped,
    bool Restored80Limit,
    string Message);

/// <summary>
/// Acer battery health &amp; calibration over root\wmi BatteryControl (function masks 1 and 2)
/// routed through the shared MTA <see cref="AcerWmiManager"/> transport.
/// Reads live EC state for both the 80% charge limit (status[0]) and calibration (status[1]),
/// temporarily pauses the 80% charge limit and protects critical battery / sleep power-scheme
/// settings while calibration runs, and restores both automatically when calibration completes,
/// is cancelled, AC power is unplugged, or on startup crash-recovery.
/// </summary>
public static class BatteryCalibrationManager
{
    public const string PrevChargeLimitKey = "BatteryCalib_PrevChargeLimit";
    public const string PowerBackupPrefix = "BatteryCalib_PowerBackup_";

    private const byte FunctionMaskChargeLimit = 1;
    private const byte FunctionMaskCalibration = 2;
    private const int MaxRestoreAttempts = 3;

    // Windows Power Scheme GUIDs temporarily overridden during deep-discharge battery calibration
    // so Windows does not force hibernate/shutdown at ~5% charge or idle sleep mid-calibration.
    internal static readonly Guid BatterySubgroupGuid = new("e73a048d-bf27-4f12-9731-8b2076e8891f");
    internal static readonly Guid BatActionCritGuid = new("637ea02f-bbcb-4015-8e2c-a1c7b9c0b546");
    internal static readonly Guid BatLevelCritGuid = new("9a66d8d7-4ff7-4ef9-b5a2-5a326ca2a469");
    internal static readonly Guid BatLevelReserveGuid = new("f3c5027d-cd16-4930-aa6b-90db844a8f00");

    internal static readonly Guid SleepSubgroupGuid = new("238c9fa8-0aad-41ed-83f4-97be242c8f20");
    internal static readonly Guid HibernateIdleGuid = new("9d7815a6-7ee4-497e-8888-515a05f02364");
    internal static readonly Guid StandbyIdleGuid = new("29f6c1db-86da-48c5-9fdb-f2b67b1f44da");

    private readonly record struct CalibrationPowerSetting(
        string Name,
        Guid SubGroup,
        Guid Setting,
        uint CalibrationValue);

    private static readonly CalibrationPowerSetting[] CalibrationPowerSettings =
    {
        new("BATACTIONCRIT", BatterySubgroupGuid, BatActionCritGuid, 0u),
        new("BATLEVELCRIT", BatterySubgroupGuid, BatLevelCritGuid, 1u),
        new("BATLEVELRESERVE", BatterySubgroupGuid, BatLevelReserveGuid, 1u),
        new("HIBERNATEIDLE", SleepSubgroupGuid, HibernateIdleGuid, 0u),
        new("STANDBYIDLE", SleepSubgroupGuid, StandbyIdleGuid, 0u)
    };

    private static readonly Dictionary<string, CalibrationPowerSetting> CalibrationPowerSettingsByName =
        CalibrationPowerSettings.ToDictionary(s => s.Name, StringComparer.OrdinalIgnoreCase);

    private static readonly Regex PowerBackupKeyRegex = new(
        @"^" + Regex.Escape(PowerBackupPrefix) + @"(?<guid>[0-9a-fA-F-]{36})_(?<side>AC|DC)_(?<name>[A-Z0-9]+)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    internal sealed record TestOverrides(
        Func<BatteryHealthStatus?>? HealthProbe = null,
        Func<bool, Task<bool>>? SetChargeLimitAsync = null,
        Func<bool, Task<bool>>? SetCalibrationAsync = null,
        Func<bool>? IsAcOnline = null,
        CpuPowerManager.IPowerSchemeBackend? PowerSchemeBackend = null,
        CpuPowerManager.IPowerBackupStore? PowerBackupStore = null);

    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static volatile TestOverrides? _testOverrides;
    private static int _consecutiveStoppedReads;
    private static int _restoreFailureCount;
    private static bool _probeLogged;

    /// <summary>True while a calibration session started by N-Helper is tracked in registry.</summary>
    public static bool IsSessionTracked => SettingsManager.Get(PrevChargeLimitKey, -1) >= 0;

    /// <summary>True while calibration power-scheme backup values remain pending restore.</summary>
    public static bool HasPendingPowerBackups => HasPowerBackups(ResolvePowerBackupStore());

    internal static bool HasTestOverrides => _testOverrides != null;

    internal static IDisposable UseTestOverrides(TestOverrides overrides)
    {
        ArgumentNullException.ThrowIfNull(overrides);
        var previous = _testOverrides;
        _testOverrides = overrides;
        _consecutiveStoppedReads = 0;
        _restoreFailureCount = 0;
        return new TestOverridesScope(previous);
    }

    private sealed class TestOverridesScope : IDisposable
    {
        private readonly TestOverrides? _previous;
        private int _disposed;

        public TestOverridesScope(TestOverrides? previous) => _previous = previous;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            _testOverrides = _previous;
            _consecutiveStoppedReads = 0;
            _restoreFailureCount = 0;
        }
    }

    public static async Task<BatteryCalibrationState> GetStateAsync()
    {
        var full = await GetHealthStatusAsync().ConfigureAwait(false);
        return new BatteryCalibrationState(full.CalibrationSupported, full.CalibrationRunning, full.Detail);
    }

    public static async Task<BatteryHealthStatus> GetHealthStatusAsync()
    {
        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            return await Task.Run(GetHealthStatusCore).ConfigureAwait(false);
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>
    /// Parses uReturn from Acer BatteryControl WMI methods (UInt8Array little-endian uint16 on
    /// GetBatteryHealthControlStatus, UInt16 on SetBatteryHealthControl, or byte/uint on alternate firmware).
    /// </summary>
    internal static int ParseReturnCode(object? raw) => raw switch
    {
        null => 0,
        byte[] arr => arr.Length >= 2 ? (arr[0] | (arr[1] << 8)) : (arr.Length == 1 ? arr[0] : 0),
        byte b => b,
        ushort us => us,
        uint ui => unchecked((int)ui),
        int i => i,
        _ => Convert.ToInt32(raw)
    };

    /// <summary>
    /// Parses GetBatteryHealthControlStatus output for both functions:
    /// bit 0 (0x01) = 80% charge limit (status[0] == 1), bit 1 (0x02) = calibration (status[1] == 1).
    /// Rejects non-zero uReturn, missing uFunctionList, and uFunctionList == 0xFF.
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

        if (rawList is null)
        {
            return new BatteryHealthStatus(false, false, false, false,
                Loc.IsRussian ? "Прошивка не вернула маску функций батареи." : "Firmware did not return a battery function mask.",
                ProbeSucceeded: false);
        }

        byte functionList;
        try
        {
            functionList = Convert.ToByte(rawList);
        }
        catch
        {
            return new BatteryHealthStatus(false, false, false, false,
                Loc.IsRussian ? "Прошивка вернула некорректную маску функций батареи." : "Firmware returned an invalid battery function mask.",
                ProbeSucceeded: false);
        }

        if (functionList == 0xFF)
        {
            return new BatteryHealthStatus(false, false, false, false,
                Loc.IsRussian
                    ? "Прошивка вернула неподдерживаемую маску батареи (0xFF)."
                    : "Firmware returned an unsupported battery function mask (0xFF).",
                ProbeSucceeded: false);
        }

        var status = rawStatus as byte[];
        var limitSupported = (functionList & FunctionMaskChargeLimit) != 0;
        var limitActive = limitSupported && status is { Length: > 0 } && status[0] == 1;
        var calibSupported = (functionList & FunctionMaskCalibration) != 0;
        var calibRunning = calibSupported && status is { Length: > 1 } && status[1] == 1;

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
    /// uFunctionList bit 1 (0x02) advertises calibration support; uFunctionStatus[1] == 1 holds its active state.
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
            int pct;
            bool online;
            bool charging;
            var power = SystemInfoManager.GetBatteryPowerTelemetry();
            if (SimulationRuntime.ActiveBackend is { } sim)
            {
                pct = sim.BatteryPercent;
                online = sim.IsAcOnline;
                charging = sim.IsAcOnline && sim.BatteryPercent < 100;
            }
            else
            {
                var ps = System.Windows.Forms.SystemInformation.PowerStatus;
                pct = (int)Math.Round(ps.BatteryLifePercent * 100f);
                online = ps.PowerLineStatus == System.Windows.Forms.PowerLineStatus.Online;
                charging = power.Charging;
            }

            var watts = power.Discharging
                ? power.DischargeRateMw / 1000.0
                : charging ? power.ChargeRateMw / 1000.0 : 0.0;
            return DescribeCalibrationProgress(running, pct, online, charging, power.Discharging, watts);
        }
        catch
        {
            return Loc.IsRussian ? "Идёт калибровка батареи." : "Battery calibration in progress.";
        }
    }

    public static BatteryHealthStatus GetHealthStatus()
    {
        Gate.Wait();
        try
        {
            return GetHealthStatusCore();
        }
        finally
        {
            Gate.Release();
        }
    }

    public static BatteryCalibrationState GetState()
    {
        var full = GetHealthStatus();
        return new BatteryCalibrationState(full.CalibrationSupported, full.CalibrationRunning, full.Detail);
    }

    private static BatteryHealthStatus GetHealthStatusCore()
    {
        try
        {
            var probe = _testOverrides?.HealthProbe ?? AcerWmiManager.GetBatteryHealthControlStatus;
            var result = probe();
            if (result is not { } full)
            {
                return new BatteryHealthStatus(false, false, false, false,
                    Loc.IsRussian ? "WMI-класс BatteryControl недоступен." : "BatteryControl WMI unavailable.",
                    ProbeSucceeded: false);
            }

            if (!_probeLogged && full.ProbeSucceeded)
            {
                _probeLogged = true;
                Logger.Info($"Battery calibration: probe ok (limit80Supported={full.Limit80Supported}, " +
                            $"limit80Active={full.Limit80Active}, supported={full.CalibrationSupported}, " +
                            $"running={full.CalibrationRunning}).");
            }

            return full;
        }
        catch (Exception ex)
        {
            Logger.Warn("Battery calibration: status probe failed.", ex);
            return new BatteryHealthStatus(false, false, false, false, ex.Message, ProbeSucceeded: false);
        }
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
    /// Called periodically while a calibration session is tracked via <see cref="PrevChargeLimitKey"/>.
    /// Reuses an already-read <see cref="BatteryHealthStatus"/> when supplied (avoiding duplicate WMI
    /// calls in telemetry polling) and restores power-scheme protection + 80% limit after two
    /// consecutive confirmed stopped reads.
    /// </summary>
    public static async Task<CalibrationCompletionResult> CheckBackgroundCompletionAsync(
        BatteryHealthStatus? preReadStatus = null)
    {
        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var prev = SettingsManager.Get(PrevChargeLimitKey, -1);
            var hasPowerBackups = HasPowerBackups(ResolvePowerBackupStore());
            if (prev < 0 && !hasPowerBackups)
            {
                _consecutiveStoppedReads = 0;
                _restoreFailureCount = 0;
                return new CalibrationCompletionResult(false, false);
            }

            if (prev < 0 && hasPowerBackups)
            {
                _consecutiveStoppedReads = 0;
                _restoreFailureCount = 0;
                var pendingStatus = preReadStatus ?? await Task.Run(GetHealthStatusCore).ConfigureAwait(false);
                if ((pendingStatus.ProbeSucceeded && !pendingStatus.CalibrationRunning) ||
                    (!pendingStatus.ProbeSucceeded && !IsAcOnline()))
                {
                    await Task.Run(() => RestoreCalibrationPowerSchemeLocked()).ConfigureAwait(false);
                }

                return new CalibrationCompletionResult(false, false);
            }

            var status = preReadStatus ?? await Task.Run(GetHealthStatusCore).ConfigureAwait(false);
            if (!ShouldCompleteSession(status, ref _consecutiveStoppedReads))
                return new CalibrationCompletionResult(false, false);

            // Restore power-scheme protection immediately once EC confirms calibration stopped.
            await Task.Run(() => RestoreCalibrationPowerSchemeLocked()).ConfigureAwait(false);

            var restored80 = await RestoreSavedChargeLimitLockedAsync().ConfigureAwait(false);
            if (prev == 1 && !restored80)
            {
                _restoreFailureCount++;
                if (_restoreFailureCount < MaxRestoreAttempts)
                {
                    _consecutiveStoppedReads = 1;
                    Logger.Warn($"Battery calibration: retry {_restoreFailureCount}/{MaxRestoreAttempts} pending for 80% charge limit restore.");
                    return new CalibrationCompletionResult(false, false);
                }

                // Exhausted retries: preserve BatteryLimit80=1 preference for the next resume/boot
                // re-assert and end calibration tracking so KeepAwake releases cleanly.
                SettingsManager.Save(NHelperEngine.BatteryLimit80Key, 1);
                SettingsManager.Delete(PrevChargeLimitKey);
                Logger.Warn($"Battery calibration: EC refused restoring 80% charge limit after {MaxRestoreAttempts} attempts; keeping {NHelperEngine.BatteryLimit80Key}=1 preference and finishing session.");
            }

            _consecutiveStoppedReads = 0;
            _restoreFailureCount = 0;
            Logger.Info($"Battery calibration: background watcher detected completion (restored80={restored80}).");
            return new CalibrationCompletionResult(true, restored80);
        }
        finally
        {
            Gate.Release();
        }
    }

    public static async Task<(bool Ok, string Message)> StartAsync()
    {
        await Gate.WaitAsync().ConfigureAwait(false);
        var savedPrev = false;
        var hadChargeLimit = false;
        var powerSchemeApplied = false;
        try
        {
            if (!IsAcOnline())
            {
                return (false, Loc.IsRussian
                    ? "Подключите блок питания перед запуском калибровки батареи."
                    : "Connect the AC power adapter before starting battery calibration.");
            }

            // Check BOTH the saved registry setting ("BatteryLimit80") AND live EC status.
            var savedLimit80 = SettingsManager.Get(NHelperEngine.BatteryLimit80Key, 0) == 1;
            var liveStatus = await Task.Run(GetHealthStatusCore).ConfigureAwait(false);
            var liveLimit80 = liveStatus is { ProbeSucceeded: true, Limit80Active: true };
            hadChargeLimit = savedLimit80 || liveLimit80;

            if (hadChargeLimit)
            {
                var disabled = await SetChargeLimitHardwareAsync(false).ConfigureAwait(false);
                if (!disabled)
                {
                    return (false, Loc.IsRussian
                        ? "Не удалось временно снять лимит заряда 80% перед запуском калибровки."
                        : "Could not temporarily disable the 80% charge limit before starting calibration.");
                }
            }

            SettingsManager.Save(PrevChargeLimitKey, hadChargeLimit ? 1 : 0);
            savedPrev = true;

            var started = await SetCalibrationHardwareAsync(true).ConfigureAwait(false);
            if (!started)
            {
                if (!await RestoreSavedChargeLimitLockedAsync().ConfigureAwait(false))
                {
                    if (hadChargeLimit) SettingsManager.Save(NHelperEngine.BatteryLimit80Key, 1);
                    SettingsManager.Delete(PrevChargeLimitKey);
                }

                return (false, Loc.IsRussian
                    ? "Прошивка отклонила запуск калибровки батареи."
                    : "Firmware rejected starting battery calibration.");
            }

            await Task.Run(ApplyCalibrationPowerSchemeLocked).ConfigureAwait(false);
            powerSchemeApplied = true;

            _consecutiveStoppedReads = 0;
            _restoreFailureCount = 0;
            Logger.Info($"Battery calibration: started (hadChargeLimit={hadChargeLimit}, saved={savedLimit80}, live={liveLimit80}).");
            return (true, Loc.IsRussian
                ? "Калибровка батареи запущена. Не отключайте зарядное устройство."
                : "Battery calibration started. Keep AC adapter plugged in.");
        }
        catch (Exception ex)
        {
            if (powerSchemeApplied)
            {
                try { await Task.Run(() => RestoreCalibrationPowerSchemeLocked()).ConfigureAwait(false); }
                catch (Exception restoreEx) { Logger.Warn("Battery calibration: power scheme rollback failed.", restoreEx); }
            }

            if (savedPrev)
            {
                try
                {
                    if (!await RestoreSavedChargeLimitLockedAsync().ConfigureAwait(false))
                    {
                        if (hadChargeLimit) SettingsManager.Save(NHelperEngine.BatteryLimit80Key, 1);
                        SettingsManager.Delete(PrevChargeLimitKey);
                    }
                }
                catch
                {
                    if (hadChargeLimit) SettingsManager.Save(NHelperEngine.BatteryLimit80Key, 1);
                    SettingsManager.Delete(PrevChargeLimitKey);
                }
            }

            Logger.Warn("Battery calibration: start failed.", ex);
            return (false, ex.Message);
        }
        finally
        {
            Gate.Release();
        }
    }

    public static async Task<(bool Ok, string Message)> StopAsync()
    {
        var res = await StopDetailedAsync().ConfigureAwait(false);
        return (res.Ok, res.Message);
    }

    public static async Task<CalibrationStopResult> StopDetailedAsync()
    {
        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            bool ok = await SetCalibrationHardwareAsync(false).ConfigureAwait(false);

            // Unconditionally restore Windows power-scheme protection on manual cancel, even if
            // BIOS returns an error on SetBatteryHealthControl(1, 2, 0).
            await Task.Run(() => RestoreCalibrationPowerSchemeLocked()).ConfigureAwait(false);

            bool confirmedStopped = ok || await Task.Run(GetHealthStatusCore).ConfigureAwait(false) is { ProbeSucceeded: true, CalibrationRunning: false };
            bool restored80 = false;
            if (confirmedStopped)
            {
                _consecutiveStoppedReads = 0;
                _restoreFailureCount = 0;
                restored80 = await RestoreSavedChargeLimitLockedAsync().ConfigureAwait(false);
                if (!restored80)
                {
                    if (SettingsManager.Get(PrevChargeLimitKey, -1) == 1)
                        SettingsManager.Save(NHelperEngine.BatteryLimit80Key, 1);
                    SettingsManager.Delete(PrevChargeLimitKey);
                }
            }

            Logger.Info($"Battery calibration: stopped (ok={ok}, confirmedStopped={confirmedStopped}, restored80={restored80}).");
            string stoppedMsg = Loc.IsRussian ? "Калибровка батареи остановлена." : "Battery calibration stopped.";
            string rejectedMsg = Loc.IsRussian
                ? "Прошивка отклонила остановку калибровки батареи."
                : "Firmware rejected stopping battery calibration.";
            return new CalibrationStopResult(
                Ok: ok,
                ConfirmedStopped: confirmedStopped,
                Restored80Limit: restored80,
                Message: confirmedStopped ? stoppedMsg : rejectedMsg);
        }
        catch (Exception ex)
        {
            try { await Task.Run(() => RestoreCalibrationPowerSchemeLocked()).ConfigureAwait(false); }
            catch (Exception restoreEx) { Logger.Warn("Battery calibration: power scheme restore failed during stop error.", restoreEx); }

            Logger.Warn("Battery calibration: stop failed.", ex);
            return new CalibrationStopResult(
                Ok: false,
                ConfirmedStopped: false,
                Restored80Limit: false,
                Message: ex.Message);
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>
    /// Immediately ends calibration tracking when AC power is unplugged mid-calibration:
    /// restores power-scheme protection, restores the 80% charge limit (or preserves preference),
    /// and clears <see cref="PrevChargeLimitKey"/>.
    /// </summary>
    public static async Task<CalibrationCompletionResult> HandleAcUnpluggedAsync()
    {
        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await Task.Run(() => RestoreCalibrationPowerSchemeLocked()).ConfigureAwait(false);
            _consecutiveStoppedReads = 0;
            _restoreFailureCount = 0;

            var prev = SettingsManager.Get(PrevChargeLimitKey, -1);
            if (prev < 0)
            {
                Logger.Info("Battery calibration: AC unplugged while calibration active (no saved 80% limit tracked).");
                return new CalibrationCompletionResult(true, false);
            }

            var restored80 = await RestoreSavedChargeLimitLockedAsync().ConfigureAwait(false);
            if (prev == 1 && !restored80)
            {
                SettingsManager.Save(NHelperEngine.BatteryLimit80Key, 1);
                SettingsManager.Delete(PrevChargeLimitKey);
            }

            Logger.Info($"Battery calibration: AC unplugged; ended calibration session (restored80={restored80}).");
            return new CalibrationCompletionResult(true, restored80);
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>
    /// Handles firmware push notification <c>APGeEvent 0x0B</c> (<paramref name="behavior"/>:
    /// 0 = completed, 1 = stopped/aborted).
    /// </summary>
    public static async Task<CalibrationCompletionResult> HandleFirmwareCalibrationEventAsync(byte behavior)
    {
        if (behavior > 1)
            return new CalibrationCompletionResult(false, false);

        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await Task.Run(() => RestoreCalibrationPowerSchemeLocked()).ConfigureAwait(false);
            _consecutiveStoppedReads = 0;
            _restoreFailureCount = 0;

            var prev = SettingsManager.Get(PrevChargeLimitKey, -1);
            if (prev < 0)
            {
                Logger.Info($"Battery calibration: firmware event 0x0B (behavior={behavior}) received with no tracked session.");
                return new CalibrationCompletionResult(true, false);
            }

            var restored80 = await RestoreSavedChargeLimitLockedAsync().ConfigureAwait(false);
            if (prev == 1 && !restored80)
            {
                SettingsManager.Save(NHelperEngine.BatteryLimit80Key, 1);
                SettingsManager.Delete(PrevChargeLimitKey);
            }

            Logger.Info($"Battery calibration: firmware event 0x0B (behavior={behavior}) completed session (restored80={restored80}).");
            return new CalibrationCompletionResult(true, restored80);
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>
    /// Startup crash-recovery: if power-scheme backup keys or <see cref="PrevChargeLimitKey"/>
    /// remain from an interrupted session and the EC confirms calibration is no longer running,
    /// restores the original power-scheme settings and cleans up stale tracking state.
    /// </summary>
    public static async Task<CalibrationCompletionResult> RecoverPowerSchemeIfIdleAsync(
        BatteryHealthStatus? preReadStatus = null)
    {
        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var store = ResolvePowerBackupStore();
            var hasPowerBackups = HasPowerBackups(store);
            var prev = SettingsManager.Get(PrevChargeLimitKey, -1);
            if (!hasPowerBackups && prev < 0)
                return new CalibrationCompletionResult(false, false);

            var status = preReadStatus ?? await Task.Run(GetHealthStatusCore).ConfigureAwait(false);
            bool dcFallback = !status.ProbeSucceeded && !IsAcOnline();
            if (!(status.ProbeSucceeded && !status.CalibrationRunning) && !dcFallback)
                return new CalibrationCompletionResult(false, false);

            if (dcFallback)
            {
                Logger.Warn(
                    "Battery calibration: WMI health probe unavailable while on DC battery; " +
                    "running DC fallback crash-recovery to restore power-scheme settings.");
            }

            await Task.Run(() => RestoreCalibrationPowerSchemeLocked()).ConfigureAwait(false);
            _consecutiveStoppedReads = 0;
            _restoreFailureCount = 0;

            var restored80 = false;
            if (prev >= 0)
            {
                restored80 = await RestoreSavedChargeLimitLockedAsync().ConfigureAwait(false);
                if (prev == 1 && !restored80)
                {
                    SettingsManager.Save(NHelperEngine.BatteryLimit80Key, 1);
                    SettingsManager.Delete(PrevChargeLimitKey);
                }
            }

            Logger.Info($"Battery calibration: crash-recovery restored idle state (hadPowerBackups={hasPowerBackups}, prevLimit={prev}, restored80={restored80}, dcFallback={dcFallback}).");
            return new CalibrationCompletionResult(true, restored80);
        }
        finally
        {
            Gate.Release();
        }
    }

    private static bool IsAcOnline()
    {
        if (_testOverrides?.IsAcOnline is { } overrideOnline)
            return overrideOnline();

        if (SimulationRuntime.ActiveBackend is { } sim)
            return sim.IsAcOnline;

        return System.Windows.Forms.SystemInformation.PowerStatus.PowerLineStatus ==
               System.Windows.Forms.PowerLineStatus.Online;
    }

    private static Task<bool> SetChargeLimitHardwareAsync(bool enable) =>
        _testOverrides?.SetChargeLimitAsync != null
            ? _testOverrides.SetChargeLimitAsync(enable)
            : AcerWmiManager.SetChargeLimitAsync(enable);

    private static Task<bool> SetCalibrationHardwareAsync(bool enable) =>
        _testOverrides?.SetCalibrationAsync != null
            ? _testOverrides.SetCalibrationAsync(enable)
            : AcerWmiManager.SetBatteryCalibrationAsync(enable);

    private static CpuPowerManager.IPowerSchemeBackend ResolvePowerSchemeBackend() =>
        _testOverrides?.PowerSchemeBackend
        ?? SimulationRuntime.ActiveBackend?.PowerSchemeBackend
        ?? CpuPowerManager.CreateDefaultBackend();

    private static CpuPowerManager.IPowerBackupStore ResolvePowerBackupStore() =>
        _testOverrides?.PowerBackupStore ?? CpuPowerManager.CreateDefaultBackupStore();

    private static bool HasPowerBackups(CpuPowerManager.IPowerBackupStore store) =>
        store.GetValueNames().Any(name => PowerBackupKeyRegex.IsMatch(name));

    private static void ApplyCalibrationPowerSchemeLocked()
    {
        var backend = ResolvePowerSchemeBackend();
        var store = ResolvePowerBackupStore();

        if (!CpuPowerManager.TryAcquirePowerLock(backend, TimeSpan.FromSeconds(5), out var lockHandle))
        {
            Logger.Warn("Battery calibration: could not acquire power-scheme lock to apply calibration protection.");
            return;
        }

        try
        {
            uint schemeErr = backend.GetActiveScheme(out var schemeGuid);
            if (schemeErr != 0 || schemeGuid == Guid.Empty)
            {
                Logger.Warn($"Battery calibration: PowerGetActiveScheme failed: error {schemeErr} (0x{schemeErr:X8}).");
                return;
            }

            var existingNames = new HashSet<string>(store.GetValueNames(), StringComparer.OrdinalIgnoreCase);
            bool wroteAny = false;

            foreach (var setting in CalibrationPowerSettings)
            {
                BackupAndWritePowerSettingSide(backend, store, existingNames, schemeGuid, setting, isAc: true, ref wroteAny);
                BackupAndWritePowerSettingSide(backend, store, existingNames, schemeGuid, setting, isAc: false, ref wroteAny);
            }

            if (wroteAny)
            {
                uint actErr = backend.SetActiveScheme(schemeGuid);
                if (actErr != 0)
                {
                    Logger.Warn($"Battery calibration: PowerSetActiveScheme({schemeGuid:D}) failed: error {actErr} (0x{actErr:X8}).");
                }
                else
                {
                    Logger.Info($"Battery calibration: applied power-scheme protection on scheme {schemeGuid:D}.");
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Warn("Battery calibration: failed applying power-scheme protection.", ex);
        }
        finally
        {
            lockHandle.Dispose();
        }
    }

    private static void BackupAndWritePowerSettingSide(
        CpuPowerManager.IPowerSchemeBackend backend,
        CpuPowerManager.IPowerBackupStore store,
        HashSet<string> existingNames,
        Guid schemeGuid,
        CalibrationPowerSetting setting,
        bool isAc,
        ref bool wroteAny)
    {
        string side = isAc ? "AC" : "DC";
        string backupKey = $"{PowerBackupPrefix}{schemeGuid:D}_{side}_{setting.Name}";

        // Preserve any pre-existing backup key so crash-recovery always restores original user values.
        if (!existingNames.Contains(backupKey))
        {
            uint currentVal;
            uint readErr = isAc
                ? backend.ReadAcValueIndex(schemeGuid, setting.SubGroup, setting.Setting, out currentVal)
                : backend.ReadDcValueIndex(schemeGuid, setting.SubGroup, setting.Setting, out currentVal);

            if (readErr != 0)
            {
                Logger.Warn(
                    $"Battery calibration: {(isAc ? "PowerReadACValueIndex" : "PowerReadDCValueIndex")} failed for " +
                    $"{setting.Name} ({side}) on scheme {schemeGuid:D}: error {readErr} (0x{readErr:X8}).");
                return;
            }

            if (!store.TrySaveInt(backupKey, unchecked((int)currentVal)))
            {
                Logger.Warn($"Battery calibration: could not save power backup key '{backupKey}'; skipping write for {setting.Name} ({side}).");
                return;
            }

            existingNames.Add(backupKey);
        }

        uint writeErr = isAc
            ? backend.WriteAcValueIndex(schemeGuid, setting.SubGroup, setting.Setting, setting.CalibrationValue)
            : backend.WriteDcValueIndex(schemeGuid, setting.SubGroup, setting.Setting, setting.CalibrationValue);

        if (writeErr != 0)
        {
            Logger.Warn(
                $"Battery calibration: {(isAc ? "PowerWriteACValueIndex" : "PowerWriteDCValueIndex")} failed for " +
                $"{setting.Name} ({side})={setting.CalibrationValue} on scheme {schemeGuid:D}: error {writeErr} (0x{writeErr:X8}).");
            return;
        }

        wroteAny = true;
    }

    private static bool RestoreCalibrationPowerSchemeLocked()
    {
        var store = ResolvePowerBackupStore();
        var backupKeys = store.GetValueNames()
            .Where(name => PowerBackupKeyRegex.IsMatch(name))
            .ToArray();

        if (backupKeys.Length == 0)
            return true;

        var backend = ResolvePowerSchemeBackend();
        if (!CpuPowerManager.TryAcquirePowerLock(backend, TimeSpan.FromSeconds(5), out var lockHandle))
        {
            Logger.Warn("Battery calibration: could not acquire power-scheme lock to restore calibration backups.");
            return false;
        }

        try
        {
            uint activeErr = backend.GetActiveScheme(out var activeScheme);
            if (activeErr != 0)
            {
                Logger.Warn($"Battery calibration: PowerGetActiveScheme failed during restore: error {activeErr} (0x{activeErr:X8}).");
                activeScheme = Guid.Empty;
            }

            bool allOk = true;
            var restoredKeys = new List<string>(backupKeys.Length);
            Guid fallbackScheme = Guid.Empty;

            foreach (var key in backupKeys)
            {
                var match = PowerBackupKeyRegex.Match(key);
                if (!match.Success) continue;

                var guidText = match.Groups["guid"].Value;
                var side = match.Groups["side"].Value;
                var settingName = match.Groups["name"].Value;

                if (!Guid.TryParse(guidText, out var schemeGuid) ||
                    !CalibrationPowerSettingsByName.TryGetValue(settingName, out var setting))
                {
                    Logger.Warn($"Battery calibration: removing unrecognized power backup key '{key}'.");
                    store.Delete(key);
                    continue;
                }

                bool isAc = string.Equals(side, "AC", StringComparison.OrdinalIgnoreCase);
                uint originalVal = unchecked((uint)store.GetInt(key, 0));

                uint writeErr = isAc
                    ? backend.WriteAcValueIndex(schemeGuid, setting.SubGroup, setting.Setting, originalVal)
                    : backend.WriteDcValueIndex(schemeGuid, setting.SubGroup, setting.Setting, originalVal);

                if (writeErr != 0)
                {
                    allOk = false;
                    Logger.Warn(
                        $"Battery calibration: {(isAc ? "PowerWriteACValueIndex" : "PowerWriteDCValueIndex")} restore failed for " +
                        $"{setting.Name} ({side})={originalVal} on scheme {schemeGuid:D}: error {writeErr} (0x{writeErr:X8}); retaining backup.");
                    continue;
                }

                restoredKeys.Add(key);
                if (fallbackScheme == Guid.Empty)
                    fallbackScheme = schemeGuid;
            }

            if (restoredKeys.Count > 0)
            {
                var targetScheme = activeScheme != Guid.Empty ? activeScheme : fallbackScheme;
                if (targetScheme == Guid.Empty)
                {
                    allOk = false;
                    Logger.Warn($"Battery calibration: no target power scheme available during restore; retaining {restoredKeys.Count} backup key(s) for retry.");
                }
                else
                {
                    uint actErr = backend.SetActiveScheme(targetScheme);
                    if (actErr != 0)
                    {
                        allOk = false;
                        Logger.Warn($"Battery calibration: PowerSetActiveScheme({targetScheme:D}) failed during restore: error {actErr} (0x{actErr:X8}); retaining {restoredKeys.Count} backup key(s) for retry.");
                    }
                    else
                    {
                        foreach (var key in restoredKeys)
                            store.Delete(key);
                        Logger.Info($"Battery calibration: restored power-scheme settings on scheme {targetScheme:D}.");
                    }
                }
            }

            return allOk;
        }
        catch (Exception ex)
        {
            Logger.Warn("Battery calibration: failed restoring power-scheme settings.", ex);
            return false;
        }
        finally
        {
            lockHandle.Dispose();
        }
    }

    private static async Task<bool> RestoreSavedChargeLimitLockedAsync()
    {
        var prev = SettingsManager.Get(PrevChargeLimitKey, -1);
        if (prev < 0) return false;

        if (prev == 1)
        {
            try
            {
                var restored = await SetChargeLimitHardwareAsync(true).ConfigureAwait(false);
                if (!restored)
                {
                    Logger.Warn("Battery calibration: EC rejected restoring 80% charge limit; keeping saved preference.");
                    return false;
                }

                SettingsManager.Save(NHelperEngine.BatteryLimit80Key, 1);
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
}
