using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NHelper.Engine;
using NHelper.Enums;
using NHelper.Managers;
using Xunit;

namespace NHelper.Tests;

[Collection("AppEventsStatic")]
public class BatteryCalibrationTests
{
    [Fact]
    public void ParseReturnCode_HandlesByteArray_UInt16_AndByte()
    {
        Assert.Equal(0, BatteryCalibrationManager.ParseReturnCode(new byte[] { 0, 0 }));
        Assert.Equal(5, BatteryCalibrationManager.ParseReturnCode(new byte[] { 5, 0 }));
        Assert.Equal(0, BatteryCalibrationManager.ParseReturnCode((ushort)0));
        Assert.Equal(2, BatteryCalibrationManager.ParseReturnCode((ushort)2));
        Assert.Equal(0, BatteryCalibrationManager.ParseReturnCode((byte)0));
        Assert.Equal(0, BatteryCalibrationManager.ParseReturnCode(null));
    }

    [Fact]
    public void ParseHealthControlStatus_DetectsSupportedIdle_FromAcerWmiLayout()
    {
        var state = BatteryCalibrationManager.ParseHealthControlStatus(
            rawReturn: new byte[] { 0, 0 },
            rawList: (byte)0x03, // bit 0 = 80% health limit, bit 1 = calibration
            rawStatus: new byte[] { 1, 0, 0, 0, 0 });

        Assert.True(state.Supported);
        Assert.False(state.IsRunning);
    }

    [Fact]
    public void ParseHealthControlStatus_DetectsActiveCalibration_AtSlot1()
    {
        var state = BatteryCalibrationManager.ParseHealthControlStatus(
            rawReturn: new byte[] { 0, 0 },
            rawList: (byte)0x03,
            rawStatus: new byte[] { 0, 1, 0, 0, 0 });

        Assert.True(state.Supported);
        Assert.True(state.IsRunning);
    }

    [Fact]
    public void ParseHealthControlStatus_ReportsUnsupported_WhenCalibrationBitAbsent()
    {
        var state = BatteryCalibrationManager.ParseHealthControlStatus(
            rawReturn: new byte[] { 0, 0 },
            rawList: (byte)0x01, // only 80% charge limit advertised
            rawStatus: new byte[] { 1, 0, 0, 0, 0 });

        Assert.False(state.Supported);
        Assert.False(state.IsRunning);
    }

    [Fact]
    public void ParseHealthControlStatus_ReportsUnsupported_OnNonZeroReturn()
    {
        var state = BatteryCalibrationManager.ParseHealthControlStatus(
            rawReturn: new byte[] { 1, 0 },
            rawList: (byte)0x03,
            rawStatus: new byte[] { 0, 1, 0, 0, 0 });

        Assert.False(state.Supported);
        Assert.False(state.IsRunning);
    }

    [Fact]
    public void ParseBatteryHealthStatus_ReadsLive80PercentLimitAndCalibrationIndependently()
    {
        var status = BatteryCalibrationManager.ParseBatteryHealthStatus(
            rawReturn: new byte[] { 0, 0 },
            rawList: (byte)0x03,
            rawStatus: new byte[] { 1, 0, 255, 0, 0 });

        Assert.True(status.Limit80Supported);
        Assert.True(status.Limit80Active);
        Assert.True(status.CalibrationSupported);
        Assert.False(status.CalibrationRunning);
    }

    [Fact]
    public void DescribeCalibrationProgress_ReportsChargingDischargingAndPausedStages()
    {
        var charging = BatteryCalibrationManager.DescribeCalibrationProgress(true, 88, true, true, false, 22.5);
        var discharging = BatteryCalibrationManager.DescribeCalibrationProgress(true, 54, true, false, true, 16.0);
        var paused = BatteryCalibrationManager.DescribeCalibrationProgress(true, 54, false, false, true, 16.0);

        Assert.Contains("88%", charging);
        Assert.Contains("54%", discharging);
        Assert.Contains("54%", paused);
        Assert.NotEqual(charging, discharging);
    }

    [Fact]
    public void ShouldCompleteSession_IgnoresFailedWmiProbesAndRequiresTwoConsecutiveStoppedReads()
    {
        var consecutive = 0;

        var failedProbe = new BatteryHealthStatus(false, false, false, false, "WMI error", ProbeSucceeded: false);
        var running = new BatteryHealthStatus(true, false, true, true, "Running", ProbeSucceeded: true);
        var stopped = new BatteryHealthStatus(true, false, true, false, "Ready", ProbeSucceeded: true);

        // Failed WMI probe must never increment or complete.
        Assert.False(BatteryCalibrationManager.ShouldCompleteSession(failedProbe, ref consecutive));
        Assert.Equal(0, consecutive);

        // First confirmed stopped read increments to 1 but does not complete yet.
        Assert.False(BatteryCalibrationManager.ShouldCompleteSession(stopped, ref consecutive));
        Assert.Equal(1, consecutive);

        // A failed WMI probe in between does not prematurely trigger completion.
        Assert.False(BatteryCalibrationManager.ShouldCompleteSession(failedProbe, ref consecutive));
        Assert.Equal(1, consecutive);

        // If EC reports running again, streak resets to 0.
        Assert.False(BatteryCalibrationManager.ShouldCompleteSession(running, ref consecutive));
        Assert.Equal(0, consecutive);

        // Two consecutive confirmed stopped reads complete the session.
        Assert.False(BatteryCalibrationManager.ShouldCompleteSession(stopped, ref consecutive));
        Assert.True(BatteryCalibrationManager.ShouldCompleteSession(stopped, ref consecutive));
    }

