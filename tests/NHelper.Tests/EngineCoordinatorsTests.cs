using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using NHelper.Engine;
using NHelper.Enums;
using NHelper.Helpers;
using NHelper.Managers;
using NHelper.Managers.Acer;
using NHelper.Ui;
using Xunit;

namespace NHelper.Tests;

[CollectionDefinition("AppEventsStatic", DisableParallelization = true)]
public sealed class AppEventsStaticCollection { }

[Collection("AppEventsStatic")]
public class EngineCoordinatorsTests
{
    // -------------------------------------------------------------------------
    // AntiCheatCoordinator
    // -------------------------------------------------------------------------

    [Fact]
    public void AntiCheat_FormatWatchExecutables_NormalizesDeduplicatesAndIntegratesWithProcessEventWatcher()
    {
        Assert.Empty(AntiCheatCoordinator.FormatWatchExecutables(null));
        Assert.Empty(AntiCheatCoordinator.FormatWatchExecutables(""));
        Assert.Empty(AntiCheatCoordinator.FormatWatchExecutables("  , ; \r\n\t "));

        var formatted = AntiCheatCoordinator.FormatWatchExecutables(
            "vgc, vgtray.exe, VGC, VALORANT-Win64-Shipping, faceitclient.EXE");

        Assert.Equal(
            new[] { "vgc.exe", "vgtray.exe", "VALORANT-Win64-Shipping.exe", "faceitclient.exe" },
            formatted);

        var semicolonAndNewline = AntiCheatCoordinator.FormatWatchExecutables(
            " ; vgc.EXE ;\r\n vgtray , \n VGTRAY.exe ");
        Assert.Equal(new[] { "vgc.exe", "vgtray.exe" }, semicolonAndNewline);

        var wql = ProcessEventWatcher.BuildWqlQuery("Win32_ProcessStartTrace", formatted.ToList());
        Assert.StartsWith("SELECT * FROM Win32_ProcessStartTrace WHERE ", wql, StringComparison.Ordinal);
        Assert.Contains("ProcessName = 'vgc.exe'", wql, StringComparison.Ordinal);
        Assert.Contains("ProcessName = 'VALORANT-Win64-Shipping.exe'", wql, StringComparison.Ordinal);
        Assert.Contains("ProcessName = 'VALORANT-Win64'", wql, StringComparison.Ordinal);
        Assert.Contains("ProcessName = 'VALORANT-Win64-'", wql, StringComparison.Ordinal);

        Assert.Equal("VALORANT-Win64-Shipping", ProcessEventWatcher.ResolveWatchedName("VALORANT-Win64", formatted));
        Assert.Equal("VALORANT-Win64-Shipping", ProcessEventWatcher.ResolveWatchedName("VALORANT-Win64-", formatted));
        Assert.Equal("VALORANT-Win64-Shipping", ProcessEventWatcher.ResolveWatchedName("VALORANT-Win64-Shipping.exe", formatted));
        Assert.Equal("vgc", ProcessEventWatcher.ResolveWatchedName("vgc.exe", formatted));
    }

    [Fact]
    public async Task AntiCheat_EvaluateRunningProcesses_PausesAndResumesOnlyOnceAcrossTransitions()
    {
        bool isPawnPaused = false;
        int pauseCalls = 0;
        int resumeCalls = 0;
        int stateChanges = 0;

        using var cts = new CancellationTokenSource();
        using var coordinator = new AntiCheatCoordinator(
            cts.Token,
            onStateChanged: () => stateChanges++,
            isEnabled: () => true,
            getProcessList: () => "vgc, vgtray",
            isPawnPaused: () => isPawnPaused,
            pausePawnAsync: () =>
            {
                pauseCalls++;
                isPawnPaused = true;
                return Task.CompletedTask;
            },
            resumePawnAsync: () =>
            {
                resumeCalls++;
                isPawnPaused = false;
                return Task.CompletedTask;
            });

        Assert.False(coordinator.PausedByUs);

        await coordinator.EvaluateRunningProcessesAsync(new[] { "notepad", "vgc" });
        Assert.Equal(1, pauseCalls);
        Assert.Equal(0, resumeCalls);
        Assert.True(coordinator.PausedByUs);
        Assert.True(isPawnPaused);
        Assert.Equal(1, stateChanges);

        // Subsequent evaluation while active does not pause again.
        await coordinator.EvaluateRunningProcessesAsync(new[] { "vgc", "vgtray" });
        Assert.Equal(1, pauseCalls);
        Assert.Equal(0, resumeCalls);
        Assert.True(coordinator.PausedByUs);
        Assert.Equal(1, stateChanges);

        // Exiting anti-cheat resumes PawnIO once.
        await coordinator.EvaluateRunningProcessesAsync(new[] { "notepad" });
        Assert.Equal(1, pauseCalls);
        Assert.Equal(1, resumeCalls);
        Assert.False(coordinator.PausedByUs);
        Assert.False(isPawnPaused);
        Assert.Equal(2, stateChanges);

        // Subsequent clean evaluation does not resume again.
        await coordinator.EvaluateRunningProcessesAsync(new[] { "explorer" });
        Assert.Equal(1, pauseCalls);
        Assert.Equal(1, resumeCalls);
        Assert.False(coordinator.PausedByUs);
        Assert.Equal(2, stateChanges);
    }

    [Fact]
    public async Task AntiCheat_EvaluateRunningProcesses_DoesNotPauseOrFalselyResumeWhenUserManuallyPausedBeforeLaunch()
    {
        bool isPawnPaused = true;
        int pauseCalls = 0;
        int resumeCalls = 0;
        int stateChanges = 0;

        using var cts = new CancellationTokenSource();
        using var coordinator = new AntiCheatCoordinator(
            cts.Token,
            onStateChanged: () => stateChanges++,
            isEnabled: () => true,
            getProcessList: () => "vgc",
            isPawnPaused: () => isPawnPaused,
            pausePawnAsync: () =>
            {
                pauseCalls++;
                return Task.CompletedTask;
            },
            resumePawnAsync: () =>
            {
                resumeCalls++;
                isPawnPaused = false;
                return Task.CompletedTask;
            });

        await coordinator.EvaluateRunningProcessesAsync(new[] { "vgc" });
        Assert.Equal(0, pauseCalls);
        Assert.Equal(0, resumeCalls);
        Assert.False(coordinator.PausedByUs);
        Assert.True(isPawnPaused);
        Assert.Equal(0, stateChanges);

        await coordinator.EvaluateRunningProcessesAsync(new[] { "notepad" });
        Assert.Equal(0, pauseCalls);
        Assert.Equal(0, resumeCalls);
        Assert.False(coordinator.PausedByUs);
        Assert.True(isPawnPaused);
        Assert.Equal(0, stateChanges);
    }

    [Fact]
    public async Task AntiCheat_EvaluateRunningProcesses_ClearsPausedByUsWithoutResumingWhenUserManuallyResumed()
    {
        bool isPawnPaused = false;
        int pauseCalls = 0;
        int resumeCalls = 0;
        int stateChanges = 0;

        using var cts = new CancellationTokenSource();
        using var coordinator = new AntiCheatCoordinator(
            cts.Token,
            onStateChanged: () => stateChanges++,
            isEnabled: () => true,
            getProcessList: () => "vgc",
            isPawnPaused: () => isPawnPaused,
            pausePawnAsync: () =>
            {
                pauseCalls++;
                isPawnPaused = true;
                return Task.CompletedTask;
            },
            resumePawnAsync: () =>
            {
                resumeCalls++;
                isPawnPaused = false;
                return Task.CompletedTask;
            });

        await coordinator.EvaluateRunningProcessesAsync(new[] { "vgc" });
        Assert.Equal(1, pauseCalls);
        Assert.True(coordinator.PausedByUs);
        Assert.Equal(1, stateChanges);

        // Simulate user manually resuming PawnIO while anti-cheat is still running.
        isPawnPaused = false;

        await coordinator.EvaluateRunningProcessesAsync(new[] { "notepad" });
        Assert.False(coordinator.PausedByUs);
        Assert.Equal(0, resumeCalls);
        Assert.Equal(1, stateChanges);
    }

    [Fact]
    public async Task AntiCheat_PushWatcherLifecycle_HandlesEventsAndActivatesFallbackOnRestartFailed()
    {
        var watcher = new FakeAntiCheatProcessWatcher(startResult: true);
        bool isPawnPaused = false;
        int pauseCalls = 0;
        int resumeCalls = 0;
        TaskCompletionSource? stateSignal = null;

        using var cts = new CancellationTokenSource();
        using var coordinator = new AntiCheatCoordinator(
            cts.Token,
            onStateChanged: () => stateSignal?.TrySetResult(),
            isEnabled: () => true,
            getProcessList: () => "vgc, VALORANT-Win64-Shipping",
            isPawnPaused: () => isPawnPaused,
            pausePawnAsync: () =>
            {
                Interlocked.Increment(ref pauseCalls);
                isPawnPaused = true;
                return Task.CompletedTask;
            },
            resumePawnAsync: () =>
            {
                Interlocked.Increment(ref resumeCalls);
                isPawnPaused = false;
                return Task.CompletedTask;
            },
            watcherFactory: () => watcher,
            snapshotProcesses: Array.Empty<string>,
            fallbackInitialDelayMs: 60_000,
            fallbackIntervalMs: 60_000);

        coordinator.Start();

        Assert.False(coordinator.IsFallbackPollingActive);
        Assert.False(watcher.Disposed);
        Assert.Equal(new[] { "vgc.exe", "VALORANT-Win64-Shipping.exe" }, watcher.StartedExecutables);

        // Drain the initial startup evaluation before mutating RunningNames.
        await watcher.WaitForRunningNamesReadAsync(1);
        await coordinator.EvaluateRunningProcessesAsync(Array.Empty<string>());

        stateSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        watcher.SetRunningNames("vgc");
        watcher.RaiseProcessChanged("vgc", started: true, pid: 4242);
        await stateSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(coordinator.PausedByUs);
        Assert.Equal(1, Volatile.Read(ref pauseCalls));
        Assert.Equal(0, Volatile.Read(ref resumeCalls));

        stateSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        watcher.SetRunningNames();
        watcher.RaiseResynced();
        await stateSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(coordinator.PausedByUs);
        Assert.Equal(1, Volatile.Read(ref resumeCalls));
        Assert.False(coordinator.IsFallbackPollingActive);

        watcher.RaiseRestartFailed();
        Assert.True(watcher.Disposed);
        Assert.True(coordinator.IsFallbackPollingActive);
    }

    [Fact]
    public void AntiCheat_WhenWatcherStartFails_ActivatesFallbackAndStopsCleanlyWhenDisabledViaAppEvents()
    {
        bool enabled = true;
        int factoryCalls = 0;
        FakeAntiCheatProcessWatcher? lastWatcher = null;

        using var cts = new CancellationTokenSource();
        var coordinator = new AntiCheatCoordinator(
            cts.Token,
            isEnabled: () => enabled,
            getProcessList: () => "vgc",
            isPawnPaused: () => false,
            pausePawnAsync: () => Task.CompletedTask,
            resumePawnAsync: () => Task.CompletedTask,
            watcherFactory: () =>
            {
                factoryCalls++;
                lastWatcher = new FakeAntiCheatProcessWatcher(startResult: false);
                return lastWatcher;
            },
            snapshotProcesses: Array.Empty<string>,
            fallbackInitialDelayMs: 60_000,
            fallbackIntervalMs: 60_000);

        try
        {
            coordinator.Start();

            Assert.Equal(1, factoryCalls);
            Assert.NotNull(lastWatcher);
            Assert.True(lastWatcher!.Disposed);
            Assert.True(coordinator.IsFallbackPollingActive);

            var firstWatcher = lastWatcher;
            AppEvents.RaiseSettingsImported();

            Assert.Equal(2, factoryCalls);
            Assert.NotSame(firstWatcher, lastWatcher);
            Assert.True(firstWatcher!.Disposed);
            Assert.True(lastWatcher!.Disposed);
            Assert.True(coordinator.IsFallbackPollingActive);

            enabled = false;
            AppEvents.RaiseAutoAntiCheatChanged();

            Assert.False(coordinator.IsFallbackPollingActive);
            Assert.Equal(2, factoryCalls);
        }
        finally
        {
            coordinator.Dispose();
        }

        // Verify Dispose unsubscribed from global AppEvents.
        enabled = true;
        AppEvents.RaiseAutoAntiCheatChanged();
        AppEvents.RaiseSettingsImported();
        Assert.Equal(2, factoryCalls);
    }

    [Fact]
    public async Task AntiCheat_Dispose_IsIdempotentAndLeavesGateIntactAfterCancel()
    {
        using var cts = new CancellationTokenSource();
        var coordinator = new AntiCheatCoordinator(cts.Token, isEnabled: () => false);
        coordinator.Start();

        cts.Cancel();
        coordinator.Dispose();
        coordinator.Dispose();

        Assert.True(coordinator.TryAcquireAndReleaseGateAfterDispose());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            coordinator.EvaluateRunningProcessesAsync(new[] { "vgc" }));

        using var activeCts = new CancellationTokenSource();
        int pauseCalls = 0;
        var disposedOnly = new AntiCheatCoordinator(
            activeCts.Token,
            isEnabled: () => true,
            getProcessList: () => "vgc",
            isPawnPaused: () => false,
            pausePawnAsync: () =>
            {
                pauseCalls++;
                return Task.CompletedTask;
            });

