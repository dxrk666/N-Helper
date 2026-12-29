using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using NHelper.Diagnostics;
using NHelper.Enums;
using NHelper.Helpers;
using NHelper.Managers;
using NHelper.Simulation;

namespace NHelper.Engine;

public sealed record NTelemetrySnapshot(
    int CpuTempC,
    double? CpuWatts,
    int? CpuClockMhz,
    int CpuRpm,
    int GpuTempC,
    int GpuRpm,
    bool GpuSleepingD3,
    double? GpuWatts,
    int? GpuLoadPct,
    int? GpuClockMhz,
    int? IgpuLoadPct,
    int BatteryPct,
    bool IsAcPower,
    bool IsCharging,
    double? BatteryRateW,
    PawnIoDriverState PawnState,
    string? ActiveAppProfileName,
    bool CalibrationRunning,
    string? CalibrationStatusText,
    double? CpuVcoreV = null,
    double? PmStapmW = null,
    double? PmSlowW = null,
    double? PmFastW = null,
    int? IgpuVramUsedMb = null,
    int? IntelPl1W = null,
    int? IntelPl2W = null,
    int? IntelAskPl1W = null,
    int? IntelAskPl2W = null);

internal interface ITelemetryHost
{
    bool IsPreviewMode { get; }
    bool IsAmdCpu { get; }
    bool IsIntelCpu { get; }
    bool HasNvidiaGpu { get; }
    NvidiaGpuManager? GpuManager { get; }
    PowerProfile CurrentProfile { get; }
    NTelemetrySnapshot Telemetry { get; }
    string? ActiveAppProfileName { get; }
    long CalibrationStateVersion { get; }

    void UpdateAcPower(bool isAcPower);
    Task<GpuClockEnsureResult> TryRunGpuClockWatchdogAsync(CancellationToken cancellationToken);
    Task HandleTelemetrySnapshotAsync(
        NTelemetrySnapshot snapshot,
        CancellationToken cancellationToken,
        bool calibrationPolled = true,
        long? observedCalibrationVersion = null);
    void HandleCalibrationCompleted(bool restored80Limit);
}

internal sealed class TelemetryPoller : IDisposable
{
    internal const long GpuClockWatchdogIntervalMs = 30_000;

    private readonly ITelemetryHost _host;
    private readonly CancellationToken _stopToken;
    private readonly object _timerGate = new();
    private System.Threading.Timer? _pollTimer;
    private int _pollRunning;
    private int _tickCount;
    private long _lastGpuClockWatchdogTickMs = long.MinValue;
    private int _disposed;

    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    internal Func<AmdExtendedTelemetry>? ReadAmdExtendedTelemetryOverrideForTest { get; set; }
    internal Func<long>? TickCountMsProviderForTest { get; set; }
    internal Func<PowerProfile, Task<GpuClockEnsureResult>>? EnsureGpuClocksOverrideForTest { get; set; }
    internal Func<bool>? IsGpuClockWatchdogNeededOverrideForTest { get; set; }
    internal Func<bool>? IsGpuSleepingOverrideForTest { get; set; }
    internal Func<BatteryHealthStatus?>? GetBatteryHealthControlStatusOverrideForTest { get; set; }
    internal Func<bool>? IsAcPowerOverrideForTest { get; set; }
    internal bool UseHostGpuWatchdogForTest { get; set; }
    internal bool SkipExternalProbesForTest { get; set; }

    internal static bool ShouldAdvanceGpuWatchdogCooldown(GpuClockEnsureResult outcome) =>
        outcome is GpuClockEnsureResult.Applied
            or GpuClockEnsureResult.NotNeeded
            or GpuClockEnsureResult.NvapiError;