    [Fact]
    public async Task SecondaryProbe_BatteryLimit80Unsupported_ExposesFlagFalse()
    {
        using var engine = NHelperEngine.CreateUninitializedForTest();

        // Fail-closed from the very start before async secondary probe completes (no true window).
        Assert.False(engine.BatteryLimit80Supported);
        Assert.False(engine.CalibrationSupported);

        // Case 1: uFunctionList == 0 -> both BatteryLimit80Supported and CalibrationSupported stay false.
        var emptyMaskStatus = BatteryCalibrationManager.ParseBatteryHealthStatus(
            rawReturn: new byte[] { 0, 0 },
            rawList: (byte)0x00,
            rawStatus: new byte[] { 0, 0, 0, 0, 0 });
        await engine.ProbeSecondaryInitialHardwareStateForTestAsync(
            new NHelperEngine.SecondaryHardwareProbeDeps(
                GetBatteryHealthControlStatus: () => emptyMaskStatus));

        Assert.False(engine.BatteryLimit80Supported);
        Assert.False(engine.CalibrationSupported);

        // Case 2: uFunctionList == 0x03 -> both supported, then BatteryControl failure (null) resets both to false.
        var bothSupported = BatteryCalibrationManager.ParseBatteryHealthStatus(
            rawReturn: new byte[] { 0, 0 },
            rawList: (byte)0x03,
            rawStatus: new byte[] { 1, 0, 0, 0, 0 });
        await engine.ProbeSecondaryInitialHardwareStateForTestAsync(
            new NHelperEngine.SecondaryHardwareProbeDeps(
                GetBatteryHealthControlStatus: () => bothSupported));

        Assert.True(engine.BatteryLimit80Supported);
        Assert.True(engine.CalibrationSupported);

        await engine.ProbeSecondaryInitialHardwareStateForTestAsync(
            new NHelperEngine.SecondaryHardwareProbeDeps(
                GetBatteryHealthControlStatus: () => null));

        Assert.False(engine.BatteryLimit80Supported);
        Assert.False(engine.CalibrationSupported);

        // Case 3: uFunctionList == 0x01 (only 80% charge limit advertised, no calibration).
        var limitOnly = BatteryCalibrationManager.ParseBatteryHealthStatus(
            rawReturn: new byte[] { 0, 0 },
            rawList: (byte)0x01,
            rawStatus: new byte[] { 1, 0, 0, 0, 0 });
        await engine.ProbeSecondaryInitialHardwareStateForTestAsync(
            new NHelperEngine.SecondaryHardwareProbeDeps(
                GetBatteryHealthControlStatus: () => limitOnly));

        Assert.True(engine.BatteryLimit80Supported);
        Assert.False(engine.CalibrationSupported);
    }