        disposedOnly.Dispose();
        await disposedOnly.EvaluateRunningProcessesAsync(new[] { "vgc" });
        Assert.Equal(0, pauseCalls);
    }

    // -------------------------------------------------------------------------
    // PreviewStateFactory
    // -------------------------------------------------------------------------

    [Fact]
    public void PreviewStateFactory_Create_AmdNitroOrange_ProducesExpectedHardwareAndAmdTelemetry()
    {
        var state = PreviewStateFactory.Create(PreviewHardwareProfile.AmdNitroOrange);

        Assert.Equal("Nitro ANV16-41", state.ModelName);
        Assert.Equal("Ryzen 7 8845HS", state.CpuName);
        Assert.Equal("RTX 4050", state.GpuName);
        Assert.Equal("Radeon 780M", state.IgpuName);
        Assert.True(state.HasNvidiaGpu);
        Assert.False(state.IsAdvancedOptimus);
        Assert.True(state.IsAmdCpu);
        Assert.False(state.IsIntelCpu);
        Assert.False(state.IsPredator);
        Assert.True(state.IsAcPower);
        Assert.Equal(PowerProfile.Performance, state.CurrentProfile);
        Assert.Equal(new[] { 60, 165 }, state.SupportedRefreshRates);
        Assert.Equal(165, state.CurrentRefreshHz);
        Assert.Equal(new[] { 0, 25, 50, 75, 100 }, state.KeyboardBrightnessSteps);
        Assert.Equal(75, state.KeyboardBrightness);
        Assert.False(state.IsRgbKeyboard);
        Assert.False(state.RgbEffectsWritable);
        Assert.False(state.CoolBoostSupported);
        Assert.False(state.CoolBoostEnabled);
        Assert.True(state.CalibrationSupported);
        Assert.True(state.GpuMuxSupported);
        Assert.Equal(GpuMuxMode.Hybrid, state.CurrentMuxMode);
        Assert.True(state.LcdOverdriveSupported);
        Assert.True(state.LcdOverdriveEnabled);
        Assert.True(state.DtsAvailable);
        Assert.Equal("APO4-Game3", state.CurrentDtsPreset);

        Assert.Equal(PawnIoDriverState.Running, state.Telemetry.PawnState);
        Assert.True(state.Telemetry.GpuSleepingD3);
        Assert.Null(state.Telemetry.GpuWatts);
        Assert.Equal(8, state.Telemetry.IgpuLoadPct);
        Assert.Equal(420, state.Telemetry.IgpuVramUsedMb);
        Assert.Equal(1.11, state.Telemetry.CpuVcoreV);
        Assert.Equal(45.0, state.Telemetry.PmStapmW);
        Assert.Equal(50.0, state.Telemetry.PmSlowW);
        Assert.Equal(58.0, state.Telemetry.PmFastW);
        Assert.Null(state.Telemetry.IntelPl1W);
        Assert.Null(state.Telemetry.IntelPl2W);
        Assert.Null(state.Telemetry.ActiveAppProfileName);
    }

    [Fact]
    public void PreviewStateFactory_Create_IntelNitroRgbRed_ProducesExpectedHardwareAndIntelTelemetry()
    {
        var state = PreviewStateFactory.Create(PreviewHardwareProfile.IntelNitroRgbRed);

        Assert.Equal("Nitro AN515-58", state.ModelName);
        Assert.Equal("Core i7-12700H", state.CpuName);
        Assert.Equal("RTX 3070 Ti", state.GpuName);
        Assert.Equal("Iris Xe", state.IgpuName);
        Assert.True(state.HasNvidiaGpu);
        Assert.False(state.IsAdvancedOptimus);
        Assert.False(state.IsAmdCpu);
        Assert.True(state.IsIntelCpu);
        Assert.False(state.IsPredator);
        Assert.True(state.IsAcPower);
        Assert.Equal(PowerProfile.Performance, state.CurrentProfile);
        Assert.Equal(new[] { 60, 144 }, state.SupportedRefreshRates);
        Assert.Equal(144, state.CurrentRefreshHz);
        Assert.Equal(new[] { 0, 25, 50, 75, 100 }, state.KeyboardBrightnessSteps);
        Assert.Equal(75, state.KeyboardBrightness);
        Assert.True(state.IsRgbKeyboard);
        Assert.True(state.RgbEffectsWritable);
        Assert.Equal(KeyboardEffect.Breathing, state.CurrentRgbEffect);
        Assert.Equal(NTheme.NitroRedAccent, state.CurrentRgbColor);
        Assert.Equal(100, state.RgbBrightness);
        Assert.True(state.CoolBoostSupported);
        Assert.True(state.CoolBoostEnabled);
        Assert.True(state.CalibrationSupported);
        Assert.True(state.GpuMuxSupported);
        Assert.Equal(GpuMuxMode.Hybrid, state.CurrentMuxMode);
        Assert.True(state.LcdOverdriveSupported);
        Assert.True(state.LcdOverdriveEnabled);
        Assert.True(state.DtsAvailable);
        Assert.Equal("APO4-Automatic", state.CurrentDtsPreset);

        Assert.Equal(PawnIoDriverState.Running, state.Telemetry.PawnState);
        Assert.False(state.Telemetry.GpuSleepingD3);
        Assert.Equal(42.0, state.Telemetry.GpuWatts);
        Assert.Equal(38, state.Telemetry.GpuLoadPct);
        Assert.Equal(1620, state.Telemetry.GpuClockMhz);
        Assert.Equal(45, state.Telemetry.IntelPl1W);
        Assert.Equal(80, state.Telemetry.IntelPl2W);
        Assert.Equal(65, state.Telemetry.IntelAskPl1W);
        Assert.Equal(115, state.Telemetry.IntelAskPl2W);
        Assert.Null(state.Telemetry.CpuVcoreV);
        Assert.Null(state.Telemetry.PmStapmW);
        Assert.Null(state.Telemetry.ActiveAppProfileName);
    }

    [Fact]
    public void PreviewStateFactory_Create_PredatorBlue_ProducesExpectedHardwareAndActiveAppTelemetry()
    {
        var state = PreviewStateFactory.Create(PreviewHardwareProfile.PredatorBlue);

        Assert.Equal("Predator PHN16-72", state.ModelName);
        Assert.Equal("Core i9-14900HX", state.CpuName);
        Assert.Equal("RTX 4070", state.GpuName);
        Assert.Equal("Intel UHD", state.IgpuName);
        Assert.True(state.HasNvidiaGpu);
        Assert.True(state.IsAdvancedOptimus);
        Assert.False(state.IsAmdCpu);
        Assert.True(state.IsIntelCpu);
        Assert.True(state.IsPredator);
        Assert.True(state.IsAcPower);
        Assert.Equal(PowerProfile.Turbo, state.CurrentProfile);
        Assert.Equal(new[] { 60, 240 }, state.SupportedRefreshRates);
        Assert.Equal(240, state.CurrentRefreshHz);
        Assert.Equal(new[] { 0, 25, 50, 75, 100 }, state.KeyboardBrightnessSteps);
        Assert.Equal(75, state.KeyboardBrightness);
        Assert.True(state.IsRgbKeyboard);
        Assert.True(state.RgbEffectsWritable);
        Assert.Equal(KeyboardEffect.Wave, state.CurrentRgbEffect);
        Assert.Equal(NTheme.PredatorBlueAccent, state.CurrentRgbColor);
        Assert.Equal(100, state.RgbBrightness);
        Assert.False(state.CoolBoostSupported);
        Assert.False(state.CoolBoostEnabled);
        Assert.True(state.CalibrationSupported);
        Assert.False(state.GpuMuxSupported);
        Assert.True(state.LcdOverdriveSupported);
        Assert.True(state.LcdOverdriveEnabled);
        Assert.True(state.DtsAvailable);
        Assert.Equal("APO4-Game3", state.CurrentDtsPreset);

        Assert.Equal(PawnIoDriverState.Running, state.Telemetry.PawnState);
        Assert.False(state.Telemetry.GpuSleepingD3);
        Assert.Equal(88.0, state.Telemetry.GpuWatts);
        Assert.Equal(76, state.Telemetry.GpuLoadPct);
        Assert.Equal(2340, state.Telemetry.GpuClockMhz);
        Assert.Equal("Cyberpunk2077.exe", state.Telemetry.ActiveAppProfileName);
        Assert.Equal(55, state.Telemetry.IntelPl1W);
        Assert.Equal(110, state.Telemetry.IntelPl2W);
        Assert.Equal(90, state.Telemetry.IntelAskPl1W);
        Assert.Equal(157, state.Telemetry.IntelAskPl2W);
        Assert.Null(state.Telemetry.CpuVcoreV);
    }

    [Fact]
    public void PreviewStateFactory_Create_IgpuOnly_ProducesDcStateFallbackBrightnessAndNotInstalledPawn()
    {
        var state = PreviewStateFactory.Create(PreviewHardwareProfile.IgpuOnly);

        Assert.Equal("Nitro V 15 (iGPU)", state.ModelName);
        Assert.Equal("Ryzen 5 7535HS", state.CpuName);
        Assert.Equal("Radeon 660M", state.GpuName);
        Assert.Equal("Radeon 660M", state.IgpuName);
        Assert.False(state.HasNvidiaGpu);
        Assert.False(state.IsAdvancedOptimus);
        Assert.True(state.IsAmdCpu);
        Assert.False(state.IsIntelCpu);
        Assert.False(state.IsPredator);
        Assert.False(state.IsAcPower);
        Assert.Equal(PowerProfile.Balanced, state.CurrentProfile);
        Assert.Equal(new[] { 60 }, state.SupportedRefreshRates);
        Assert.Equal(60, state.CurrentRefreshHz);
        Assert.Equal(new[] { 0, 50, 100 }, state.KeyboardBrightnessSteps);
        Assert.Equal(100, state.KeyboardBrightness);
        Assert.False(state.IsRgbKeyboard);
        Assert.False(state.RgbEffectsWritable);
        Assert.False(state.CoolBoostSupported);
        Assert.False(state.CalibrationSupported);
        Assert.False(state.GpuMuxSupported);
        Assert.False(state.LcdOverdriveSupported);
        Assert.False(state.LcdOverdriveEnabled);
        Assert.False(state.DtsAvailable);

        Assert.Equal(PawnIoDriverState.NotInstalled, state.Telemetry.PawnState);
        Assert.False(state.Telemetry.IsAcPower);
        Assert.Equal(76, state.Telemetry.BatteryPct);
        Assert.Equal(11.4, state.Telemetry.BatteryRateW);
        Assert.True(state.Telemetry.GpuSleepingD3);
        Assert.Null(state.Telemetry.GpuWatts);
        Assert.Equal(12, state.Telemetry.IgpuLoadPct);
        Assert.Null(state.Telemetry.CpuVcoreV);
        Assert.Null(state.Telemetry.IntelPl1W);
        Assert.Null(state.Telemetry.ActiveAppProfileName);
    }

    [Theory]
    [InlineData(PreviewHardwareProfile.AmdNitroOrange, true, new[] { PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Performance, PowerProfile.Turbo })]
    [InlineData(PreviewHardwareProfile.AmdNitroOrange, false, new[] { PowerProfile.Eco, PowerProfile.Quiet, PowerProfile.Balanced })]
    [InlineData(PreviewHardwareProfile.IntelNitroRgbRed, true, new[] { PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Performance })]
    [InlineData(PreviewHardwareProfile.IntelNitroRgbRed, false, new[] { PowerProfile.Quiet, PowerProfile.Balanced })]
    [InlineData(PreviewHardwareProfile.PredatorBlue, true, new[] { PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Performance, PowerProfile.Turbo })]
    [InlineData(PreviewHardwareProfile.PredatorBlue, false, new[] { PowerProfile.Eco, PowerProfile.Quiet, PowerProfile.Balanced })]
    [InlineData(PreviewHardwareProfile.IgpuOnly, true, new[] { PowerProfile.Eco, PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Performance })]
    [InlineData(PreviewHardwareProfile.IgpuOnly, false, new[] { PowerProfile.Eco, PowerProfile.Quiet, PowerProfile.Balanced })]
    public void PreviewStateFactory_GetAllowedModes_MatchesEnginePreviewModeForAllProfilesAndPowerSources(
        PreviewHardwareProfile profile,
        bool isAc,
        PowerProfile[] expected)
    {
        var factoryModes = PreviewStateFactory.GetAllowedModes(profile, isAc);
        Assert.Equal(expected, factoryModes);

        using var engine = new NHelperEngine(previewMode: true, profile);
        Assert.Equal(expected, engine.GetAllowedModes(isAc));
    }

    // -------------------------------------------------------------------------
    // AppProfileCoordinator / AppPreRuleSnapshot
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(RefreshMode.Auto, 165)]
    [InlineData(RefreshMode.Fixed, 144)]
    public async Task AppProfileCoordinator_ActivateAndExit_CapturesSnapshotAppliesOverridesAndRollsBackSymmetrically(
        RefreshMode initialRefreshMode,
        int initialRefreshHz)
    {
        var host = new FakeAppProfileHost
        {
            IsPreviewMode = false,
            IsAmdCpu = true,
            LcdOverdriveSupported = true,
            DtsAvailable = true,
            CurrentProfile = PowerProfile.Quiet,
            CurrentFanMode = AppFanMode.Custom,
            WinKeyLocked = false,
            LcdOverdriveEnabled = true,
            CurrentDtsPreset = "APO4-Automatic",
            CurrentRefreshMode = initialRefreshMode,
            CurrentRefreshHz = initialRefreshHz
        };

        var scene = new Scene
        {
            Id = "gaming-scene",
            Name = "Gaming",
            SetProfile = true,
            Profile = PowerProfile.Turbo,
            SetFan = true,
            Fan = AppFanMode.Max,
            SetAudio = true,
            Audio = "APO4-Game3"
        };

        var rules = new List<AppProfileRule>
        {
            new()
            {
                Executable = "Cyberpunk2077.exe",
                DisplayName = "Cyberpunk 2077",
                SceneId = "gaming-scene",
                RefreshHz = 60,
                LcdOverdrive = false,
                WinKeyLock = true,
                AmdSmuPreset = "Max",
                Enabled = true
            }
        };

        var persisted = new List<string?>();
        using var cts = new CancellationTokenSource();
        using var coordinator = new AppProfileCoordinator(
            host,
            cts.Token,
            isEnabled: () => true,
            loadRules: () => rules,
            findScene: id => id == scene.Id ? scene : null,
            persistActiveRule: name => persisted.Add(name));

        await coordinator.EvaluateRunningProcessesAsync(
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Cyberpunk2077" });

        var expectedSnapshot = new AppPreRuleSnapshot(
            Profile: PowerProfile.Quiet,
            FanMode: AppFanMode.Custom,
            WinKeyLocked: false,
            LcdOverdriveEnabled: true,
            CurrentDtsPreset: "APO4-Automatic",
            RefreshMode: initialRefreshMode,
            RefreshHz: initialRefreshHz);

        Assert.Equal(expectedSnapshot, coordinator.PreRuleSnapshot);
        Assert.Equal("Cyberpunk2077.exe", coordinator.ActiveAppRuleExe);
        Assert.Equal(new string?[] { "Cyberpunk 2077" }, persisted);

        Assert.Equal(PowerProfile.Turbo, host.CurrentProfile);
        Assert.Equal(AppFanMode.Max, host.CurrentFanMode);
        Assert.Equal("APO4-Game3", host.CurrentDtsPreset);
        Assert.Equal(60, host.CurrentRefreshHz);
        Assert.False(host.LcdOverdriveEnabled);
        Assert.True(host.WinKeyLocked);
        Assert.Equal(new[] { ("Max", "app:Cyberpunk2077") }, host.TryApplySmuCalls);
        Assert.Equal(1, host.NotifyStateChangedCalls);

        // Process exits -> symmetric rollback.
        await coordinator.EvaluateRunningProcessesAsync(
            new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        Assert.Null(coordinator.ActiveAppRuleExe);
        Assert.Null(coordinator.PreRuleSnapshot);
        Assert.Equal(new string?[] { "Cyberpunk 2077", null }, persisted);

        Assert.Equal(PowerProfile.Quiet, host.CurrentProfile);
        Assert.Equal(AppFanMode.Custom, host.CurrentFanMode);
        Assert.False(host.WinKeyLocked);
        Assert.True(host.LcdOverdriveEnabled);
        Assert.Equal("APO4-Automatic", host.CurrentDtsPreset);
        Assert.Equal(initialRefreshMode, host.CurrentRefreshMode);
        Assert.Equal(initialRefreshHz, host.CurrentRefreshHz);
        Assert.Equal(new[] { PowerProfile.Quiet }, host.RestoreDefaultSmuCalls);

        if (initialRefreshMode == RefreshMode.Fixed)
        {
            Assert.Equal(new[] { initialRefreshHz }, host.SetRefreshFixedCalls);
            Assert.Empty(host.RestoreRefreshCalls);
        }
        else
        {
            Assert.Empty(host.SetRefreshFixedCalls);
            Assert.Equal(new[] { (RefreshMode.Auto, initialRefreshHz) }, host.RestoreRefreshCalls);
        }

        Assert.Equal(2, host.NotifyStateChangedCalls);
    }

    [Fact]
    public async Task AppProfileCoordinator_DirectSwitchFromRuleAToRuleB_PreservesOriginalSnapshotAndRollsBackOnExit()
    {
        var host = new FakeAppProfileHost
        {
            IsPreviewMode = false,
            IsAmdCpu = true,
            LcdOverdriveSupported = true,
            DtsAvailable = true,
            CurrentProfile = PowerProfile.Balanced,
            CurrentFanMode = AppFanMode.Auto,
            WinKeyLocked = false,
            LcdOverdriveEnabled = false,
            CurrentDtsPreset = "APO4-Automatic",
            CurrentRefreshMode = RefreshMode.Auto,
            CurrentRefreshHz = 165
        };

        var rules = new List<AppProfileRule>
        {
            new()
            {
                Executable = "gameA.exe",
                DisplayName = "Game A",
                Profile = PowerProfile.Performance,
                RefreshHz = 60,
                LcdOverdrive = true,
                WinKeyLock = true,
                AmdSmuPreset = "Balanced",
                Enabled = true
            },
            new()
            {
                Executable = "gameB.exe",
                DisplayName = "Game B",
                Profile = PowerProfile.Turbo,
                RefreshHz = 0,
                LcdOverdrive = false,
                WinKeyLock = false,
                AmdSmuPreset = "",
                Enabled = true
            }
        };

        var persisted = new List<string?>();
        using var cts = new CancellationTokenSource();
        using var coordinator = new AppProfileCoordinator(
            host,
            cts.Token,
            isEnabled: () => true,
            loadRules: () => rules,
            findScene: _ => null,
            persistActiveRule: name => persisted.Add(name));

        var expectedOriginal = new AppPreRuleSnapshot(
            PowerProfile.Balanced,
            AppFanMode.Auto,
            WinKeyLocked: false,
            LcdOverdriveEnabled: false,
            "APO4-Automatic",
            RefreshMode.Auto,
            165);

        // Activate Rule A.
        await coordinator.EvaluateRunningProcessesAsync(
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "gameA" });

        Assert.Equal("gameA.exe", coordinator.ActiveAppRuleExe);
        Assert.Equal(expectedOriginal, coordinator.PreRuleSnapshot);
        Assert.Equal(PowerProfile.Performance, host.CurrentProfile);
        Assert.Equal(60, host.CurrentRefreshHz);
        Assert.True(host.LcdOverdriveEnabled);
        Assert.True(host.WinKeyLocked);

        // Re-evaluating same active rule is a no-op.
        await coordinator.EvaluateRunningProcessesAsync(
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "gameA" });
        Assert.Equal(1, host.NotifyStateChangedCalls);
        Assert.Single(host.SetPowerModeCalls);

        // Switch directly from Rule A to Rule B without exiting to idle first.
        await coordinator.EvaluateRunningProcessesAsync(
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "gameB" });

        Assert.Equal("gameB.exe", coordinator.ActiveAppRuleExe);
        Assert.Equal(expectedOriginal, coordinator.PreRuleSnapshot);
        Assert.Equal(PowerProfile.Turbo, host.CurrentProfile);
        Assert.False(host.LcdOverdriveEnabled);
        Assert.Equal(new string?[] { "Game A", "Game B" }, persisted);

        // Exit Rule B -> rolls back to pre-Rule-A original snapshot, including refresh & SMU touched by Rule A.
        await coordinator.EvaluateRunningProcessesAsync(
            new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        Assert.Null(coordinator.ActiveAppRuleExe);
        Assert.Null(coordinator.PreRuleSnapshot);
        Assert.Equal(new string?[] { "Game A", "Game B", null }, persisted);
        Assert.Equal(PowerProfile.Balanced, host.CurrentProfile);
        Assert.Equal(AppFanMode.Auto, host.CurrentFanMode);
        Assert.False(host.WinKeyLocked);
        Assert.False(host.LcdOverdriveEnabled);
        Assert.Equal("APO4-Automatic", host.CurrentDtsPreset);
        Assert.Equal(RefreshMode.Auto, host.CurrentRefreshMode);
        Assert.Equal(165, host.CurrentRefreshHz);
        Assert.Equal(new[] { (RefreshMode.Auto, 165) }, host.RestoreRefreshCalls);
        Assert.Equal(new[] { PowerProfile.Balanced }, host.RestoreDefaultSmuCalls);
    }

    [Fact]
    public async Task AppProfileCoordinator_RuleWithoutRefreshOrSmu_SkipsRefreshAndSmuRestoreOnExit()
    {
        var host = new FakeAppProfileHost
        {
            IsPreviewMode = false,
            IsAmdCpu = true,
            LcdOverdriveSupported = true,
            DtsAvailable = true,
            CurrentProfile = PowerProfile.Balanced,
            CurrentFanMode = AppFanMode.Auto,
            WinKeyLocked = false,
            LcdOverdriveEnabled = false,
            CurrentDtsPreset = "APO4-Automatic",
            CurrentRefreshMode = RefreshMode.Auto,
            CurrentRefreshHz = 165
        };

        var rules = new List<AppProfileRule>
        {
            new()
            {
                Executable = "editor.exe",
                DisplayName = "Editor",
                Profile = PowerProfile.Performance,
                RefreshHz = 0,
                LcdOverdrive = true,
                WinKeyLock = true,
                AmdSmuPreset = "",
                Enabled = true
            }
        };

        var persisted = new List<string?>();
        using var cts = new CancellationTokenSource();
        using var coordinator = new AppProfileCoordinator(
            host,
            cts.Token,
            isEnabled: () => true,
            loadRules: () => rules,
            findScene: _ => null,
            persistActiveRule: name => persisted.Add(name));

        await coordinator.EvaluateRunningProcessesAsync(
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "editor" });

        Assert.Equal("editor.exe", coordinator.ActiveAppRuleExe);
        Assert.Empty(host.ApplyTemporaryRefreshCalls);
        Assert.Empty(host.TryApplySmuCalls);
        Assert.Equal(PowerProfile.Performance, host.CurrentProfile);
        Assert.True(host.LcdOverdriveEnabled);
        Assert.True(host.WinKeyLocked);

        await coordinator.EvaluateRunningProcessesAsync(
            new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        Assert.Null(coordinator.ActiveAppRuleExe);
        Assert.Null(coordinator.PreRuleSnapshot);
        Assert.Equal(new string?[] { "Editor", null }, persisted);
        Assert.Empty(host.SetRefreshFixedCalls);
        Assert.Empty(host.RestoreRefreshCalls);
        Assert.Empty(host.RestoreDefaultSmuCalls);
        Assert.Equal(PowerProfile.Balanced, host.CurrentProfile);
        Assert.False(host.LcdOverdriveEnabled);
        Assert.False(host.WinKeyLocked);
    }

    [Theory]
    [InlineData(AppFanMode.Auto, AppFanMode.Max)]
    [InlineData(AppFanMode.Custom, AppFanMode.Custom)]
    public async Task AppProfileCoordinator_RestorePreRuleSnapshot_UsesAtomicSetPowerAndFanModeBeforeSmuRestore(
        AppFanMode snapshotFanMode,
        AppFanMode activeRuleFanMode)
    {
        var host = new FakeAppProfileHost
        {
            IsPreviewMode = false,
            IsAmdCpu = true,
            CurrentProfile = PowerProfile.Turbo,
            CurrentFanMode = activeRuleFanMode,
            WinKeyLocked = false,
            LcdOverdriveSupported = false,
            DtsAvailable = false
        };

        using var cts = new CancellationTokenSource();
        using var coordinator = new AppProfileCoordinator(
            host,
            cts.Token,
            isEnabled: () => true,
            loadRules: () => new List<AppProfileRule>(),
            findScene: _ => null,
            persistActiveRule: _ => { });

        var snap = new AppPreRuleSnapshot(
            Profile: PowerProfile.Balanced,
            FanMode: snapshotFanMode,
            WinKeyLocked: false,
            LcdOverdriveEnabled: false,
            CurrentDtsPreset: "APO4-Automatic",
            RefreshMode: RefreshMode.Auto,
            RefreshHz: 165);

        await coordinator.RestorePreRuleSnapshotAsync(snap, restoreRefresh: false, restoreSmu: true);

        Assert.Empty(host.SetPowerModeCalls);
        Assert.Empty(host.SetFanModeCalls);
        Assert.Equal(
            new[] { (PowerProfile.Balanced, snapshotFanMode, true, "app:restore") },
            host.SetPowerAndFanModeCalls);
        Assert.Equal(new[] { PowerProfile.Balanced }, host.RestoreDefaultSmuCalls);
        Assert.Equal(
            new[]
            {
                $"SetPowerAndFanMode:{PowerProfile.Balanced}:{snapshotFanMode}:app:restore",
                $"RestoreDefaultAmdSmu:{PowerProfile.Balanced}"
            },
            host.CallOrder);
        Assert.Equal(PowerProfile.Balanced, host.CurrentProfile);
        Assert.Equal(snapshotFanMode, host.CurrentFanMode);
    }

    [Fact]
    public async Task AppProfileCoordinator_DisposeAndCancel_LeavesGateIntactAndCancelsEvaluations()
    {
        var host = new FakeAppProfileHost();
        var rules = new List<AppProfileRule>
        {
            new() { Executable = "app.exe", DisplayName = "App", Enabled = true }
        };

        using var cts = new CancellationTokenSource();
        var coordinator = new AppProfileCoordinator(
            host,
            cts.Token,
            isEnabled: () => true,
            loadRules: () => rules,
            findScene: _ => null,
            persistActiveRule: _ => { });

        coordinator.Dispose();
        coordinator.Dispose();
        cts.Cancel();

        coordinator.Gate.Wait();
        coordinator.Gate.Release();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            coordinator.EvaluateRunningProcessesAsync(
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "app" }));

        using var activeCts = new CancellationTokenSource();
        var disposedOnly = new AppProfileCoordinator(
            host,
            activeCts.Token,
            isEnabled: () => true,
            loadRules: () => rules,
            findScene: _ => null,
            persistActiveRule: _ => { });

        disposedOnly.Dispose();
        await disposedOnly.EvaluateRunningProcessesAsync(
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "app" });
        Assert.Null(disposedOnly.ActiveAppRuleExe);
        Assert.Empty(host.SetPowerModeCalls);
    }

    [Fact]
    public async Task AntiCheat_PawnIoStateChanged_RePausesImmediatelyWhenActiveAndDoesNotLoopWhenAlreadyPaused()
    {
        bool isPawnPaused = false;
        int pauseCalls = 0;
        TaskCompletionSource? pauseSignal = null;
        var watcher = new FakeAntiCheatProcessWatcher(startResult: true);
        watcher.SetRunningNames("vgc");

        using var cts = new CancellationTokenSource();
        var coordinator = new AntiCheatCoordinator(
            cts.Token,
            isEnabled: () => true,
            getProcessList: () => "vgc",
            isPawnPaused: () => isPawnPaused,
            pausePawnAsync: () =>
            {
                Interlocked.Increment(ref pauseCalls);
                isPawnPaused = true;
                AppEvents.RaisePawnIoStateChanged();
                pauseSignal?.TrySetResult();
                return Task.CompletedTask;
            },
            resumePawnAsync: () =>
            {
                isPawnPaused = false;
                return Task.CompletedTask;
            },
            watcherFactory: () => watcher,
            snapshotProcesses: Array.Empty<string>,
            fallbackInitialDelayMs: 60_000,
            fallbackIntervalMs: 60_000);

        try
        {
            pauseSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            coordinator.Start();
            await pauseSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, Volatile.Read(ref pauseCalls));
            Assert.True(coordinator.PausedByUs);

            // Raising PawnIoStateChanged while already paused must be a no-op (no loop).
            AppEvents.RaisePawnIoStateChanged();
            await Task.Delay(50);
            Assert.Equal(1, Volatile.Read(ref pauseCalls));

            // Simulate user manually resuming PawnIO while anti-cheat is still active.
            isPawnPaused = false;
            pauseSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            AppEvents.RaisePawnIoStateChanged();
            await pauseSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(2, Volatile.Read(ref pauseCalls));
            Assert.True(isPawnPaused);
            Assert.True(coordinator.PausedByUs);
        }
        finally
        {
            coordinator.Dispose();
        }

        // Verify Dispose unsubscribed from PawnIoStateChanged.
        isPawnPaused = false;
        AppEvents.RaisePawnIoStateChanged();
        await Task.Delay(50);
        Assert.Equal(2, Volatile.Read(ref pauseCalls));
    }

    // -------------------------------------------------------------------------
    // NHelperEngine: Curve TOCTOU, Custom Sensor Failsafe, Thermal Floor, Startup
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Engine_SaveAndApplyCurvesAsync_ToctouWhenModeOrProfileChangesWhileWaiting_SkipsHardwareApply(
        bool switchFanModeToAuto)
    {
        int customWrites = 0;
        using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange)
        {
            SkipHostSideEffectsForTest = true,
            SetPowerModeOverrideForTest = _ => Task.CompletedTask,
            SetFansWithSettleOverrideForTest = (_, _, _) => Task.FromResult(true),
            SetCustomFansWithSettleOverrideForTest = (_, _, _, _) =>
            {
                customWrites++;
                return Task.FromResult(true);
            }
        };

        await engine.SetPowerAndFanModeAsync(PowerProfile.Balanced, AppFanMode.Custom, showOsd: false, trigger: "test");
        Assert.Equal(1, customWrites);

        string prevCpuCurve = SettingsManager.Get("CpuCurve_Balanced", "");
        string prevGpuCurve = SettingsManager.Get("GpuCurve_Balanced", "");
        try
        {
            var curve = new List<FanPoint> { new(30, 30), new(100, 100) };
            await engine.PowerGateForTest.WaitAsync();
            Task saveTask;
            try
            {
                saveTask = engine.SaveAndApplyCurvesAsync(PowerProfile.Balanced, curve, curve, activateCustom: false);
                await Task.Delay(30);

                if (switchFanModeToAuto)
                {
                    // Simulate concurrent mode change while SaveAndApplyCurvesAsync was queued on _powerGate.
                    typeof(NHelperEngine)
                        .GetProperty(nameof(NHelperEngine.CurrentFanMode))!
                        .SetValue(engine, AppFanMode.Auto);
                }
                else
                {
                    typeof(NHelperEngine)
                        .GetProperty(nameof(NHelperEngine.CurrentProfile))!
                        .SetValue(engine, PowerProfile.Quiet);
                }
            }
            finally
            {
                engine.PowerGateForTest.Release();
            }

            await saveTask;
            Assert.Equal(1, customWrites);
        }
        finally
        {
            if (string.IsNullOrEmpty(prevCpuCurve)) SettingsManager.Delete("CpuCurve_Balanced");
            else SettingsManager.TrySave("CpuCurve_Balanced", prevCpuCurve);
            if (string.IsNullOrEmpty(prevGpuCurve)) SettingsManager.Delete("GpuCurve_Balanced");
            else SettingsManager.TrySave("GpuCurve_Balanced", prevGpuCurve);
        }
    }

    [Fact]
    public async Task Engine_CustomMode_AntiThrottleDisabled_MissingCpuTicksHoldThenLatchAutoFailsafeAndRecover()
    {
        var customCalls = new List<(int Cpu, int Gpu)>();
        var fanCalls = new List<FanProfile>();
        using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange)
        {
            SkipHostSideEffectsForTest = true,
            SetPowerModeOverrideForTest = _ => Task.CompletedTask,
            SetFansWithSettleOverrideForTest = (fan, _, _) =>
            {
                fanCalls.Add(fan);
                return Task.FromResult(true);
            },
            SetCustomFansWithSettleOverrideForTest = (cpu, gpu, _, _) =>
            {
                customCalls.Add((cpu, gpu));
                return Task.FromResult(true);
            }
        };

        engine.SetAntiThrottle(false, 90);
        await engine.SetPowerAndFanModeAsync(PowerProfile.Balanced, AppFanMode.Custom, showOsd: false, trigger: "test");
        Assert.Single(customCalls);
        Assert.Empty(fanCalls);

        // Tick 1 & Tick 2: invalid CPU temp holds previous fan speed (no lowered speed, no Auto switch).
        await engine.HandleTelemetrySnapshotForTestAsync(engine.Telemetry with { CpuTempC = 0, GpuTempC = 50 });
        await engine.HandleTelemetrySnapshotForTestAsync(engine.Telemetry with { CpuTempC = -5, GpuTempC = 50 });
        Assert.Single(customCalls);
        Assert.Empty(fanCalls);
        Assert.Equal(AppFanMode.Custom, engine.CurrentFanMode);
        Assert.False(engine.IsCustomSensorFaultAutoOverride);
        Assert.Equal(2, engine.CustomMissingCpuTicksForTest);

        // Tick 3: switches hardware fans to Auto failsafe while keeping CurrentFanMode == Custom.
        await engine.HandleTelemetrySnapshotForTestAsync(engine.Telemetry with { CpuTempC = 0, GpuTempC = 50 });
        Assert.Single(customCalls);
        Assert.Equal(new[] { FanProfile.Auto }, fanCalls);
        Assert.Equal(AppFanMode.Custom, engine.CurrentFanMode);
        Assert.True(engine.IsCustomSensorFaultAutoOverride);

        // Tick 4: remains latched in Auto failsafe while CPU sensor stays invalid (no Custom re-entry or spam).
        await engine.HandleTelemetrySnapshotForTestAsync(engine.Telemetry with { CpuTempC = 0, GpuTempC = 50 });
        Assert.Single(customCalls);
        Assert.Single(fanCalls);
        Assert.True(engine.IsCustomSensorFaultAutoOverride);

        // Tick 5: valid CPU temp restores Custom curve cleanly.
        await engine.HandleTelemetrySnapshotForTestAsync(engine.Telemetry with { CpuTempC = 72, GpuTempC = 50 });
        Assert.Equal(2, customCalls.Count);
        Assert.Single(fanCalls);
        Assert.False(engine.IsCustomSensorFaultAutoOverride);
        Assert.Equal(0, engine.CustomMissingCpuTicksForTest);
    }

    [Fact]
    public async Task Engine_CustomMode_AntiThrottleEnabled_HoldPreviousPreservesBoostAcrossTransientDropouts()
    {
        long nowMs = 100_000;
        var customCalls = new List<(int Cpu, int Gpu)>();
        var fanCalls = new List<FanProfile>();
        using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange)
        {
            SkipHostSideEffectsForTest = true,
            TickCountMsProviderForTest = () => nowMs,
            SetPowerModeOverrideForTest = _ => Task.CompletedTask,
            SetFansWithSettleOverrideForTest = (fan, _, _) =>
            {
                fanCalls.Add(fan);
                return Task.FromResult(true);
            },
            SetCustomFansWithSettleOverrideForTest = (cpu, gpu, _, _) =>
            {
                customCalls.Add((cpu, gpu));
                return Task.FromResult(true);
            }
        };

        engine.SetAntiThrottle(true, 95);
        await engine.SetPowerAndFanModeAsync(PowerProfile.Balanced, AppFanMode.Custom, showOsd: false, trigger: "test");
        nowMs += NHelperEngine.AntiThrottleModeSwitchGraceMs;

        // 3 consecutive hot ticks satisfy engage dwell and boost to 100% CPU fan.
        var hotSnapshot = engine.Telemetry with { CpuTempC = 89, GpuTempC = 50, GpuSleepingD3 = true };
        for (int i = 0; i < AntiThrottleController.RequiredEngageTicks; i++)
            await engine.HandleTelemetrySnapshotForTestAsync(hotSnapshot);
        Assert.Equal(100, customCalls[^1].Cpu);
        int countAfterHot = customCalls.Count;

        // Ticks 1-2 missing CPU temp hold previous boost (do not drop speed or switch to Auto).
        await engine.HandleTelemetrySnapshotForTestAsync(engine.Telemetry with { CpuTempC = 0, GpuTempC = 50 });
        await engine.HandleTelemetrySnapshotForTestAsync(engine.Telemetry with { CpuTempC = 0, GpuTempC = 50 });
        Assert.Equal(countAfterHot, customCalls.Count);
        Assert.Empty(fanCalls);

        // Tick 3 triggers Auto failsafe.
        await engine.HandleTelemetrySnapshotForTestAsync(engine.Telemetry with { CpuTempC = 0, GpuTempC = 50 });
        Assert.Equal(new[] { FanProfile.Auto }, fanCalls);
        Assert.Equal(AppFanMode.Custom, engine.CurrentFanMode);
    }

    [Fact]
    public async Task Engine_CustomMode_ThermalFloor_Enforces85At95And100At98EvenWithAntiThrottleOff()
    {
        var customCalls = new List<(int Cpu, int Gpu)>();
        using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange)
        {
            SkipHostSideEffectsForTest = true,
            SetPowerModeOverrideForTest = _ => Task.CompletedTask,
            SetFansWithSettleOverrideForTest = (_, _, _) => Task.FromResult(true),
            SetCustomFansWithSettleOverrideForTest = (cpu, gpu, _, _) =>
            {
                customCalls.Add((cpu, gpu));
                return Task.FromResult(true);
            }
        };

        string prevCpuCurve = SettingsManager.Get("CpuCurve_Balanced", "");
        string prevGpuCurve = SettingsManager.Get("GpuCurve_Balanced", "");
        try
        {
            engine.SetAntiThrottle(false, 90);
            await engine.SetPowerModeAsync(PowerProfile.Balanced, showOsd: false, trigger: "test");
            var lowCurve = new List<FanPoint> { new(30, 30), new(100, 40) };
            await engine.SaveAndApplyCurvesAsync(PowerProfile.Balanced, lowCurve, lowCurve, activateCustom: true);

            // 90 C (e.g. Ryzen spike): untouched by thermal floor -> stays at curve's <= 40%
            await engine.HandleTelemetrySnapshotForTestAsync(engine.Telemetry with { CpuTempC = 90, GpuTempC = 50, GpuSleepingD3 = true });
            Assert.True(customCalls[^1].Cpu <= 40);

            // 95 C -> enforced >= 85%
            await engine.HandleTelemetrySnapshotForTestAsync(engine.Telemetry with { CpuTempC = 95, GpuTempC = 50, GpuSleepingD3 = true });
            Assert.Equal(85, customCalls[^1].Cpu);

            // 98 C -> enforced 100%
            await engine.HandleTelemetrySnapshotForTestAsync(engine.Telemetry with { CpuTempC = 98, GpuTempC = 50, GpuSleepingD3 = true });
            Assert.Equal(100, customCalls[^1].Cpu);
        }
        finally
        {
            if (string.IsNullOrEmpty(prevCpuCurve)) SettingsManager.Delete("CpuCurve_Balanced");
            else SettingsManager.TrySave("CpuCurve_Balanced", prevCpuCurve);
            if (string.IsNullOrEmpty(prevGpuCurve)) SettingsManager.Delete("GpuCurve_Balanced");
            else SettingsManager.TrySave("GpuCurve_Balanced", prevGpuCurve);
        }
    }

    [Fact]
    public async Task Engine_CustomMode_GpuSleepingD3WithZeroTemp_DoesNotTriggerSensorFault()
    {
        var customCalls = new List<(int Cpu, int Gpu)>();
        var fanCalls = new List<FanProfile>();
        using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange)
        {
            SkipHostSideEffectsForTest = true,
            SetPowerModeOverrideForTest = _ => Task.CompletedTask,
            SetFansWithSettleOverrideForTest = (fan, _, _) =>
            {
                fanCalls.Add(fan);
                return Task.FromResult(true);
            },
            SetCustomFansWithSettleOverrideForTest = (cpu, gpu, _, _) =>
            {
                customCalls.Add((cpu, gpu));
                return Task.FromResult(true);
            }
        };

        await engine.SetPowerAndFanModeAsync(PowerProfile.Balanced, AppFanMode.Custom, showOsd: false, trigger: "test");
        customCalls.Clear();

        for (int i = 0; i < 5; i++)
        {
            await engine.HandleTelemetrySnapshotForTestAsync(
                engine.Telemetry with { CpuTempC = 65, GpuTempC = 0, GpuSleepingD3 = true });
        }

        Assert.Equal(5, customCalls.Count);
        Assert.Empty(fanCalls);
        Assert.False(engine.IsCustomSensorFaultAutoOverride);
    }

    [Fact]
    public async Task Engine_StartupPipeline_PreservesSavedLastPowerProfileOverEcMode()
    {
        var appliedModes = new List<PowerProfile>();
        using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange)
        {
            SkipHostSideEffectsForTest = true,
            HasSavedPowerProfileForTest = true,
            GetEcPowerModeOverrideForTest = () => PowerProfile.Balanced,
            ClampModeOverrideForTest = (p, _) => p,
            SetPowerModeOverrideForTest = p =>
            {
                appliedModes.Add(p);
                return Task.CompletedTask;
            },
            SetFansWithSettleOverrideForTest = (_, _, _) => Task.FromResult(true)
        };

        typeof(NHelperEngine)
            .GetProperty(nameof(NHelperEngine.CurrentProfile))!
            .SetValue(engine, PowerProfile.Performance);

        await engine.RunStartupPipelineForTestAsync();

        Assert.Equal(PowerProfile.Performance, engine.CurrentProfile);
        Assert.Equal(new[] { PowerProfile.Performance }, appliedModes);
    }

    [Theory]
    [InlineData(true, PowerProfile.Performance, false, PowerProfile.Performance)]
    [InlineData(false, PowerProfile.Balanced, false, PowerProfile.Balanced)]
    [InlineData(false, PowerProfile.Balanced, true, PowerProfile.Balanced)]
    public async Task Engine_StartupPipeline_UsesEcPowerModeWhenLastPowerProfileAbsent_AndHandlesEcReadFailure(
        bool hasEcMode,
        PowerProfile ecModeValue,
        bool ecThrows,
        PowerProfile expectedApplied)
    {
        var appliedModes = new List<PowerProfile>();
        using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange)
        {
            SkipHostSideEffectsForTest = true,
            HasSavedPowerProfileForTest = false,
            GetEcPowerModeOverrideForTest = () =>
            {
                if (ecThrows) throw new InvalidOperationException("EC read error");
                return hasEcMode ? ecModeValue : null;
            },
            ClampModeOverrideForTest = (p, _) => p,
            SetPowerModeOverrideForTest = p =>
            {
                appliedModes.Add(p);
                return Task.CompletedTask;
            },
            SetFansWithSettleOverrideForTest = (_, _, _) => Task.FromResult(true)
        };

        // Balanced is the default when LastPowerProfile is absent.
        typeof(NHelperEngine)
            .GetProperty(nameof(NHelperEngine.CurrentProfile))!
            .SetValue(engine, PowerProfile.Balanced);

        await engine.RunStartupPipelineForTestAsync();

        Assert.Equal(expectedApplied, engine.CurrentProfile);
        Assert.Equal(new[] { expectedApplied }, appliedModes);
    }

    [Fact]
    public async Task Engine_StartupPipeline_StateChangedSubscriberException_IsCaughtSafely()
    {
        using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange)
        {
            SkipHostSideEffectsForTest = true,
            HasSavedPowerProfileForTest = true,
            SetPowerModeOverrideForTest = _ => Task.CompletedTask,
            SetFansWithSettleOverrideForTest = (_, _, _) => Task.FromResult(true)
        };

        int calls = 0;
        engine.StateChanged += () =>
        {
            calls++;
            throw new InvalidOperationException("subscriber failed");
        };

        await engine.RunStartupPipelineForTestAsync();
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task SecondaryProbe_NullLcdOverdrive_LeavesLcdOverdriveUnsupported()
    {
        using var engine = NHelperEngine.CreateUninitializedForTest();

        // Fail-closed default before probe completes
        Assert.False(engine.LcdOverdriveSupported);
        Assert.False(engine.LcdOverdriveEnabled);

        // Null result from GetLcdOverdrive() keeps LcdOverdriveSupported = false
        await engine.ProbeSecondaryInitialHardwareStateForTestAsync(
            new NHelperEngine.SecondaryHardwareProbeDeps(GetLcdOverdrive: () => null));

        Assert.False(engine.LcdOverdriveSupported);
        Assert.False(engine.LcdOverdriveEnabled);

        // Even if previously supported, a null probe explicitly resets fail-closed
        await engine.ProbeSecondaryInitialHardwareStateForTestAsync(
            new NHelperEngine.SecondaryHardwareProbeDeps(GetLcdOverdrive: () => (Supported: true, On: true)));
        Assert.True(engine.LcdOverdriveSupported);
        Assert.True(engine.LcdOverdriveEnabled);

        await engine.ProbeSecondaryInitialHardwareStateForTestAsync(
            new NHelperEngine.SecondaryHardwareProbeDeps(GetLcdOverdrive: () => null));
        Assert.False(engine.LcdOverdriveSupported);
        Assert.False(engine.LcdOverdriveEnabled);
    }

    [Fact]
    public async Task SecondaryProbe_D3SleepDdsNull_UsesWmiAutomaticBitToSuppressBiosMux()
    {
        // Case 1: dGPU asleep in D3 -> NvidiaDds.IsSupported() == null, WMI reports Mask=7 (DDS bit 2 set), Mode=3 (Automatic)
        using (var ddsEngine = NHelperEngine.CreateUninitializedForTest(hasNvidiaGpu: true))
        {
            await ddsEngine.ProbeSecondaryInitialHardwareStateForTestAsync(
                new NHelperEngine.SecondaryHardwareProbeDeps(
                    IsNvidiaDdsSupported: () => null,
                    ReadGpuMuxAsync: () => Task.FromResult<GpuMuxState?>(new GpuMuxState(Mask: 7, Mode: 3))));

            Assert.True(ddsEngine.IsAdvancedOptimus);
            Assert.False(ddsEngine.GpuMuxSupported);
            Assert.Equal(GpuMuxMode.Automatic, ddsEngine.CurrentMuxMode);
        }

        // Case 2: ANV15-51 ZYQ reports Mask=7, Mode=0xFF -> GpuMuxSupported is false and does NOT falsely claim Advanced Optimus
        using (var zyqEngine = NHelperEngine.CreateUninitializedForTest(hasNvidiaGpu: true))
        {
            await zyqEngine.ProbeSecondaryInitialHardwareStateForTestAsync(
                new NHelperEngine.SecondaryHardwareProbeDeps(
                    IsNvidiaDdsSupported: () => null,
                    ReadGpuMuxAsync: () => Task.FromResult<GpuMuxState?>(new GpuMuxState(Mask: 7, Mode: 0xFF))));

            Assert.False(zyqEngine.GpuMuxSupported);
            Assert.False(zyqEngine.IsAdvancedOptimus);
        }

        // Case 3: Real reboot-based BIOS MUX (Mask=3, Mode=2 Discrete, no DDS bit) -> GpuMuxSupported is true
        using (var muxEngine = NHelperEngine.CreateUninitializedForTest(hasNvidiaGpu: true))
        {
            await muxEngine.ProbeSecondaryInitialHardwareStateForTestAsync(
                new NHelperEngine.SecondaryHardwareProbeDeps(
                    IsNvidiaDdsSupported: () => null,
                    ReadGpuMuxAsync: () => Task.FromResult<GpuMuxState?>(new GpuMuxState(Mask: 3, Mode: 2))));

            Assert.False(muxEngine.IsAdvancedOptimus);
            Assert.True(muxEngine.GpuMuxSupported);
            Assert.Equal(GpuMuxMode.Discrete, muxEngine.CurrentMuxMode);
        }
    }

    // -------------------------------------------------------------------------
    // Dynamic AC Power Limits (EC HID / WMI) & APGeEvent 8/9 Routing
    // -------------------------------------------------------------------------

    [Fact]
    public async Task Capabilities_IsPowerLimitedOnAc_RefreshesOnAdapterChangeAndBatteryBoost()
    {
        var initialEc = new EcHidInfo(
            DevicePath: @"\\?\hid#vid_1025&pid_174b",
            VendorId: 0x1025,
            ProductId: 0x174B,
            UsagePage: 0xFF05,
            Usage: 0x0001,
            FeatureLength: 65,
            Version: "0.6",
            Capability: 4,
            Modes: new[] { PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Performance, PowerProfile.Turbo },
            BatteryBoost: 1,
            Adapter: 1,
            OverclockProfiles: 4,
            ModeLimit: 0,
            UsbCAdapter: 0);

        // Verify SystemFamily fallback for IsPredator and EC HID IsPowerLimitedOnAc on non-Predator models too
        var familyPredator = new AcerCapabilities(
            Manufacturer: "Acer",
            Model: "PHN16-72",
            BiosVersion: "V1.08",
            Smbios: AcerSmbios.Empty,
            Wmi: AcerWmiSurface.Empty,
            EcHid: initialEc,
            Profile: AcerModelProfile.Unknown,
            SystemFamily: "Predator Helios Neo 16");
        Assert.True(familyPredator.IsPredator);
        Assert.True(familyPredator.EmbeddedControllerRules);

        var nitroEcHid = new AcerCapabilities(
            Manufacturer: "Acer",
            Model: "Nitro AN16S-61",
            BiosVersion: "V1.05",
            Smbios: AcerSmbios.Empty,
            Wmi: AcerWmiSurface.Empty,
            EcHid: initialEc,
            Profile: AcerModelProfile.Unknown,
            SystemFamily: "Nitro");
        Assert.False(nitroEcHid.IsPredator);
        Assert.False(nitroEcHid.EmbeddedControllerRules);
        Assert.False(nitroEcHid.IsPowerLimitedOnAc);
        Assert.Equal(
            new[] { PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Performance, PowerProfile.Turbo },
            nitroEcHid.AllowedModes(isOnline: true));

        var transport = new DummyWmiTransport();
        var liveStatus = new EcHidDynamicPowerStatus(BatteryBoost: 1, Adapter: 1, OverclockProfiles: 4, ModeLimit: 0, UsbCAdapter: 0);

        using var cachedScope = AcerCapabilitiesProvider.OverrideCachedForTests(nitroEcHid);

        // 1. Switch from barrel AC to weak USB-C PD (Adapter=0, UsbCAdapter=0) -> limited to [Quiet, Balanced]
        liveStatus = new EcHidDynamicPowerStatus(BatteryBoost: 1, Adapter: 0, OverclockProfiles: 4, ModeLimit: 0, UsbCAdapter: 0);
        var weakPd = AcerCapabilitiesProvider.RefreshDynamicPowerLimits(transport, _ => liveStatus);
        Assert.True(weakPd.PowerLimitChanged);
        Assert.True(weakPd.Current.IsPowerLimitedOnAc);
        Assert.Equal(new[] { PowerProfile.Quiet, PowerProfile.Balanced }, weakPd.Current.AllowedModes(isOnline: true));
        Assert.Same(weakPd.Current, AcerCapabilitiesProvider.Current);

        // 2. Barrel AC returned, but EC asserts ModeLimit=1 -> stays limited to [Quiet, Balanced]
        liveStatus = new EcHidDynamicPowerStatus(BatteryBoost: 1, Adapter: 1, OverclockProfiles: 4, ModeLimit: 1, UsbCAdapter: 0);
        var modeLimited = AcerCapabilitiesProvider.RefreshDynamicPowerLimits(transport, _ => liveStatus);
        Assert.False(modeLimited.PowerLimitChanged);
        Assert.True(modeLimited.Current.IsPowerLimitedOnAc);
        Assert.Equal(new[] { PowerProfile.Quiet, PowerProfile.Balanced }, modeLimited.Current.AllowedModes(isOnline: true));

        // 3. ModeLimit clears, but BatteryBoost=0 -> stays limited to [Quiet, Balanced]
        liveStatus = new EcHidDynamicPowerStatus(BatteryBoost: 0, Adapter: 1, OverclockProfiles: 4, ModeLimit: 0, UsbCAdapter: 0);
        var lowBoost = AcerCapabilitiesProvider.RefreshDynamicPowerLimits(transport, _ => liveStatus);
        Assert.False(lowBoost.PowerLimitChanged);
        Assert.True(lowBoost.Current.IsPowerLimitedOnAc);
        Assert.Equal(new[] { PowerProfile.Quiet, PowerProfile.Balanced }, lowBoost.Current.AllowedModes(isOnline: true));

        // 4. Full barrel AC + BatteryBoost=1 restored -> unlocks [Quiet, Balanced, Performance, Turbo]
        liveStatus = new EcHidDynamicPowerStatus(BatteryBoost: 1, Adapter: 1, OverclockProfiles: 4, ModeLimit: 0, UsbCAdapter: 0);
        var restored = AcerCapabilitiesProvider.RefreshDynamicPowerLimits(transport, _ => liveStatus);
        Assert.True(restored.PowerLimitChanged);
        Assert.False(restored.Current.IsPowerLimitedOnAc);
        Assert.Equal(
            new[] { PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Performance, PowerProfile.Turbo },
            restored.Current.AllowedModes(isOnline: true));

        // 5. Engine handler clamps Turbo -> Balanced when weak USB-C PD triggers, and notifies StateChanged on unlock
        var appliedModes = new List<PowerProfile>();
        int stateChangedCount = 0;
        using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange)
        {
            SkipHostSideEffectsForTest = true,
            SetPowerModeOverrideForTest = p => { appliedModes.Add(p); return Task.CompletedTask; },
            SetFansWithSettleOverrideForTest = (_, _, _) => Task.FromResult(true),
            RefreshDynamicPowerLimitsOverrideForTest = () =>
                AcerCapabilitiesProvider.RefreshDynamicPowerLimits(transport, _ => liveStatus)
        };
        engine.StateChanged += () => stateChangedCount++;

        await engine.SetPowerModeAsync(PowerProfile.Turbo, showOsd: false, trigger: "test");
        appliedModes.Clear();
        stateChangedCount = 0;

        // Drop to weak USB-C PD while in Turbo -> clamps to Balanced
        liveStatus = new EcHidDynamicPowerStatus(BatteryBoost: 1, Adapter: 0, OverclockProfiles: 4, ModeLimit: 0, UsbCAdapter: 0);
        await engine.HandleDynamicPowerLimitChangedAsync("wmi-ac-status:0x01");
        Assert.Equal(PowerProfile.Balanced, engine.CurrentProfile);
        Assert.Equal(new[] { PowerProfile.Balanced }, appliedModes);
        Assert.Equal(1, stateChangedCount);

        // Return to barrel AC while in Balanced -> no redundant mode write, but StateChanged fires so UI unlocks Turbo
        appliedModes.Clear();
        stateChangedCount = 0;
        liveStatus = new EcHidDynamicPowerStatus(BatteryBoost: 1, Adapter: 1, OverclockProfiles: 4, ModeLimit: 0, UsbCAdapter: 0);
        await engine.HandleDynamicPowerLimitChangedAsync("power-status-change");
        Assert.Equal(PowerProfile.Balanced, engine.CurrentProfile);
        Assert.Empty(appliedModes);
        Assert.Equal(1, stateChangedCount);

        // 6. InputEventsCoordinator StatusChange with acOnline unchanged (Online -> Online) triggers dynamic refresh, NOT HandlePowerSourceChanged
        var fakeInputHost = new FakeDynamicPowerInputHost();
        using var inputCts = new CancellationTokenSource();
        using var inputCoord = new InputEventsCoordinator(fakeInputHost, inputCts.Token);
        inputCoord.SyncAcOnline(true);

        inputCoord.HandleSystemPowerModeChange(PowerModes.StatusChange, acOnline: true);
        Assert.Empty(fakeInputHost.PowerSourceChanges);
        Assert.Equal(new[] { "power-status-change" }, fakeInputHost.DynamicPowerLimitSources);

        inputCoord.HandleSystemPowerModeChange(PowerModes.StatusChange, acOnline: false);
        Assert.Equal(new[] { false }, fakeInputHost.PowerSourceChanges);
        Assert.Single(fakeInputHost.DynamicPowerLimitSources);
    }

    [Fact]
    public async Task DynamicPowerLimit_BurstCoalesces_AndNeverOverwritesNewerModeOrDeadlocks()
    {
        var initialEc = new EcHidInfo(
            DevicePath: @"\\?\hid#vid_1025&pid_174b",
            VendorId: 0x1025,
            ProductId: 0x174B,
            UsagePage: 0xFF05,
            Usage: 0x0001,
            FeatureLength: 65,
            Version: "0.6",
            Capability: 4,
            Modes: new[] { PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Performance, PowerProfile.Turbo },
            BatteryBoost: 1,
            Adapter: 1,
            OverclockProfiles: 4,
            ModeLimit: 0,
            UsbCAdapter: 0);

        var nitroEcHid = new AcerCapabilities(
            Manufacturer: "Acer",
            Model: "Nitro AN16S-61",
            BiosVersion: "V1.05",
            Smbios: AcerSmbios.Empty,
            Wmi: AcerWmiSurface.Empty,
            EcHid: initialEc,
            Profile: AcerModelProfile.Unknown,
            SystemFamily: "Nitro");

        var transport = new DummyWmiTransport();
        var liveStatus = new EcHidDynamicPowerStatus(BatteryBoost: 1, Adapter: 1, OverclockProfiles: 4, ModeLimit: 0, UsbCAdapter: 0);
        using var cachedScope = AcerCapabilitiesProvider.OverrideCachedForTests(nitroEcHid);

        // 1. Burst of 12 rapid dynamic power-limit events over ~20ms coalesces inside 50ms window
        var appliedModes = new List<PowerProfile>();
        var osdModes = new List<PowerProfile>();
        int refreshCount = 0;
        var burstClampDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange)
        {
            SkipHostSideEffectsForTest = true,
            DynamicPowerLimitCoalesceMsForTest = 50,
            SetFansWithSettleOverrideForTest = (_, _, _) => Task.FromResult(true),
            SetPowerModeOverrideForTest = profile =>
            {
                lock (appliedModes) appliedModes.Add(profile);
                if (profile == PowerProfile.Balanced)
                    burstClampDone.TrySetResult();
                return Task.CompletedTask;
            },
            RefreshDynamicPowerLimitsOverrideForTest = () =>
            {
                Interlocked.Increment(ref refreshCount);
                return AcerCapabilitiesProvider.RefreshDynamicPowerLimits(transport, _ => liveStatus);
            }
        };
        engine.ModeOsdRequested += (p, _) => { lock (osdModes) osdModes.Add(p); };

        await engine.SetPowerModeAsync(PowerProfile.Turbo, showOsd: false, trigger: "test");
        lock (appliedModes) appliedModes.Clear();
        lock (osdModes) osdModes.Clear();
        Volatile.Write(ref refreshCount, 0);

        liveStatus = new EcHidDynamicPowerStatus(BatteryBoost: 1, Adapter: 0, OverclockProfiles: 4, ModeLimit: 0, UsbCAdapter: 0);
        string[] burstSources =
        {
            "wmi-ac-status:0x01",
            "wmi-battery-boost:0x00",
            "power-status-change"
        };
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 12; i++)
        {
            engine.HandleDynamicPowerLimitChanged(burstSources[i % burstSources.Length]);
            long targetMs = (i + 1) * 20L / 12L;
            while (sw.ElapsedMilliseconds < targetMs)
                Thread.Yield();
        }

        await burstClampDone.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(120);

        int observedRefreshes = Volatile.Read(ref refreshCount);
        Assert.InRange(observedRefreshes, 1, 2);
        Assert.Equal(PowerProfile.Balanced, engine.CurrentProfile);
        lock (appliedModes)
        {
            Assert.Equal(new[] { PowerProfile.Balanced }, appliedModes);
        }

        // 2. Stale-overwrite race: dynamic clamp computed for Turbo must NEVER overwrite a newer switch to Quiet
        liveStatus = new EcHidDynamicPowerStatus(BatteryBoost: 1, Adapter: 1, OverclockProfiles: 4, ModeLimit: 0, UsbCAdapter: 0);
        AcerCapabilitiesProvider.RefreshDynamicPowerLimits(transport, _ => liveStatus);
        await engine.SetPowerModeAsync(PowerProfile.Turbo, showOsd: false, trigger: "test");
        Assert.Equal(PowerProfile.Turbo, engine.CurrentProfile);

        lock (appliedModes) appliedModes.Clear();
        lock (osdModes) osdModes.Clear();
        int stateChangedCount = 0;
        engine.StateChanged += () => Interlocked.Increment(ref stateChangedCount);

        liveStatus = new EcHidDynamicPowerStatus(BatteryBoost: 1, Adapter: 0, OverclockProfiles: 4, ModeLimit: 0, UsbCAdapter: 0);
        var refreshEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseRefresh = new ManualResetEventSlim(false);
        var clampComputed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        engine.RefreshDynamicPowerLimitsOverrideForTest = () =>
        {
            refreshEntered.TrySetResult();
            releaseRefresh.Wait(TimeSpan.FromSeconds(5));
            return AcerCapabilitiesProvider.RefreshDynamicPowerLimits(transport, _ => liveStatus);
        };
        engine.ClampModeOverrideForTest = (profile, ac) =>
        {
            var allowed = AcerCapabilitiesProvider.Current.AllowedModes(ac);
            var clamped = allowed.Contains(profile)
                ? profile
                : (allowed.Contains(PowerProfile.Balanced) ? PowerProfile.Balanced : PowerProfile.Quiet);
            clampComputed.TrySetResult();
            return clamped;
        };

        await engine.PowerGateForTest.WaitAsync(TimeSpan.FromSeconds(5));
        bool gateHeld = true;
        Task? dynamicTask = null;
        Task? quietTask = null;
        try
        {
            dynamicTask = Task.Run(() => engine.HandleDynamicPowerLimitChangedAsync("wmi-ac-status:0x01"));
            await refreshEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Queue user switch to Quiet ahead of dynamicTask on _powerGate while CurrentProfile is still Turbo
            quietTask = engine.SetPowerModeAsync(PowerProfile.Quiet, showOsd: false, trigger: "user");

            // Release refresh -> dynamicTask sees Turbo, computes Balanced, and queues behind quietTask
            releaseRefresh.Set();
            await clampComputed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Delay(25);

            gateHeld = false;
            engine.PowerGateForTest.Release();
        }
        finally
        {
            releaseRefresh.Set();
            if (gateHeld)
                engine.PowerGateForTest.Release();
        }

        await Task.WhenAll(quietTask!, dynamicTask!).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(PowerProfile.Quiet, engine.CurrentProfile);
        lock (appliedModes)
        {
            Assert.Equal(new[] { PowerProfile.Quiet }, appliedModes);
            Assert.DoesNotContain(PowerProfile.Balanced, appliedModes);
        }
        lock (osdModes)
        {
            Assert.Empty(osdModes);
        }
        Assert.True(Volatile.Read(ref stateChangedCount) >= 2);

        // 3. Concurrent AcerCapabilitiesProvider.RefreshDynamicPowerLimits calls serialize without lost updates
        using var concurrentScope = AcerCapabilitiesProvider.OverrideCachedForTests(nitroEcHid);
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseFirst = new ManualResetEventSlim(false);
        int firstActive = 0;
        int overlapCount = 0;

        var firstRefresh = Task.Run(() => AcerCapabilitiesProvider.RefreshDynamicPowerLimits(
            transport,
            _ =>
            {
                Volatile.Write(ref firstActive, 1);
                firstEntered.TrySetResult();
                releaseFirst.Wait(TimeSpan.FromSeconds(5));
                Volatile.Write(ref firstActive, 0);
                return new EcHidDynamicPowerStatus(BatteryBoost: 1, Adapter: 0, OverclockProfiles: 4, ModeLimit: 0, UsbCAdapter: 0);
            }));

        await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var secondRefresh = Task.Run(() => AcerCapabilitiesProvider.RefreshDynamicPowerLimits(
            transport,
            _ =>
            {
                if (Volatile.Read(ref firstActive) != 0)
                    Interlocked.Increment(ref overlapCount);
                return new EcHidDynamicPowerStatus(BatteryBoost: 1, Adapter: 1, OverclockProfiles: 4, ModeLimit: 0, UsbCAdapter: 0);
            }));

        await Task.Delay(30);
        Assert.False(secondRefresh.IsCompleted);

        releaseFirst.Set();
        var firstResult = await firstRefresh.WaitAsync(TimeSpan.FromSeconds(5));
        var secondResult = await secondRefresh.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(0, overlapCount);
        Assert.True(firstResult.PowerLimitChanged);
        Assert.True(firstResult.Current.IsPowerLimitedOnAc);
        Assert.Same(firstResult.Current, secondResult.Previous);
        Assert.True(secondResult.PowerLimitChanged);
        Assert.False(secondResult.Current.IsPowerLimitedOnAc);
        Assert.Same(secondResult.Current, AcerCapabilitiesProvider.Current);
    }

    [Fact]
    public void FirmwareEvents_DispatchesApGeEvent8And9_AlongsideModeKey7()
    {
        int modeKeys = 0;
        var touchpadStates = new List<bool>();
        var adapterPayloads = new List<byte>();
        var boostPayloads = new List<byte>();

        FirmwareEvents.FirmwareEventKind Dispatch(byte[]? detail, byte? touchpadHotkey = 0x83) =>
            FirmwareEvents.DispatchEventDetail(
                detail,
                touchpadHotkey,
                onModeKey: () => modeKeys++,
                onTouchpad: enabled => touchpadStates.Add(enabled),
                onAdapterStatus: status => adapterPayloads.Add(status),
                onBatteryBoost: status => boostPayloads.Add(status));

        // Kind 7 with 4 or 5 -> Mode key
        Assert.Equal(FirmwareEvents.FirmwareEventKind.ModeKey, Dispatch(new byte[] { 0x07, 0x04, 0x01 }));
        Assert.Equal(FirmwareEvents.FirmwareEventKind.ModeKey, Dispatch(new byte[] { 0x07, 0x05 }));
        Assert.Equal(2, modeKeys);
        Assert.Empty(adapterPayloads);
        Assert.Empty(boostPayloads);
        Assert.Empty(touchpadStates);

        // Kind 8 -> AdapterStatusChanged (payload byte 1, or 0 if 1-byte event)
        Assert.Equal(FirmwareEvents.FirmwareEventKind.AdapterStatus, Dispatch(new byte[] { 0x08, 0x02 }));
        Assert.Equal(FirmwareEvents.FirmwareEventKind.AdapterStatus, Dispatch(new byte[] { 0x08 }));
        Assert.Equal(new byte[] { 0x02, 0x00 }, adapterPayloads);

        // Kind 9 -> BatteryBoostChanged (payload byte 1, or 0 if 1-byte event)
        Assert.Equal(FirmwareEvents.FirmwareEventKind.BatteryBoost, Dispatch(new byte[] { 0x09, 0x00 }));
        Assert.Equal(FirmwareEvents.FirmwareEventKind.BatteryBoost, Dispatch(new byte[] { 0x09, 0x01 }));
        Assert.Equal(FirmwareEvents.FirmwareEventKind.BatteryBoost, Dispatch(new byte[] { 0x09 }));
        Assert.Equal(new byte[] { 0x00, 0x01, 0x00 }, boostPayloads);

        // Kind 1 touchpad event still routes cleanly alongside 7/8/9
        Assert.Equal(FirmwareEvents.FirmwareEventKind.Touchpad, Dispatch(new byte[] { 0x01, 0x83, 0x00, 0x00 }));
        Assert.Equal(new[] { false }, touchpadStates);

        // Unknown / empty / null events are ignored
        Assert.Equal(FirmwareEvents.FirmwareEventKind.None, Dispatch(null));
        Assert.Equal(FirmwareEvents.FirmwareEventKind.None, Dispatch(Array.Empty<byte>()));
        Assert.Equal(FirmwareEvents.FirmwareEventKind.None, Dispatch(new byte[] { 0x07, 0x03 }));
        Assert.Equal(FirmwareEvents.FirmwareEventKind.None, Dispatch(new byte[] { 0x0A, 0x01 }));
        Assert.Equal(2, modeKeys);
        Assert.Equal(2, adapterPayloads.Count);
        Assert.Equal(3, boostPayloads.Count);
        Assert.Single(touchpadStates);
    }

    [Fact]
    public async Task FirmwareEvents_DispatchesApGeEvent0x0B_BatteryCalibration()
    {
        int modeKeys = 0;
        var touchpadStates = new List<bool>();
        var adapterPayloads = new List<byte>();
        var boostPayloads = new List<byte>();
        var calibrationBehaviors = new List<byte>();

        FirmwareEvents.FirmwareEventKind Dispatch(byte[]? detail, byte? touchpadHotkey = 0x83) =>
            FirmwareEvents.DispatchEventDetail(
                detail,
                touchpadHotkey,
                onModeKey: () => modeKeys++,
                onTouchpad: enabled => touchpadStates.Add(enabled),
                onAdapterStatus: status => adapterPayloads.Add(status),
                onBatteryBoost: status => boostPayloads.Add(status),
                onBatteryCalibration: behavior => calibrationBehaviors.Add(behavior));

        // APGeEvent 0x0B: behavior 0 (completed) and 1 (stopped/aborted)
        Assert.Equal(FirmwareEvents.FirmwareEventKind.BatteryCalibration, Dispatch(new byte[] { 0x0B, 0x00, 0x00, 0x00 }));
        Assert.Equal(FirmwareEvents.FirmwareEventKind.BatteryCalibration, Dispatch(new byte[] { 0x0B, 0x01 }));
        Assert.Equal(new byte[] { 0x00, 0x01 }, calibrationBehaviors);

        // Truncated 1-byte 0x0B has no behavior byte and is ignored
        Assert.Equal(FirmwareEvents.FirmwareEventKind.None, Dispatch(new byte[] { 0x0B }));
        Assert.Equal(2, calibrationBehaviors.Count);

        // Existing events 0x01 / 0x07 / 0x08 / 0x09 remain undisturbed
        Assert.Equal(FirmwareEvents.FirmwareEventKind.Touchpad, Dispatch(new byte[] { 0x01, 0x83, 0x01, 0x00 }));
        Assert.Equal(FirmwareEvents.FirmwareEventKind.ModeKey, Dispatch(new byte[] { 0x07, 0x04, 0x01 }));
        Assert.Equal(FirmwareEvents.FirmwareEventKind.AdapterStatus, Dispatch(new byte[] { 0x08, 0x01 }));
        Assert.Equal(FirmwareEvents.FirmwareEventKind.BatteryBoost, Dispatch(new byte[] { 0x09, 0x01 }));

        Assert.Equal(1, modeKeys);
        Assert.Equal(new[] { true }, touchpadStates);
        Assert.Equal(new byte[] { 0x01 }, adapterPayloads);
        Assert.Equal(new byte[] { 0x01 }, boostPayloads);
        Assert.Equal(2, calibrationBehaviors.Count);

        // InputEventsCoordinator routes 0x0B events to host
        var fakeHost = new FakeDynamicPowerInputHost();
        using var cts = new CancellationTokenSource();
        using var coordinator = new InputEventsCoordinator(fakeHost, cts.Token);
        coordinator.HandleFirmwareBatteryCalibrationEvent(0);
        coordinator.HandleFirmwareBatteryCalibrationEvent(1);
        Assert.Equal(new byte[] { 0, 1 }, fakeHost.BatteryCalibrationBehaviors);

        // NHelperEngine finalizes session on behavior <= 1 and ignores behavior > 1
        using var settingsScope = SettingsManager.UseInMemoryStoreForTest();
        var chargeLimitWrites = new List<bool>();
        var backupStore = new CpuPowerManager.InMemoryPowerBackupStore();
        using var calibScope = BatteryCalibrationManager.UseTestOverrides(
            new BatteryCalibrationManager.TestOverrides(
                SetChargeLimitAsync: enable => { chargeLimitWrites.Add(enable); return Task.FromResult(true); },
                PowerBackupStore: backupStore));

        SettingsManager.Save(BatteryCalibrationManager.PrevChargeLimitKey, 1);
        using var engine = NHelperEngine.CreateUninitializedForTest(hasNvidiaGpu: false);
        engine.SetBatteryLimit80StateForTest(supported: true, enabled: false, hasSaved: true);
        engine.SetCalibrationTelemetryForTest(running: true, statusText: "Calibrating");

        var keepAwakeCalls = new List<(bool User, bool Calib)>();
        int stateChanged = 0;
        engine.KeepAwakeRequested += (u, c) => keepAwakeCalls.Add((u, c));
        engine.StateChanged += () => stateChanged++;

        // Unknown behavior 2 -> ignored
        await engine.HandleBatteryCalibrationEventAsync(2);
        Assert.True(engine.Telemetry.CalibrationRunning);
        Assert.True(BatteryCalibrationManager.IsSessionTracked);
        Assert.Empty(chargeLimitWrites);

        // Behavior 0 (completed) -> restores 80% limit, clears tracking/telemetry, releases KeepAwake, fires StateChanged
        await engine.HandleBatteryCalibrationEventAsync(0);
        Assert.False(engine.Telemetry.CalibrationRunning);
        Assert.Null(engine.Telemetry.CalibrationStatusText);
        Assert.False(BatteryCalibrationManager.IsSessionTracked);
        Assert.Equal(new[] { true }, chargeLimitWrites);
        Assert.True(engine.BatteryLimit80Enabled);
        Assert.Equal(new[] { (false, false) }, keepAwakeCalls);
        Assert.Equal(1, stateChanged);
    }

    // -------------------------------------------------------------------------
    // Stage 5: Fail-Closed Defaults, LCD Overdrive Guards & Resume Read-Only Sync
    // -------------------------------------------------------------------------

    [Fact]
    public void Engine_Defaults_GpuMuxAndDtsAreFailClosed()
    {
        using var dgpuEngine = NHelperEngine.CreateUninitializedForTest(hasNvidiaGpu: true);
        Assert.False(dgpuEngine.GpuMuxSupported);
        Assert.False(dgpuEngine.IsAdvancedOptimus);
        Assert.False(dgpuEngine.DtsAvailable);
        Assert.False(dgpuEngine.LcdOverdriveSupported);

        using var igpuEngine = NHelperEngine.CreateUninitializedForTest(hasNvidiaGpu: false);
        Assert.False(igpuEngine.GpuMuxSupported);
        Assert.False(igpuEngine.IsAdvancedOptimus);
        Assert.False(igpuEngine.DtsAvailable);
        Assert.False(igpuEngine.LcdOverdriveSupported);
    }

    [Fact]
    public void SetLcdOverdrive_NoOpWhenUnsupported_AndDoesNotMutateOnRefusal()
    {
        using var engine = NHelperEngine.CreateUninitializedForTest();
        var wmiCalls = new List<bool>();
        bool wmiResult = false;
        int stateChangedCount = 0;

        engine.SetLcdOverdriveOverrideForTest = enable =>
        {
            wmiCalls.Add(enable);
            return wmiResult;
        };
        engine.StateChanged += () => stateChangedCount++;

        // 1. Unsupported panel: strict no-op, zero WMI calls, no mutation, no StateChanged
        Assert.False(engine.LcdOverdriveSupported);
        engine.SetLcdOverdrive(true);
        Assert.Empty(wmiCalls);
        Assert.False(engine.LcdOverdriveEnabled);
        Assert.Equal(0, stateChangedCount);

        // 2. Supported panel, firmware refuses (returns false): WMI invoked, state NOT mutated, no StateChanged
        engine.SetLcdOverdriveStateForTest(supported: true, enabled: false);
        wmiResult = false;
        engine.SetLcdOverdrive(true);
        Assert.Equal(new[] { true }, wmiCalls);
        Assert.False(engine.LcdOverdriveEnabled);
        Assert.Equal(0, stateChangedCount);

        // 3. Supported panel, firmware accepts (returns true): state updates and StateChanged fires once
        wmiResult = true;
        engine.SetLcdOverdrive(true);
        Assert.Equal(new[] { true, true }, wmiCalls);
        Assert.True(engine.LcdOverdriveEnabled);
        Assert.Equal(1, stateChangedCount);

        // 4. Subsequent refusal on turn-off keeps LcdOverdriveEnabled = true and does not raise StateChanged
        wmiResult = false;
        engine.SetLcdOverdrive(false);
        Assert.Equal(new[] { true, true, false }, wmiCalls);
        Assert.True(engine.LcdOverdriveEnabled);
        Assert.Equal(1, stateChangedCount);
    }

    [Fact]
    public async Task AppProfileCoordinator_SkipsLcdOverdriveWhenUnsupported()
    {
        var host = new FakeAppProfileHost
        {
            LcdOverdriveSupported = false,
            LcdOverdriveEnabled = false
        };
        var rule = new AppProfileRule
        {
            Executable = "shooter.exe",
            DisplayName = "Shooter",
            Profile = PowerProfile.Performance,
            LcdOverdrive = true,
            Enabled = true
        };

        using var cts = new CancellationTokenSource();
        using var coord = new AppProfileCoordinator(
            host,
            cts.Token,
            isEnabled: () => true,
            loadRules: () => new List<AppProfileRule> { rule },
            findScene: _ => null,
            persistActiveRule: _ => { });

        // Rule enter on unsupported hardware must NOT invoke SetLcdOverdrive
        await coord.EvaluateRunningProcessesAsync(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "shooter" });
        Assert.Equal("shooter.exe", coord.ActiveAppRuleExe);
        Assert.Empty(host.SetLcdOverdriveCalls);
        Assert.False(host.LcdOverdriveEnabled);

        // Rule exit must also NOT invoke SetLcdOverdrive
        await coord.EvaluateRunningProcessesAsync(new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        Assert.Null(coord.ActiveAppRuleExe);
        Assert.Empty(host.SetLcdOverdriveCalls);
        Assert.False(host.LcdOverdriveEnabled);

        // On supported hardware, the same rule applies and restores LCD Overdrive
        host.LcdOverdriveSupported = true;
        await coord.EvaluateRunningProcessesAsync(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "shooter" });
        Assert.Equal(new[] { true }, host.SetLcdOverdriveCalls);
        Assert.True(host.LcdOverdriveEnabled);

        await coord.EvaluateRunningProcessesAsync(new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        Assert.Equal(new[] { true, false }, host.SetLcdOverdriveCalls);
        Assert.False(host.LcdOverdriveEnabled);
    }

    [Fact]
    public async Task HandleResume_RefreshesLcdOverdriveReadOnlyWithoutWriting()
    {
        using var engine = NHelperEngine.CreateUninitializedForTest();
        engine.SetPowerModeOverrideForTest = _ => Task.CompletedTask;
        engine.SetFansWithSettleOverrideForTest = (_, _, _) => Task.FromResult(true);
        engine.SetLcdOverdriveStateForTest(supported: true, enabled: true);

        int getCalls = 0;
        var setCalls = new List<bool>();
        int stateChangedCount = 0;
        (bool Supported, bool On)? probeResult = (Supported: true, On: false);

        engine.GetLcdOverdriveOverrideForTest = () =>
        {
            getCalls++;
            return probeResult;
        };
        engine.SetLcdOverdriveOverrideForTest = enable =>
        {
            setCalls.Add(enable);
            return true;
        };
        engine.StateChanged += () => stateChangedCount++;

        // 1. Firmware cleared OD across sleep -> resume refreshes read-only without calling SetLcdOverdrive
        await engine.HandleResumeForTestAsync();
        Assert.Equal(1, getCalls);
        Assert.Empty(setCalls);
        Assert.True(engine.LcdOverdriveSupported);
        Assert.False(engine.LcdOverdriveEnabled);
        Assert.True(stateChangedCount >= 1);

        // 2. Transient WMI null on resume -> keeps existing state rather than wiping it
        engine.SetLcdOverdriveStateForTest(supported: true, enabled: true);
        probeResult = null;
        await engine.HandleResumeForTestAsync();
        Assert.Equal(2, getCalls);
        Assert.Empty(setCalls);
        Assert.True(engine.LcdOverdriveSupported);
        Assert.True(engine.LcdOverdriveEnabled);
    }

    // -------------------------------------------------------------------------
    // Test Doubles
    // -------------------------------------------------------------------------

    private sealed class FakeAntiCheatProcessWatcher : IAntiCheatProcessWatcher
    {
        private readonly bool _startResult;
        private readonly object _gate = new();
        private HashSet<string> _running = new(StringComparer.OrdinalIgnoreCase);
        private int _runningNamesReads;
        private (int Target, TaskCompletionSource Tcs)? _readWaiter;

        public FakeAntiCheatProcessWatcher(bool startResult)
        {
            _startResult = startResult;
        }

        public bool Disposed { get; private set; }
        public IReadOnlyList<string> StartedExecutables { get; private set; } = Array.Empty<string>();

        public event Action<string, bool, int>? ProcessChanged;
        public event Action? Resynced;
        public event Action? RestartFailed;

        public bool Start(IReadOnlyCollection<string> executables)
        {
            StartedExecutables = executables.ToArray();
            return _startResult;
        }

        public void SetRunningNames(params string[] names)
        {
            lock (_gate)
            {
                _running = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
            }
        }

        public HashSet<string> RunningNames()
        {
            HashSet<string> snapshot;
            TaskCompletionSource? waiterToSignal = null;

            lock (_gate)
            {
                snapshot = new HashSet<string>(_running, StringComparer.OrdinalIgnoreCase);
                _runningNamesReads++;
                if (_readWaiter is { } w && _runningNamesReads >= w.Target)
                {
                    waiterToSignal = w.Tcs;
                    _readWaiter = null;
                }
            }

            waiterToSignal?.TrySetResult();
            return snapshot;
        }

        public Task WaitForRunningNamesReadAsync(int targetReads)
        {
            lock (_gate)
            {
                if (_runningNamesReads >= targetReads)
                    return Task.CompletedTask;

                var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _readWaiter = (targetReads, tcs);
                return tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }

        public void RaiseProcessChanged(string name, bool started, int pid) =>
            ProcessChanged?.Invoke(name, started, pid);

        public void RaiseResynced() => Resynced?.Invoke();

        public void RaiseRestartFailed() => RestartFailed?.Invoke();

        public void Dispose() => Disposed = true;
    }

    private sealed class FakeAppProfileHost : IAppProfileHost
    {
        public bool IsPreviewMode { get; set; }
        public bool IsAmdCpu { get; set; } = true;
        public bool IsAcPower { get; set; } = true;
        public bool LcdOverdriveSupported { get; set; } = true;
        public bool DtsAvailable { get; set; } = true;

        public PowerProfile CurrentProfile { get; set; } = PowerProfile.Balanced;
        public AppFanMode CurrentFanMode { get; set; } = AppFanMode.Auto;
        public bool WinKeyLocked { get; set; }
        public bool LcdOverdriveEnabled { get; set; }
        public string CurrentDtsPreset { get; set; } = "APO4-Automatic";
        public RefreshMode CurrentRefreshMode { get; set; } = RefreshMode.Auto;
        public int CurrentRefreshHz { get; set; } = 165;
        public string? ActiveSceneId { get; set; }

        public bool SmuPresetShouldSucceed { get; set; } = true;

        public List<(PowerProfile Profile, bool ShowOsd, string Trigger)> SetPowerModeCalls { get; } = new();
        public List<(PowerProfile Profile, AppFanMode FanMode, bool ShowOsd, string Trigger)> SetPowerAndFanModeCalls { get; } = new();
        public List<AppFanMode> SetFanModeCalls { get; } = new();
        public List<Scene> ApplySceneCalls { get; } = new();
        public List<string?> RestoreActiveSceneIdCalls { get; } = new();
        public List<string> SetDtsPresetCalls { get; } = new();
        public List<bool> SetLcdOverdriveCalls { get; } = new();
        public List<(bool Locked, bool ShowOsd)> SetWinKeyLockCalls { get; } = new();
        public List<int> SetRefreshFixedCalls { get; } = new();
        public List<int> ApplyTemporaryRefreshCalls { get; } = new();
        public List<(RefreshMode Mode, int Hz)> RestoreRefreshCalls { get; } = new();
        public List<(string PresetKey, string Trigger)> TryApplySmuCalls { get; } = new();
        public List<string> ScheduleAmdSmuReapplyCalls { get; } = new();
        public List<bool> SuppressAmdSmuReapplyFlags { get; } = new();
        public List<PowerProfile> RestoreDefaultSmuCalls { get; } = new();
        public List<string> CallOrder { get; } = new();
        public int NotifyStateChangedCalls { get; private set; }

        public Task SetPowerModeAsync(PowerProfile requested, bool showOsd, string trigger, bool suppressAmdSmuReapply = false)
        {
            SetPowerModeCalls.Add((requested, showOsd, trigger));
            SuppressAmdSmuReapplyFlags.Add(suppressAmdSmuReapply);
            CallOrder.Add($"SetPowerMode:{requested}:{trigger}");
            CurrentProfile = requested;
            return Task.CompletedTask;
        }

        public Task SetPowerAndFanModeAsync(PowerProfile requested, AppFanMode fanMode, bool showOsd, string trigger, bool suppressAmdSmuReapply = false)
        {
            SetPowerAndFanModeCalls.Add((requested, fanMode, showOsd, trigger));
            SuppressAmdSmuReapplyFlags.Add(suppressAmdSmuReapply);
            CallOrder.Add($"SetPowerAndFanMode:{requested}:{fanMode}:{trigger}");
            CurrentProfile = requested;
            if (fanMode != AppFanMode.Leave)
                CurrentFanMode = fanMode;
            return Task.CompletedTask;
        }

        public Task SetFanModeAsync(AppFanMode mode)
        {
            SetFanModeCalls.Add(mode);
            CallOrder.Add($"SetFanMode:{mode}");
            CurrentFanMode = mode;
            return Task.CompletedTask;
        }

        public Task ApplySceneAsync(Scene scene, bool suppressAmdSmuReapply = false)
        {
            ApplySceneCalls.Add(scene);
            SuppressAmdSmuReapplyFlags.Add(suppressAmdSmuReapply);
            ActiveSceneId = scene.Id;
            if (scene.SetProfile) CurrentProfile = scene.Profile;
            if (scene.SetFan) CurrentFanMode = scene.Fan;
            if (scene.SetAudio && !string.IsNullOrWhiteSpace(scene.Audio))
                CurrentDtsPreset = scene.Audio;
            return Task.CompletedTask;
        }

        public void RestoreActiveSceneId(string? sceneId)
        {
            var normalized = string.IsNullOrWhiteSpace(sceneId) ? null : sceneId;
            RestoreActiveSceneIdCalls.Add(normalized);
            ActiveSceneId = normalized;
        }

        public Task SetDtsPresetAsync(string presetKey)
        {
            SetDtsPresetCalls.Add(presetKey);
            CurrentDtsPreset = presetKey;
            return Task.CompletedTask;
        }

        public void SetLcdOverdrive(bool enable)
        {
            SetLcdOverdriveCalls.Add(enable);
            LcdOverdriveEnabled = enable;
        }

        public void SetWinKeyLock(bool locked, bool showOsd)
        {
            SetWinKeyLockCalls.Add((locked, showOsd));
            WinKeyLocked = locked;
        }

        public void SetRefreshFixed(int hz)
        {
            SetRefreshFixedCalls.Add(hz);
            CurrentRefreshMode = RefreshMode.Fixed;
            CurrentRefreshHz = hz;
        }

        public void ApplyTemporaryRefreshRate(int hz)
        {
            ApplyTemporaryRefreshCalls.Add(hz);
            CurrentRefreshHz = hz;
        }

        public void RestoreRefreshRate(RefreshMode mode, int hz)
        {
            RestoreRefreshCalls.Add((mode, hz));
            CurrentRefreshMode = mode;
            CurrentRefreshHz = hz;
        }

        public Task<bool> TryApplyAmdSmuPresetAsync(string presetKey, string trigger)
        {
            TryApplySmuCalls.Add((presetKey, trigger));
            return Task.FromResult(SmuPresetShouldSucceed);
        }

        public Task ScheduleAmdSmuReapplyAsync(string trigger)
        {
            ScheduleAmdSmuReapplyCalls.Add(trigger);
            CallOrder.Add($"ScheduleAmdSmuReapply:{trigger}");
            return Task.CompletedTask;
        }

        public Task RestoreDefaultAmdSmuIfUnmanagedAsync(PowerProfile profile)
        {
            RestoreDefaultSmuCalls.Add(profile);
            CallOrder.Add($"RestoreDefaultAmdSmu:{profile}");
            return Task.CompletedTask;
        }

        public void NotifyStateChanged() => NotifyStateChangedCalls++;
    }

    private sealed class FakeDynamicPowerInputHost : IInputEventsHost
    {
        public List<bool> PowerSourceChanges { get; } = new();
        public List<string> DynamicPowerLimitSources { get; } = new();
        public List<byte> BatteryCalibrationBehaviors { get; } = new();
        public List<string> HardwareWinLockSyncSources { get; } = new();

        public bool IsPreviewMode => false;
        public bool OverlayEnabled => false;
        public bool WinKeyLocked => false;
        public bool OsdToastsEnabled => false;
        public bool FnOsdEnabled => false;

        public Task CyclePowerModeAsync() => Task.CompletedTask;
        public void SetOverlayEnabled(bool enabled) { }
        public void SetWinKeyLock(bool locked, bool showOsd) { }
        public void RequestToggleMainPopup() { }
        public void RequestStatusOsd(string title, string? subtitle) { }
        public void RequestStatusOsd(string title, string? subtitle, OsdBadgeKind badge) { }
        public void HandleSystemResume() { }
        public void HandlePowerSourceChanged(bool acOnline) => PowerSourceChanges.Add(acOnline);
        public void HandleDynamicPowerLimitChanged(string source) => DynamicPowerLimitSources.Add(source);
        public void HandleBatteryCalibrationEvent(byte behavior) => BatteryCalibrationBehaviors.Add(behavior);
        public void HandleBacklightHardwareEvent(string source) { }
        public void HandleHardwareWinLockSyncRequested(string source) => HardwareWinLockSyncSources.Add(source);
    }

    private sealed class DummyWmiTransport : IAcerWmiTransport
    {
        public bool IsHardwareSupported() => false;
        public void InvalidateConnections() { }
        public void InvalidateGaming() { }
        public void InvalidateBattery() { }
        public T ExecuteLocked<T>(Func<T> action) => action();
        public bool IsGamingAvailable() => false;
        public bool InvokeGaming(string methodName, ulong input) => false;
        public ulong? InvokeGamingRaw(string methodName, ulong input) => null;
        public bool TryInvokeGamingRaw(string methodName, ulong input, out ulong? output) { output = null; return false; }
        public ulong? ReadGamingMethod(string methodName, uint input, bool logFailure = true) => null;
        public ulong? ReadGamingSensorRaw(uint address) => null;
        public ulong? ReadGamingScalar(string methodName, ulong input) => null;
        public bool WriteGamingScalar(string methodName, ulong input) => false;
        public bool WriteGamingArray(string methodName, byte[] input) => false;
        public byte[]? ReadGamingArray(string methodName) => null;
        public bool GamingInputIsArray(string methodName) => false;
        public string GamingInputShape(string methodName) => string.Empty;
        public bool TryReadActionFunction(uint input, out ulong value) { value = 0; return false; }
        public bool TryWriteActionFunction(ulong value) => false;
        public BatteryWriteResult TrySetBatteryHealthControl(byte batteryNo, byte functionMask, byte functionStatus) => new(false, false, null);
        public BatteryCalibrationStatusRaw? GetBatteryHealthControlStatus(byte batteryNo, byte functionQuery) => null;
        public WmiClassInfo ProbeGamingClass() => new(false, null, Array.Empty<string>());
        public WmiClassInfo ProbeBatteryClass() => new(false, null, Array.Empty<string>());
        public bool TryGetClassMethods(string className, out string[] methods) { methods = Array.Empty<string>(); return false; }
        public bool IsActionClassPresent() => false;
        public string[] GetClassMethods(string className) => Array.Empty<string>();
    }

    // -------------------------------------------------------------------------
    // Hardware-level WinLock Sync (Non-Polling)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task Engine_HardwareWinLockSync_StartupPopupOpenEventsResume_NeverClobbersSoftwareLock()
    {
        bool? hwState = true;
        int stateChanges = 0;

        using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange)
        {
            SkipHostSideEffectsForTest = true,
            SetPowerModeOverrideForTest = _ => Task.CompletedTask,
            SetFansWithSettleOverrideForTest = (_, _, _) => Task.FromResult(true),
            ClampModeOverrideForTest = (p, _) => p,
            GetHardwareWinLockOverrideForTest = () => hwState
        };
        engine.StateChanged += () => Interlocked.Increment(ref stateChanges);

        Assert.False(engine.WinKeyLocked);
        Assert.False(engine.HardwareWinKeyLocked);

        // 1) Startup probe syncs hardware WinLock ON read-only.
        await engine.ProbeSecondaryInitialHardwareStateForTestAsync(
            new NHelperEngine.SecondaryHardwareProbeDeps(GetHardwareWinLock: () => hwState));
        Assert.True(engine.WinKeyLocked);
        Assert.True(engine.HardwareWinKeyLocked);
        Assert.Equal(1, Volatile.Read(ref stateChanges));

        // Redundant same-state refresh emits zero extra StateChanged notifications.
        Assert.False(engine.RefreshHardwareWinLockReadOnly("redundant"));
        Assert.Equal(1, Volatile.Read(ref stateChanges));

        // 2) Popup open sync reflects hardware unlock OFF off-thread.
        hwState = false;
        engine.RefreshHardwareUiStateOnPopupOpen();
        await engine.PendingPopupUiSyncTaskForTest!.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(engine.WinKeyLocked);
        Assert.False(engine.HardwareWinKeyLocked);
        Assert.Equal(2, Volatile.Read(ref stateChanges));

        // 3) Software WinLock ON MUST NEVER be clobbered when hardware reports unlocked (byte3 == 1 -> false).
        engine.SetWinKeyLock(true, showOsd: false);
        Assert.True(engine.WinKeyLocked);
        int changesAfterSwLock = Volatile.Read(ref stateChanges);

        hwState = false;
        Assert.False(engine.RefreshHardwareWinLockReadOnly("popup-open"));
        Assert.True(engine.WinKeyLocked);
        Assert.False(engine.HardwareWinKeyLocked);
        Assert.Equal(changesAfterSwLock, Volatile.Read(ref stateChanges));

        // 4) Unsupported BIOS (null) falls back safely without touching software WinLock.
        hwState = null;
        Assert.False(engine.RefreshHardwareWinLockReadOnly("unsupported"));
        Assert.True(engine.WinKeyLocked);

        // 5) Truthful hardware WinLock unlock via SetWinKeyLock(false):
        //    First clear software lock while hw is off, then simulate hardware lock ON.
        engine.SetWinKeyLock(false, showOsd: false);
        Assert.False(engine.WinKeyLocked);

        hwState = true;
        engine.HandleHardwareWinLockSyncRequested("wmi-touchpad");
        await engine.PendingHardwareWinLockSyncTaskForTest!.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(engine.WinKeyLocked);
        Assert.True(engine.HardwareWinKeyLocked);

        var osdSubtitles = new List<string?>();
        engine.StatusOsdRequested += (_, sub) => osdSubtitles.Add(sub);

        // 5a) Firmware refuses / does not support hardware unlock -> keeps WinKeyLocked=True and emits hardware-locked OSD (NEVER WinLock OFF!).
        var hwSetArgs = new List<bool>();
        engine.SetHardwareWinLockOverrideForTest = locked => { hwSetArgs.Add(locked); return false; };
        engine.SetWinKeyLock(false, showOsd: true);
        Assert.Equal(new[] { false }, hwSetArgs);
        Assert.True(engine.WinKeyLocked);
        Assert.True(engine.HardwareWinKeyLocked);
        Assert.Single(osdSubtitles);
        Assert.Equal(NHelper.Localization.Loc.Get("NH_OsdWinLockHardwareLocked"), osdSubtitles[0]);
        Assert.DoesNotContain(NHelper.Localization.Loc.Get("NH_OsdWinLockOff"), osdSubtitles);

        // 5b) Firmware accepts hardware unlock -> clears HardwareWinKeyLocked & WinKeyLocked and emits WinLock OFF OSD!
        osdSubtitles.Clear();
        hwSetArgs.Clear();
        engine.SetHardwareWinLockOverrideForTest = locked => { hwSetArgs.Add(locked); return true; };
        engine.SetWinKeyLock(false, showOsd: true);
        Assert.Equal(new[] { false }, hwSetArgs);
        Assert.False(engine.WinKeyLocked);
        Assert.False(engine.HardwareWinKeyLocked);
        Assert.Single(osdSubtitles);
        Assert.Equal(NHelper.Localization.Loc.Get("NH_OsdWinLockOff"), osdSubtitles[0]);

        // 6) Resume syncs hardware WinLock state alongside LCD Overdrive.
        hwState = true;
        await engine.HandleResumeForTestAsync();
        Assert.True(engine.WinKeyLocked);
        Assert.True(engine.HardwareWinKeyLocked);

        hwState = false;
        await engine.HandleResumeForTestAsync();
        Assert.False(engine.WinKeyLocked);
        Assert.False(engine.HardwareWinKeyLocked);

        // 7) InputEventsCoordinator triggers hardware WinLock sync after firmware/HID/hotkey events (hotkey runs off STA thread).
        var host = new FakeDynamicPowerInputHost();
        using var cts = new CancellationTokenSource();
        long fakeClock = 1000;
        using var coordinator = new InputEventsCoordinator(host, cts.Token, clockMs: () => fakeClock);

        coordinator.HandleFirmwareTouchpadToggled(true);
        coordinator.HandleFirmwareBacklightHotkeyChanged(0x4B);
        coordinator.HandleBacklightHidEvent(NHelper.Hooks.AcerRawHidEventKind.BacklightBrightnessUp);

        var onGlobalHotkey = typeof(InputEventsCoordinator).GetMethod(
            "OnGlobalHotkeyPressed",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(onGlobalHotkey);
        onGlobalHotkey!.Invoke(coordinator, new object[] { NHelperEngine.HotkeyIdWinLock });

        var onPhysicalMode = typeof(InputEventsCoordinator).GetMethod(
            "HandlePhysicalModeKey",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(onPhysicalMode);
        onPhysicalMode!.Invoke(coordinator, new object[] { "wmi" });

        // Wait deterministically for async Task.Run in HotkeyIdWinLock to enqueue "hotkey:winlock".
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!host.HardwareWinLockSyncSources.Contains("hotkey:winlock") && DateTime.UtcNow < deadline)
            await Task.Delay(10);

        Assert.Contains("wmi-touchpad", host.HardwareWinLockSyncSources);
        Assert.Contains("wmi-backlight-hotkey:0x4B", host.HardwareWinLockSyncSources);
        Assert.Contains("hid-backlight:BacklightBrightnessUp", host.HardwareWinLockSyncSources);
        Assert.Contains("hotkey:winlock", host.HardwareWinLockSyncSources);
        Assert.Contains("mode-key:wmi", host.HardwareWinLockSyncSources);
    }
}