    public TelemetryPoller(ITelemetryHost host, CancellationToken stopToken)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _stopToken = stopToken;
    }

    public void Start()
    {
        lock (_timerGate)
        {
            if (IsDisposed || _stopToken.IsCancellationRequested || _pollTimer != null)
                return;

            _pollTimer = new System.Threading.Timer(OnPollTick, null, 600, 1500);
        }
    }

    private void OnPollTick(object? _)
    {
        if (IsDisposed || _stopToken.IsCancellationRequested) return;
        if (Interlocked.Exchange(ref _pollRunning, 1) == 1) return;

        _ = Task.Run(async () =>
        {
            try
            {
                await PollHardwareOnceAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Logger.Warn("Engine: telemetry tick error.", ex);
            }
            finally
            {
                Interlocked.Exchange(ref _pollRunning, 0);
            }
        });
    }

    internal async Task PollHardwareOnceAsync()
    {
        int tick = Interlocked.Increment(ref _tickCount);

        bool acNow;
        int batPct;
        bool charging;
        if (SimulationRuntime.ActiveBackend is { } sim)
        {
            acNow = IsAcPowerOverrideForTest != null
                ? IsAcPowerOverrideForTest()
                : sim.IsAcOnline;
            batPct = Math.Clamp(sim.BatteryPercent, 0, 100);
            charging = acNow && batPct < 100;
        }
        else
        {
            var power = SystemInformation.PowerStatus;
            acNow = IsAcPowerOverrideForTest != null
                ? IsAcPowerOverrideForTest()
                : power.PowerLineStatus == PowerLineStatus.Online;
            batPct = Math.Clamp((int)Math.Round(power.BatteryLifePercent * 100f), 0, 100);
            charging = (power.BatteryChargeStatus & BatteryChargeStatus.Charging) != 0;
        }
        _host.UpdateAcPower(acNow);

        (int CpuTemp, int CpuRpm, int GpuTemp, int GpuRpm) ec = SkipExternalProbesForTest
            ? default
            : AcerWmiManager.GetSystemTelemetry();

        int cpuTempOut = ec.CpuTemp;
        double? cpuWatts = null;
        int? cpuClockMhz = null;

        if (!SkipExternalProbesForTest)
        {
            if (_host.IsAmdCpu)
            {
                var cpu = AmdCpuTelemetry.ReadSample(ec.CpuTemp);
                if (cpu.TempC > 0) cpuTempOut = (int)Math.Round(cpu.TempC);
                cpuWatts = cpu.PowerWatts;
                cpuClockMhz = cpu.ClockMhz;
            }
            else if (CpuClock.TryRead(out var mhz) && mhz > 100)
            {
                cpuClockMhz = (int)Math.Round(mhz);
            }
        }

        var gpuManager = _host.GpuManager;
        bool gpuSleeping = gpuManager == null || !gpuManager.IsGpuAwake;
        double? gpuW = null;
        int? gpuLoad = null;
        int? gpuClk = null;
        int gpuTemp = ec.GpuTemp;

        if (!SkipExternalProbesForTest && _host.HasNvidiaGpu && !gpuSleeping && gpuManager != null)
        {
            var nvml = await gpuManager.GetNvmlTelemetryAsync(_stopToken).ConfigureAwait(false);
            if (!nvml.HasData && gpuManager.IsGpuSleeping)
            {
                gpuSleeping = true;
            }
            else if (nvml.HasData)
            {
                if (nvml.CoreTemp > 0) gpuTemp = nvml.CoreTemp;
                if (nvml.PowerDrawW > 0.2) gpuW = nvml.PowerDrawW;
                if (nvml.GpuLoad >= 0) gpuLoad = nvml.GpuLoad;
                if (nvml.CurrentCoreClock > 0) gpuClk = nvml.CurrentCoreClock;
            }
        }

        int? igpuLoad = null;
        if (!SkipExternalProbesForTest && _host.IsAmdCpu && gpuSleeping)
        {
            var igpu = AmdIgpuTelemetry.ReadSample();
            igpuLoad = igpu?.LoadPercent;
        }

        var prev = _host.Telemetry;
        double? vcoreV = prev.CpuVcoreV;
        double? pmStapmW = prev.PmStapmW;
        double? pmSlowW = prev.PmSlowW;
        double? pmFastW = prev.PmFastW;
        int? igpuVramMb = prev.IgpuVramUsedMb;
        int? intelPl1W = prev.IntelPl1W;
        int? intelPl2W = prev.IntelPl2W;
        int? intelAskPl1W = prev.IntelAskPl1W;
        int? intelAskPl2W = prev.IntelAskPl2W;

        if (tick % 2 == 1)
        {
            if (_host.IsAmdCpu)
            {
                if (!PawnIo.IsSmuPollingSuppressed)
                {
                    try
                    {
                        var ext = ReadAmdExtendedTelemetryOverrideForTest != null
                            ? ReadAmdExtendedTelemetryOverrideForTest()
                            : AmdCpuTelemetry.ReadExtendedTelemetry();
                        vcoreV = ext.CoreVoltageV;
                        if (!PawnIo.IsSmuPollingSuppressed ||
                            ext.StapmLimitW.HasValue ||
                            ext.SlowLimitW.HasValue ||
                            ext.FastLimitW.HasValue)
                        {
                            pmStapmW = ext.StapmLimitW;
                            pmSlowW = ext.SlowLimitW;
                            pmFastW = ext.FastLimitW;
                        }
                        if (ext.Igpu is { } ig)
                        {
                            igpuLoad ??= ig.LoadPercent;
                            igpuVramMb = ig.VramUsedMb;
                        }
                    }
                    catch { }
                }
            }
            else if (_host.IsIntelCpu && !SkipExternalProbesForTest)
            {
                try
                {
                    var reg = CpuPowerLimits.ReadRegister();
                    var fw = CpuPowerLimits.ReadFirmware();
                    intelPl1W = reg is { Pl1Watts: > 0 } r1 ? (int)Math.Round(r1.Pl1Watts) : null;
                    intelPl2W = reg is { Pl2Watts: > 0 } r2 ? (int)Math.Round(r2.Pl2Watts) : null;
                    intelAskPl1W = fw is { Pl1Watts: > 0 } f1 ? (int)Math.Round(f1.Pl1Watts) : null;
                    intelAskPl2W = fw is { Pl2Watts: > 0 } f2 ? (int)Math.Round(f2.Pl2Watts) : null;
                }
                catch { }
            }
        }

        if (!SkipExternalProbesForTest && _host.IsIntelCpu && tick % 10 == 0)
        {
            try { CpuPowerCap.Reassert(_host.CurrentProfile, CpuPowerCap.TuningProfile(), modeChanged: false); }
            catch { }
        }

        // D3-safe 30-second GPU OC watchdog: applies deferred offsets or stock 0/0 resets once the dGPU wakes.
        bool effectiveGpuSleeping = IsGpuSleepingOverrideForTest != null
            ? IsGpuSleepingOverrideForTest()
            : gpuSleeping;
        bool allowWatchdogInPreview = UseHostGpuWatchdogForTest || EnsureGpuClocksOverrideForTest != null;
        bool hasWatchdogTarget = EnsureGpuClocksOverrideForTest != null ||
            UseHostGpuWatchdogForTest ||
            (!SkipExternalProbesForTest && gpuManager != null);
        if ((!_host.IsPreviewMode || allowWatchdogInPreview) && !effectiveGpuSleeping && hasWatchdogTarget)
        {
            bool watchdogNeeded = IsGpuClockWatchdogNeededOverrideForTest != null
                ? IsGpuClockWatchdogNeededOverrideForTest()
                : (NvidiaGpuManager.IsClockManagementEnabled() || (gpuManager?.HasOwnedOffsets() == true));

            if (watchdogNeeded)
            {
                long nowMs = TickCountMsProviderForTest?.Invoke() ?? Environment.TickCount64;
                long lastMs = Volatile.Read(ref _lastGpuClockWatchdogTickMs);
                if (lastMs == long.MinValue || (nowMs - lastMs) >= GpuClockWatchdogIntervalMs)
                {
                    try
                    {
                        var outcome = EnsureGpuClocksOverrideForTest != null
                            ? await EnsureGpuClocksOverrideForTest(_host.CurrentProfile).ConfigureAwait(false)
                            : await _host.TryRunGpuClockWatchdogAsync(_stopToken).ConfigureAwait(false);
                        if (ShouldAdvanceGpuWatchdogCooldown(outcome))
                            Volatile.Write(ref _lastGpuClockWatchdogTickMs, nowMs);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        Logger.Warn("Engine: GPU clock watchdog failed.", ex);
                    }
                }
            }
        }

        double? batRateW = prev.BatteryRateW;
        if (!SkipExternalProbesForTest && tick % 3 == 1)
        {
            try
            {
                var bt = SystemInfoManager.GetBatteryPowerTelemetry();
                int mw = bt.Charging ? bt.ChargeRateMw : bt.DischargeRateMw;
                batRateW = mw > 0 ? mw / 1000.0 : 0.0;
            }
            catch { }
        }

        bool calRunning = prev.CalibrationRunning;
        string? calText = prev.CalibrationStatusText;
        bool calibrationPolled = false;
        long observedCalibrationVersion = _host.CalibrationStateVersion;
        if ((!SkipExternalProbesForTest || GetBatteryHealthControlStatusOverrideForTest != null) && tick % 4 == 1)
        {
            try
            {
                observedCalibrationVersion = _host.CalibrationStateVersion;
                var batStatus = GetBatteryHealthControlStatusOverrideForTest != null
                    ? GetBatteryHealthControlStatusOverrideForTest()
                    : AcerWmiManager.GetBatteryHealthControlStatus();
                if (batStatus is { ProbeSucceeded: true } status)
                {
                    calibrationPolled = true;
                    calRunning = status.CalibrationSupported && status.CalibrationRunning;
                    calText = calRunning ? BatteryCalibrationManager.GetLiveProgressText(true) : null;
                    var completion = await BatteryCalibrationManager
                        .CheckBackgroundCompletionAsync(status)
                        .ConfigureAwait(false);
                    if (completion.Completed)
                    {
                        Logger.Info($"Battery calibration completed in background (restored80={completion.Restored80Limit}).");
                        _host.HandleCalibrationCompleted(completion.Restored80Limit);
                    }
                }
                else if (BatteryCalibrationManager.HasPendingPowerBackups && !acNow)
                {
                    await BatteryCalibrationManager
                        .CheckBackgroundCompletionAsync(
                            batStatus ?? new BatteryHealthStatus(false, false, false, false, "Unavailable", ProbeSucceeded: false))
                        .ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                Logger.Warn("Engine: battery calibration poll failed.", ex);
            }
        }

        var pawnState = SkipExternalProbesForTest
            ? prev.PawnState
            : PawnIoServiceController.GetState();

        var snapshot = new NTelemetrySnapshot(
            CpuTempC: cpuTempOut,
            CpuWatts: cpuWatts,
            CpuClockMhz: cpuClockMhz,
            CpuRpm: ec.CpuRpm,
            GpuTempC: gpuTemp,
            GpuRpm: ec.GpuRpm,
            GpuSleepingD3: gpuSleeping,
            GpuWatts: gpuW,
            GpuLoadPct: gpuLoad,
            GpuClockMhz: gpuClk,
            IgpuLoadPct: igpuLoad,
            BatteryPct: batPct,
            IsAcPower: acNow,
            IsCharging: charging,
            BatteryRateW: batRateW,
            PawnState: pawnState,
            ActiveAppProfileName: _host.ActiveAppProfileName,
            CalibrationRunning: calRunning,
            CalibrationStatusText: calText,
            CpuVcoreV: vcoreV,
            PmStapmW: pmStapmW,
            PmSlowW: pmSlowW,
            PmFastW: pmFastW,
            IgpuVramUsedMb: igpuVramMb,
            IntelPl1W: intelPl1W,
            IntelPl2W: intelPl2W,
            IntelAskPl1W: intelAskPl1W,
            IntelAskPl2W: intelAskPl2W);

        await _host.HandleTelemetrySnapshotAsync(
            snapshot,
            _stopToken,
            calibrationPolled,
            observedCalibrationVersion).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        System.Threading.Timer? timer;
        lock (_timerGate)
        {
            timer = _pollTimer;
            _pollTimer = null;
        }
        timer?.Dispose();
    }
}