    [Fact]
    public async Task Calibration_StartAndComplete_PausesAndRestores_BatteryLimit80Key()
    {
        using var settingsScope = SettingsManager.UseInMemoryStoreForTest();
        var schemeGuid = new Guid("381b4222-f694-41f0-9685-ff5bb260df2e");
        var powerBackend = CreateCalibrationPowerBackend(schemeGuid);
        var backupStore = new CpuPowerManager.InMemoryPowerBackupStore();

        var chargeLimitWrites = new List<bool>();
        var calibrationWrites = new List<bool>();
        bool liveLimit80 = false;
        bool calibrationRunning = false;
        bool calibrationWriteResult = true;

        using var calibScope = BatteryCalibrationManager.UseTestOverrides(
            new BatteryCalibrationManager.TestOverrides(
                HealthProbe: () => new BatteryHealthStatus(
                    Limit80Supported: true,
                    Limit80Active: liveLimit80,
                    CalibrationSupported: true,
                    CalibrationRunning: calibrationRunning,
                    Detail: "OK",
                    ProbeSucceeded: true),
                SetChargeLimitAsync: enable =>
                {
                    chargeLimitWrites.Add(enable);
                    liveLimit80 = enable;
                    return Task.FromResult(true);
                },
                SetCalibrationAsync: enable =>
                {
                    calibrationWrites.Add(enable);
                    if (calibrationWriteResult)
                        calibrationRunning = enable;
                    return Task.FromResult(calibrationWriteResult);
                },
                IsAcOnline: () => true,
                PowerSchemeBackend: powerBackend,
                PowerBackupStore: backupStore));

        // 1. Saved "BatteryLimit80" = 1 (and NO legacy "ChargeLimit" key): StartAsync pauses 80% limit,
        // saves PrevChargeLimitKey=1, backs up & overrides 5 AC + 5 DC power scheme settings.
        SettingsManager.Save(NHelperEngine.BatteryLimit80Key, 1);

        var startRes = await BatteryCalibrationManager.StartAsync();
        Assert.True(startRes.Ok);
        Assert.Equal(new[] { false }, chargeLimitWrites);
        Assert.Equal(new[] { true }, calibrationWrites);
        Assert.True(BatteryCalibrationManager.IsSessionTracked);
        Assert.Equal(1, SettingsManager.Get(BatteryCalibrationManager.PrevChargeLimitKey, -1));
        Assert.Equal(-1, SettingsManager.Get("ChargeLimit", -1));

        // Verify all 5 AC + 5 DC calibration power overrides applied and backed up, and excluded from SettingsBackupManager
        AssertPowerSchemeValues(powerBackend, batAction: 0, batCrit: 1, batRes: 1, hibIdle: 0, standbyIdle: 0);
        Assert.Equal(10, backupStore.GetValueNames().Length);
        Assert.All(backupStore.GetValueNames(), key => Assert.True(SettingsBackupManager.IsExcludedKey(key)));
        Assert.Single(powerBackend.SetActiveCalls);

        // 2. Background completion after 2 consecutive stopped reads restores power scheme, 80% limit, and BatteryLimit80Key=1
        calibrationRunning = false;
        var stoppedStatus = new BatteryHealthStatus(true, false, true, false, "Ready", ProbeSucceeded: true);

        var firstCheck = await BatteryCalibrationManager.CheckBackgroundCompletionAsync(stoppedStatus);
        Assert.False(firstCheck.Completed);

        var secondCheck = await BatteryCalibrationManager.CheckBackgroundCompletionAsync(stoppedStatus);
        Assert.True(secondCheck.Completed);
        Assert.True(secondCheck.Restored80Limit);
        Assert.Equal(new[] { false, true }, chargeLimitWrites);
        Assert.Equal(1, SettingsManager.Get(NHelperEngine.BatteryLimit80Key, -1));
        Assert.Equal(-1, SettingsManager.Get("ChargeLimit", -1));
        Assert.False(BatteryCalibrationManager.IsSessionTracked);
        Assert.Empty(backupStore.GetValueNames());
        AssertOriginalPowerSchemeValues(powerBackend);

        // 3. Registry unset, but LIVE EC reports Limit80Active == true: StartAsync STILL pauses 80% limit & tracks PrevChargeLimitKey=1
        SettingsManager.Delete(NHelperEngine.BatteryLimit80Key);
        chargeLimitWrites.Clear();
        calibrationWrites.Clear();
        liveLimit80 = true;

        var startFromLive = await BatteryCalibrationManager.StartAsync();
        Assert.True(startFromLive.Ok);
        Assert.Equal(new[] { false }, chargeLimitWrites);
        Assert.Equal(1, SettingsManager.Get(BatteryCalibrationManager.PrevChargeLimitKey, -1));
        AssertPowerSchemeValues(powerBackend, batAction: 0, batCrit: 1, batRes: 1, hibIdle: 0, standbyIdle: 0);

        // 4. Manual StopAsync when BIOS rejects SetBatteryCalibration(false): MUST STILL unconditionally restore power scheme!
        calibrationWriteResult = false;
        var stopRejected = await BatteryCalibrationManager.StopAsync();
        Assert.False(stopRejected.Ok);
        Assert.Empty(backupStore.GetValueNames());
        AssertOriginalPowerSchemeValues(powerBackend);

        // 5. Crash-recovery on startup when stale power backups + PrevChargeLimitKey remain while EC is idle
        calibrationWriteResult = true;
        SettingsManager.Save(NHelperEngine.BatteryLimit80Key, 1);
        chargeLimitWrites.Clear();
        var startForCrash = await BatteryCalibrationManager.StartAsync();
        Assert.True(startForCrash.Ok);
        AssertPowerSchemeValues(powerBackend, batAction: 0, batCrit: 1, batRes: 1, hibIdle: 0, standbyIdle: 0);

        // Simulate restart where EC reports calibration is idle
        calibrationRunning = false;
        var recovered = await BatteryCalibrationManager.RecoverPowerSchemeIfIdleAsync(
            new BatteryHealthStatus(true, false, true, false, "Ready", ProbeSucceeded: true));
        Assert.True(recovered.Completed);
        Assert.True(recovered.Restored80Limit);
        Assert.Empty(backupStore.GetValueNames());
        AssertOriginalPowerSchemeValues(powerBackend);
        Assert.False(BatteryCalibrationManager.IsSessionTracked);
        Assert.Equal(new[] { false, true }, chargeLimitWrites);
        Assert.Equal(1, SettingsManager.Get(NHelperEngine.BatteryLimit80Key, -1));
    }

    [Fact]
    public async Task Calibration_StartupAndResume_DoNotReenable80Limit_WhileCalibrationActive()
    {
        using var settingsScope = SettingsManager.UseInMemoryStoreForTest();
        var chargeLimitCalls = new List<bool>();

        using var engine = NHelperEngine.CreateUninitializedForTest(hasNvidiaGpu: false);
        engine.SetPowerModeOverrideForTest = _ => Task.CompletedTask;
        engine.SetFansWithSettleOverrideForTest = (_, _, _) => Task.FromResult(true);
        engine.ClampModeOverrideForTest = (p, _) => p;
        engine.SetChargeLimitOverrideForTest = enable =>
        {
            chargeLimitCalls.Add(enable);
            return Task.FromResult(true);
        };
        engine.SetBatteryLimit80StateForTest(supported: true, enabled: true, hasSaved: true);

        // Case 1: PrevChargeLimitKey present (BatteryCalibrationManager.IsSessionTracked == true)
        SettingsManager.Save(BatteryCalibrationManager.PrevChargeLimitKey, 1);
        engine.SetCalibrationTelemetryForTest(running: false);

        await engine.ApplyStartupHardwareForTestAsync();
        await engine.HandleResumeForTestAsync();
        Assert.Empty(chargeLimitCalls);

        // Case 2: Registry key absent, but live Telemetry.CalibrationRunning == true
        SettingsManager.Delete(BatteryCalibrationManager.PrevChargeLimitKey);
        engine.SetCalibrationTelemetryForTest(running: true, statusText: "Calibrating");

        await engine.ApplyStartupHardwareForTestAsync();
        await engine.HandleResumeForTestAsync();
        Assert.Empty(chargeLimitCalls);

        // Case 3: Neither tracked nor running -> both Startup and Resume DO re-enable 80% limit
        engine.SetCalibrationTelemetryForTest(running: false);

        await engine.ApplyStartupHardwareForTestAsync();
        Assert.Equal(new[] { true }, chargeLimitCalls);

        await engine.HandleResumeForTestAsync();
        Assert.Equal(new[] { true, true }, chargeLimitCalls);
    }

    [Fact]
    public async Task Calibration_AcUnplug_EndsSession_RestoresLimit_AndReleasesKeepAwake()
    {
        using var settingsScope = SettingsManager.UseInMemoryStoreForTest();
        var schemeGuid = new Guid("381b4222-f694-41f0-9685-ff5bb260df2e");
        var powerBackend = CreateCalibrationPowerBackend(schemeGuid);
        var backupStore = new CpuPowerManager.InMemoryPowerBackupStore();
        var chargeLimitWrites = new List<bool>();

        using var calibScope = BatteryCalibrationManager.UseTestOverrides(
            new BatteryCalibrationManager.TestOverrides(
                HealthProbe: () => new BatteryHealthStatus(true, true, true, true, "Running", ProbeSucceeded: true),
                SetChargeLimitAsync: enable =>
                {
                    chargeLimitWrites.Add(enable);
                    return Task.FromResult(true);
                },
                SetCalibrationAsync: _ => Task.FromResult(true),
                IsAcOnline: () => true,
                PowerSchemeBackend: powerBackend,
                PowerBackupStore: backupStore));

        SettingsManager.Save(NHelperEngine.BatteryLimit80Key, 1);
        var startRes = await BatteryCalibrationManager.StartAsync();
        Assert.True(startRes.Ok);
        Assert.True(BatteryCalibrationManager.IsSessionTracked);
        Assert.Equal(new[] { false }, chargeLimitWrites);
        AssertPowerSchemeValues(powerBackend, batAction: 0, batCrit: 1, batRes: 1, hibIdle: 0, standbyIdle: 0);

        using var engine = NHelperEngine.CreateUninitializedForTest(hasNvidiaGpu: false);
        engine.SetPowerModeOverrideForTest = _ => Task.CompletedTask;
        engine.SetFansWithSettleOverrideForTest = (_, _, _) => Task.FromResult(true);
        engine.ClampModeOverrideForTest = (p, _) => p;
        engine.SetBatteryLimit80StateForTest(supported: true, enabled: false, hasSaved: true);
        engine.SetCalibrationTelemetryForTest(running: true, statusText: "Calibrating: discharging");

        var keepAwakeCalls = new List<(bool UserEnabled, bool Calibrating)>();
        int stateChangedCount = 0;
        engine.KeepAwakeRequested += (userKeepAwake, calibrating) => keepAwakeCalls.Add((userKeepAwake, calibrating));
        engine.StateChanged += () => stateChangedCount++;

        // Simulate immediate AC -> DC unplug during calibration
        await engine.HandlePowerSourceChangedAsync(acOnline: false, CancellationToken.None);

        Assert.False(BatteryCalibrationManager.IsSessionTracked);
        Assert.Equal(new[] { false, true }, chargeLimitWrites);
        Assert.Equal(1, SettingsManager.Get(NHelperEngine.BatteryLimit80Key, -1));
        Assert.True(engine.BatteryLimit80Enabled);
        Assert.False(engine.Telemetry.CalibrationRunning);
        Assert.Null(engine.Telemetry.CalibrationStatusText);
        Assert.Contains((false, false), keepAwakeCalls);
        Assert.True(stateChangedCount >= 1);
        Assert.Empty(backupStore.GetValueNames());
        AssertOriginalPowerSchemeValues(powerBackend);
    }

    [Fact]
    public async Task TelemetryPoller_InFlightTick_DoesNotResurrectCalibrationRunningOrKeepAwake()
    {
        using var settingsScope = SettingsManager.UseInMemoryStoreForTest();
        var schemeGuid = new Guid("381b4222-f694-41f0-9685-ff5bb260df2e");
        var powerBackend = CreateCalibrationPowerBackend(schemeGuid);
        var backupStore = new CpuPowerManager.InMemoryPowerBackupStore();
        bool acOnline = true;
        bool calibrationRunning = true;

        using var calibScope = BatteryCalibrationManager.UseTestOverrides(
            new BatteryCalibrationManager.TestOverrides(
                HealthProbe: () => new BatteryHealthStatus(true, false, true, calibrationRunning, "OK", ProbeSucceeded: true),
                SetChargeLimitAsync: _ => Task.FromResult(true),
                SetCalibrationAsync: enable =>
                {
                    calibrationRunning = enable;
                    return Task.FromResult(true);
                },
                IsAcOnline: () => acOnline,
                PowerSchemeBackend: powerBackend,
                PowerBackupStore: backupStore));

        using var engine = NHelperEngine.CreateUninitializedForTest(hasNvidiaGpu: false);
        engine.SetPowerModeOverrideForTest = _ => Task.CompletedTask;
        engine.SetFansWithSettleOverrideForTest = (_, _, _) => Task.FromResult(true);
        engine.ClampModeOverrideForTest = (p, _) => p;

        // Part A: Non-polled tick snapshot (CalibrationRunning=true) captured before AC unplug
        SettingsManager.Save(BatteryCalibrationManager.PrevChargeLimitKey, 1);
        engine.SetCalibrationTelemetryForTest(running: true, statusText: "Calibrating: discharging");
        var staleNonPolledSnapshot = engine.Telemetry;
        long preUnplugVersion = engine.CalibrationStateVersionForTest;

        var keepAwakeCalls = new List<(bool UserEnabled, bool Calibrating)>();
        engine.KeepAwakeRequested += (userKeepAwake, calibrating) => keepAwakeCalls.Add((userKeepAwake, calibrating));

        acOnline = false;
        await engine.HandlePowerSourceChangedAsync(acOnline: false, CancellationToken.None);
        Assert.False(engine.Telemetry.CalibrationRunning);
        Assert.Null(engine.Telemetry.CalibrationStatusText);
        Assert.Contains((false, false), keepAwakeCalls);

        // Delivering the stale non-polled snapshot must NOT resurrect CalibrationRunning or KeepAwake(true).
        await engine.HandleTelemetrySnapshotForTestAsync(
            staleNonPolledSnapshot,
            CancellationToken.None,
            calibrationPolled: false,
            observedCalibrationVersion: preUnplugVersion);

        Assert.False(engine.Telemetry.CalibrationRunning);
        Assert.Null(engine.Telemetry.CalibrationStatusText);
        Assert.DoesNotContain(keepAwakeCalls, call => call.Calibrating);

        // Part B: Real in-flight polled tick (tick % 4 == 1) that reads CalibrationRunning=true right
        // before APGeEvent 0x0B arrives must NOT resurrect CalibrationRunning=true or KeepAwake(true).
        SettingsManager.Save(BatteryCalibrationManager.PrevChargeLimitKey, 1);
        engine.SetCalibrationTelemetryForTest(running: true, statusText: "Calibrating: discharging");
        keepAwakeCalls.Clear();

        var probeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowProbeFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var poller = new TelemetryPoller(engine, CancellationToken.None)
        {
            SkipExternalProbesForTest = true,
            IsAcPowerOverrideForTest = () => true,
            GetBatteryHealthControlStatusOverrideForTest = () =>
            {
                probeEntered.TrySetResult();
                Assert.True(allowProbeFinish.Task.Wait(TimeSpan.FromSeconds(5)));
                return new BatteryHealthStatus(true, false, true, true, "Running", ProbeSucceeded: true);
            }
        };

        var inFlightPoll = Task.Run(() => poller.PollHardwareOnceAsync());
        await probeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Firmware completion event arrives while the polled tick is blocked inside WMI probe.
        await engine.HandleBatteryCalibrationEventAsync(0);
        Assert.False(engine.Telemetry.CalibrationRunning);
        Assert.Null(engine.Telemetry.CalibrationStatusText);
        Assert.Equal(new[] { (false, false) }, keepAwakeCalls);

        // Release the stale polled tick and ensure it cannot resurrect CalibrationRunning or KeepAwake(true).
        allowProbeFinish.TrySetResult();
        await inFlightPoll.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(engine.Telemetry.CalibrationRunning);
        Assert.Null(engine.Telemetry.CalibrationStatusText);
        Assert.DoesNotContain(keepAwakeCalls, call => call.Calibrating);

        // Part C: Symmetric StartAsync case — stale CalibrationRunning=false snapshots (both non-polled
        // and pre-start polled) must NOT clear CalibrationRunning=true right after StartAsync.
        acOnline = true;
        calibrationRunning = false;
        long preStartVersion = engine.CalibrationStateVersionForTest;
        var staleFalseSnapshot = engine.Telemetry with { CalibrationRunning = false, CalibrationStatusText = null };
        keepAwakeCalls.Clear();

        var startToggle = await engine.ToggleBatteryCalibrationAsync();
        Assert.True(startToggle.Ok);
        Assert.True(engine.Telemetry.CalibrationRunning);
        Assert.False(string.IsNullOrWhiteSpace(engine.Telemetry.CalibrationStatusText));
        string expectedStartStatus = engine.Telemetry.CalibrationStatusText!;

        await engine.HandleTelemetrySnapshotForTestAsync(
            staleFalseSnapshot,
            CancellationToken.None,
            calibrationPolled: false,
            observedCalibrationVersion: preStartVersion);

        await engine.HandleTelemetrySnapshotForTestAsync(
            staleFalseSnapshot,
            CancellationToken.None,
            calibrationPolled: true,
            observedCalibrationVersion: preStartVersion);

        Assert.True(engine.Telemetry.CalibrationRunning);
        Assert.Equal(expectedStartStatus, engine.Telemetry.CalibrationStatusText);
        Assert.All(keepAwakeCalls, call => Assert.True(call.Calibrating));
    }

    [Fact]
    public async Task Calibration_PowerRestore_RetainsBackupsOnSetActiveFailure_AndRetriesOnTickAndDcRecovery()
    {
        using var settingsScope = SettingsManager.UseInMemoryStoreForTest();
        var schemeGuid = new Guid("381b4222-f694-41f0-9685-ff5bb260df2e");
        var powerBackend = CreateCalibrationPowerBackend(schemeGuid);
        var backupStore = new CpuPowerManager.InMemoryPowerBackupStore();
        bool acOnline = true;
        BatteryHealthStatus? healthStatus = new BatteryHealthStatus(true, true, true, false, "Ready", ProbeSucceeded: true);

        using var calibScope = BatteryCalibrationManager.UseTestOverrides(
            new BatteryCalibrationManager.TestOverrides(
                HealthProbe: () => healthStatus,
                SetChargeLimitAsync: _ => Task.FromResult(true),
                SetCalibrationAsync: _ => Task.FromResult(true),
                IsAcOnline: () => acOnline,
                PowerSchemeBackend: powerBackend,
                PowerBackupStore: backupStore));

        // (a) SetActiveScheme fails (err=5) on restore during HandleAcUnpluggedAsync:
        // PrevChargeLimitKey is deleted, ALL 10 backup keys are RETAINED, and CheckBackgroundCompletionAsync
        // retries once SetActiveScheme returns 0.
        SettingsManager.Save(NHelperEngine.BatteryLimit80Key, 1);
        var startRes = await BatteryCalibrationManager.StartAsync();
        Assert.True(startRes.Ok);
        Assert.True(BatteryCalibrationManager.HasPendingPowerBackups);
        Assert.Equal(10, backupStore.GetValueNames().Length);
        AssertPowerSchemeValues(powerBackend, batAction: 0, batCrit: 1, batRes: 1, hibIdle: 0, standbyIdle: 0);

        powerBackend.SetActiveSchemeResult = 5u;
        var unplugRes = await BatteryCalibrationManager.HandleAcUnpluggedAsync();
        Assert.True(unplugRes.Completed);
        Assert.False(BatteryCalibrationManager.IsSessionTracked);
        Assert.True(BatteryCalibrationManager.HasPendingPowerBackups);
        Assert.Equal(10, backupStore.GetValueNames().Length);

        // Simulate power values still holding BATACTIONCRIT=0 until retry succeeds.
        powerBackend.SetValue(BatteryCalibrationManager.BatActionCritGuid, ac: 0, dc: 0);
        powerBackend.SetActiveSchemeResult = 0u;
        int setActiveBeforeRetry = powerBackend.SetActiveCalls.Count;

        var idleStatus = new BatteryHealthStatus(true, true, true, false, "Ready", ProbeSucceeded: true);
        var retryRes = await BatteryCalibrationManager.CheckBackgroundCompletionAsync(idleStatus);
        Assert.False(retryRes.Completed);
        Assert.Equal(setActiveBeforeRetry + 1, powerBackend.SetActiveCalls.Count);
        AssertOriginalPowerSchemeValues(powerBackend);
        Assert.Empty(backupStore.GetValueNames());
        Assert.False(BatteryCalibrationManager.HasPendingPowerBackups);

        // Also verify TelemetryPoller retries pending power backups on DC even when WMI probe fails (null).
        var startForPollerRetry = await BatteryCalibrationManager.StartAsync();
        Assert.True(startForPollerRetry.Ok);
        powerBackend.SetActiveSchemeResult = 5u;
        await BatteryCalibrationManager.HandleAcUnpluggedAsync();
        Assert.False(BatteryCalibrationManager.IsSessionTracked);
        Assert.Equal(10, backupStore.GetValueNames().Length);

        acOnline = false;
        healthStatus = null;
        powerBackend.SetValue(BatteryCalibrationManager.BatActionCritGuid, ac: 0, dc: 0);
        powerBackend.SetActiveSchemeResult = 0u;

        using var engine = NHelperEngine.CreateUninitializedForTest(hasNvidiaGpu: false);
        using var poller = new TelemetryPoller(engine, CancellationToken.None)
        {
            SkipExternalProbesForTest = true,
            IsAcPowerOverrideForTest = () => false,
            GetBatteryHealthControlStatusOverrideForTest = () => null
        };
        await poller.PollHardwareOnceAsync();
        AssertOriginalPowerSchemeValues(powerBackend);
        Assert.Empty(backupStore.GetValueNames());
        Assert.False(BatteryCalibrationManager.HasPendingPowerBackups);

        // (b) Crash-recovery on DC battery when HealthProbe fails (null / ProbeSucceeded=false):
        // must restore all 5 AC/DC pairs and delete all 10 backup keys so BATACTIONCRIT=0 never stays stuck.
        acOnline = true;
        healthStatus = new BatteryHealthStatus(true, true, true, false, "Ready", ProbeSucceeded: true);
        var startForCrash = await BatteryCalibrationManager.StartAsync();
        Assert.True(startForCrash.Ok);
        AssertPowerSchemeValues(powerBackend, batAction: 0, batCrit: 1, batRes: 1, hibIdle: 0, standbyIdle: 0);
        Assert.Equal(10, backupStore.GetValueNames().Length);

        // On AC with failed WMI probe, crash-recovery must NOT prematurely clear backups (EC may still calibrate).
        healthStatus = null;
        var acFailedProbeRecovery = await BatteryCalibrationManager.RecoverPowerSchemeIfIdleAsync(null);
        Assert.False(acFailedProbeRecovery.Completed);
        Assert.Equal(10, backupStore.GetValueNames().Length);

        // On DC battery with failed WMI probe, EC cannot calibrate: crash-recovery MUST restore all 5 AC/DC pairs.
        acOnline = false;
        var dcRecovery = await BatteryCalibrationManager.RecoverPowerSchemeIfIdleAsync(null);
        Assert.True(dcRecovery.Completed);
        AssertOriginalPowerSchemeValues(powerBackend);
        Assert.Empty(backupStore.GetValueNames());
        Assert.False(BatteryCalibrationManager.HasPendingPowerBackups);
        Assert.False(BatteryCalibrationManager.IsSessionTracked);
    }

    [Fact]
    public async Task ToggleBatteryCalibrationAsync_StopPath_HandlesAlreadyStoppedEcAndFailed80RestoreCleanly()
    {
        using var settingsScope = SettingsManager.UseInMemoryStoreForTest();
        var schemeGuid = new Guid("381b4222-f694-41f0-9685-ff5bb260df2e");
        var powerBackend = CreateCalibrationPowerBackend(schemeGuid);
        var backupStore = new CpuPowerManager.InMemoryPowerBackupStore();

        bool stopHwResult = false;
        bool chargeLimitHwResult = true;
        bool ecCalibRunning = false;
        var chargeLimitWrites = new List<bool>();

        using var calibScope = BatteryCalibrationManager.UseTestOverrides(
            new BatteryCalibrationManager.TestOverrides(
                HealthProbe: () => new BatteryHealthStatus(
                    Limit80Supported: true,
                    Limit80Active: false,
                    CalibrationSupported: true,
                    CalibrationRunning: ecCalibRunning,
                    Detail: "Ready",
                    ProbeSucceeded: true),
                SetChargeLimitAsync: enable =>
                {
                    chargeLimitWrites.Add(enable);
                    return Task.FromResult(chargeLimitHwResult);
                },
                SetCalibrationAsync: enable => Task.FromResult(enable ? true : stopHwResult),
                IsAcOnline: () => true,
                PowerSchemeBackend: powerBackend,
                PowerBackupStore: backupStore));

        using var engine = NHelperEngine.CreateUninitializedForTest(hasNvidiaGpu: false);
        var keepAwakeCalls = new List<(bool UserEnabled, bool Calibrating)>();
        engine.KeepAwakeRequested += (userKeepAwake, calibrating) => keepAwakeCalls.Add((userKeepAwake, calibrating));

        // (a) SetCalibrationAsync(false) returns false because EC already stopped (CalibrationRunning == false),
        // and SetChargeLimitAsync(true) returns true.
        SettingsManager.Save(NHelperEngine.BatteryLimit80Key, 1);
        var startedA = await BatteryCalibrationManager.StartAsync();
        Assert.True(startedA.Ok);
        chargeLimitWrites.Clear();

        engine.SetBatteryLimit80StateForTest(supported: true, enabled: false, hasSaved: false);
        engine.SetCalibrationTelemetryForTest(running: true, statusText: "Calibrating: discharging");
        stopHwResult = false;
        ecCalibRunning = false;
        chargeLimitHwResult = true;

        var resA = await engine.ToggleBatteryCalibrationAsync();
        Assert.True(resA.Ok);
        Assert.False(engine.Telemetry.CalibrationRunning);
        Assert.Null(engine.Telemetry.CalibrationStatusText);
        Assert.Contains((false, false), keepAwakeCalls);
        Assert.Equal(new[] { true }, chargeLimitWrites);
        Assert.True(engine.BatteryLimit80Enabled);
        Assert.True(engine.HasSavedBatteryLimit80ForTest);
        Assert.False(BatteryCalibrationManager.IsSessionTracked);
        Assert.Equal(1, SettingsManager.Get(NHelperEngine.BatteryLimit80Key, -1));
        Assert.Empty(backupStore.GetValueNames());
        AssertOriginalPowerSchemeValues(powerBackend);

        // (b) SetCalibrationAsync(false) returns true, while SetChargeLimitAsync(true) returns false:
        // must clear CalibrationRunning & KeepAwake, preserve BatteryLimit80=1 in registry for boot/resume retry,
        // and NOT falsely flip engine.BatteryLimit80Enabled to true.
        chargeLimitWrites.Clear();
        keepAwakeCalls.Clear();
        chargeLimitHwResult = true;
        SettingsManager.Save(NHelperEngine.BatteryLimit80Key, 1);
        var startedB = await BatteryCalibrationManager.StartAsync();
        Assert.True(startedB.Ok);
        chargeLimitWrites.Clear();

        SettingsManager.Delete(NHelperEngine.BatteryLimit80Key);
        engine.SetBatteryLimit80StateForTest(supported: true, enabled: false, hasSaved: false);
        engine.SetCalibrationTelemetryForTest(running: true, statusText: "Calibrating: charging");
        stopHwResult = true;
        ecCalibRunning = false;
        chargeLimitHwResult = false;

        var resB = await engine.ToggleBatteryCalibrationAsync();
        Assert.True(resB.Ok);
        Assert.False(engine.Telemetry.CalibrationRunning);
        Assert.Null(engine.Telemetry.CalibrationStatusText);
        Assert.Contains((false, false), keepAwakeCalls);
        Assert.Equal(new[] { true }, chargeLimitWrites);
        Assert.False(BatteryCalibrationManager.IsSessionTracked);
        Assert.Equal(1, SettingsManager.Get(NHelperEngine.BatteryLimit80Key, -1));
        Assert.False(engine.BatteryLimit80Enabled);
        Assert.False(engine.HasSavedBatteryLimit80ForTest);
        Assert.Empty(backupStore.GetValueNames());
        AssertOriginalPowerSchemeValues(powerBackend);
    }

    private static FakeCalibrationPowerSchemeBackend CreateCalibrationPowerBackend(Guid schemeGuid)
    {
        var backend = new FakeCalibrationPowerSchemeBackend { ActiveScheme = schemeGuid };
        backend.SetValue(BatteryCalibrationManager.BatActionCritGuid, ac: 2, dc: 2);
        backend.SetValue(BatteryCalibrationManager.BatLevelCritGuid, ac: 5, dc: 5);
        backend.SetValue(BatteryCalibrationManager.BatLevelReserveGuid, ac: 7, dc: 7);
        backend.SetValue(BatteryCalibrationManager.HibernateIdleGuid, ac: 1800, dc: 900);
        backend.SetValue(BatteryCalibrationManager.StandbyIdleGuid, ac: 900, dc: 600);
        return backend;
    }

    private static void AssertPowerSchemeValues(
        FakeCalibrationPowerSchemeBackend backend,
        uint batAction,
        uint batCrit,
        uint batRes,
        uint hibIdle,
        uint standbyIdle)
    {
        foreach (bool isAc in new[] { true, false })
        {
            Assert.Equal(batAction, backend.Values[(BatteryCalibrationManager.BatActionCritGuid, isAc)]);
            Assert.Equal(batCrit, backend.Values[(BatteryCalibrationManager.BatLevelCritGuid, isAc)]);
            Assert.Equal(batRes, backend.Values[(BatteryCalibrationManager.BatLevelReserveGuid, isAc)]);
            Assert.Equal(hibIdle, backend.Values[(BatteryCalibrationManager.HibernateIdleGuid, isAc)]);
            Assert.Equal(standbyIdle, backend.Values[(BatteryCalibrationManager.StandbyIdleGuid, isAc)]);
        }
    }

    private static void AssertOriginalPowerSchemeValues(FakeCalibrationPowerSchemeBackend backend)
    {
        Assert.Equal(2u, backend.Values[(BatteryCalibrationManager.BatActionCritGuid, true)]);
        Assert.Equal(2u, backend.Values[(BatteryCalibrationManager.BatActionCritGuid, false)]);
        Assert.Equal(5u, backend.Values[(BatteryCalibrationManager.BatLevelCritGuid, true)]);
        Assert.Equal(5u, backend.Values[(BatteryCalibrationManager.BatLevelCritGuid, false)]);
        Assert.Equal(7u, backend.Values[(BatteryCalibrationManager.BatLevelReserveGuid, true)]);
        Assert.Equal(7u, backend.Values[(BatteryCalibrationManager.BatLevelReserveGuid, false)]);
        Assert.Equal(1800u, backend.Values[(BatteryCalibrationManager.HibernateIdleGuid, true)]);
        Assert.Equal(900u, backend.Values[(BatteryCalibrationManager.HibernateIdleGuid, false)]);
        Assert.Equal(900u, backend.Values[(BatteryCalibrationManager.StandbyIdleGuid, true)]);
        Assert.Equal(600u, backend.Values[(BatteryCalibrationManager.StandbyIdleGuid, false)]);
    }

    private sealed class FakeCalibrationPowerSchemeBackend : CpuPowerManager.IPowerSchemeBackend
    {
        public Guid ActiveScheme { get; set; }
        public uint SetActiveSchemeResult { get; set; }
        public Dictionary<(Guid Setting, bool IsAc), uint> Values { get; } = new();
        public List<Guid> SetActiveCalls { get; } = new();

        public void SetValue(Guid setting, uint ac, uint dc)
        {
            Values[(setting, true)] = ac;
            Values[(setting, false)] = dc;
        }

        public uint GetActiveScheme(out Guid schemeGuid)
        {
            schemeGuid = ActiveScheme;
            return 0;
        }

        public uint ReadAcValueIndex(Guid schemeGuid, Guid subGroupGuid, Guid powerSettingGuid, out uint valueIndex) =>
            Values.TryGetValue((powerSettingGuid, true), out valueIndex) ? 0u : 2u;

        public uint ReadDcValueIndex(Guid schemeGuid, Guid subGroupGuid, Guid powerSettingGuid, out uint valueIndex) =>
            Values.TryGetValue((powerSettingGuid, false), out valueIndex) ? 0u : 2u;

        public uint WriteAcValueIndex(Guid schemeGuid, Guid subGroupGuid, Guid powerSettingGuid, uint valueIndex)
        {
            Values[(powerSettingGuid, true)] = valueIndex;
            return 0u;
        }

        public uint WriteDcValueIndex(Guid schemeGuid, Guid subGroupGuid, Guid powerSettingGuid, uint valueIndex)
        {
            Values[(powerSettingGuid, false)] = valueIndex;
            return 0u;
        }

        public uint SetActiveScheme(Guid schemeGuid)
        {
            SetActiveCalls.Add(schemeGuid);
            return SetActiveSchemeResult;
        }

        public (int ExitCode, string StdOut, string StdErr) RunPowerCfg(string arguments) => (0, string.Empty, string.Empty);
    }
}
