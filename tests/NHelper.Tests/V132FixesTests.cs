using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using NHelper.Engine;
using NHelper.Enums;
using NHelper.Helpers;
using NHelper.Localization;
using NHelper.Managers;
using NHelper.Ui;
using NHelper.Ui.Controls;
using Xunit;

namespace NHelper.Tests;

[Collection("AppEventsStatic")]
public class V132FixesTests
{
    // =========================================================================
    // Block 1 & Block 2: Deferred AMD SMU Apply + SMU Polling Suppression
    // =========================================================================

    [Fact]
    public async Task SetPowerMode_CompletesWmiAndFansBeforeDeferredSmuAfterSettleDelay()
    {
        PawnIo.ResetSmuPollingSuppressionForTest();
        try
        {
            using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange);
            engine.SkipHostSideEffectsForTest = true;
            engine.PowerModeSmuSettleMsForTest = 120;
            engine.PowerModeSmuPollingSuppressMsForTest = 1500;

            var gate = new object();
            var events = new List<string>();
            var sw = Stopwatch.StartNew();
            bool suppressedBeforeWmiMode = false;
            bool suppressedInsideSmu = false;
            double wmiModeCompletedMs = 0;
            double smuStartedMs = 0;

            engine.SetPowerModeOverrideForTest = _ =>
            {
                suppressedBeforeWmiMode = PawnIo.IsSmuPollingSuppressed;
                lock (gate) events.Add("wmi:mode");
                wmiModeCompletedMs = sw.Elapsed.TotalMilliseconds;
                return Task.CompletedTask;
            };

            engine.SetFansWithSettleOverrideForTest = (_, _, _) =>
            {
                lock (gate) events.Add("wmi:fans");
                return Task.FromResult(true);
            };

            engine.ReapplyAmdSmuOverrideForTest = (_, _, _, _) =>
            {
                smuStartedMs = sw.Elapsed.TotalMilliseconds;
                suppressedInsideSmu = PawnIo.IsSmuPollingSuppressed;
                lock (gate) events.Add("smu:reapply");
                return Task.FromResult(new AmdSmuApplyResult(true, "OK"));
            };

            await engine.SetPowerModeAsync(PowerProfile.Balanced, showOsd: false, trigger: "test");

            // Non-blocking: SetPowerModeAsync returns after WMI mode + fans, BEFORE deferred SMU runs.
            Assert.True(suppressedBeforeWmiMode);
            string[] beforeWait;
            lock (gate) beforeWait = events.ToArray();
            Assert.Equal(new[] { "wmi:mode", "wmi:fans" }, beforeWait);

            await engine.WaitPendingAmdSmuForTestAsync();

            string[] afterWait;
            lock (gate) afterWait = events.ToArray();
            Assert.Equal(new[] { "wmi:mode", "wmi:fans", "smu:reapply" }, afterWait);

            var elapsedMs = smuStartedMs - wmiModeCompletedMs;
            Assert.True(
                elapsedMs >= 90.0,
                $"Expected deferred SMU settle delay >= 90 ms after WMI mode switch, observed {elapsedMs:0.1} ms.");
            Assert.True(suppressedInsideSmu);
        }
        finally
        {
            PawnIo.ResetSmuPollingSuppressionForTest();
        }
    }

    [Fact]
    public async Task ApplyStartupHardware_CompletesWmiAndFansBeforeDeferredSmu()
    {
        PawnIo.ResetSmuPollingSuppressionForTest();
        try
        {
            using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange);
            engine.SkipHostSideEffectsForTest = true;
            engine.HasSavedPowerProfileForTest = true;
            engine.HasSavedCoolBoostForTest = true;
            engine.GetEcPowerModeOverrideForTest = () => null;
            engine.GetCoolBoostOverrideForTest = () => null;
            engine.PowerModeSmuSettleMsForTest = 80;
            engine.PowerModeSmuPollingSuppressMsForTest = 1500;

            var gate = new object();
            var events = new List<string>();
            bool suppressedInWmiMode = false;
            bool suppressedInSmu = false;

            engine.SetPowerModeOverrideForTest = _ =>
            {
                suppressedInWmiMode = PawnIo.IsSmuPollingSuppressed;
                lock (gate) events.Add("wmi:mode");
                return Task.CompletedTask;
            };

            engine.SetFansWithSettleOverrideForTest = (_, _, _) =>
            {
                lock (gate) events.Add("wmi:fans");
                return Task.FromResult(true);
            };

            engine.ReapplyAmdSmuOverrideForTest = (_, _, trigger, _) =>
            {
                suppressedInSmu = PawnIo.IsSmuPollingSuppressed;
                lock (gate) events.Add($"smu:{trigger}");
                return Task.FromResult(new AmdSmuApplyResult(true, "OK"));
            };

            await engine.RunStartupPipelineForTestAsync();

            Assert.True(suppressedInWmiMode);
            string[] beforeWait;
            lock (gate) beforeWait = events.ToArray();
            Assert.Equal(new[] { "wmi:mode", "wmi:fans" }, beforeWait);

            await engine.WaitPendingAmdSmuForTestAsync();

            string[] afterWait;
            lock (gate) afterWait = events.ToArray();
            Assert.Equal(new[] { "wmi:mode", "wmi:fans", "smu:startup" }, afterWait);
            Assert.True(suppressedInSmu);
        }
        finally
        {
            PawnIo.ResetSmuPollingSuppressionForTest();
        }
    }

    [Fact]
    public async Task SetPowerMode_RapidSwitchesDebouncePreviousDeferredSmuApply()
    {
        PawnIo.ResetSmuPollingSuppressionForTest();
        try
        {
            using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange);
            engine.SkipHostSideEffectsForTest = true;
            engine.PowerModeSmuSettleMsForTest = 180;
            engine.PowerModeSmuPollingSuppressMsForTest = 1500;
            engine.SetPowerModeOverrideForTest = _ => Task.CompletedTask;
            engine.SetFansWithSettleOverrideForTest = (_, _, _) => Task.FromResult(true);

            var gate = new object();
            var reappliedProfiles = new List<PowerProfile>();

            engine.ReapplyAmdSmuOverrideForTest = (profile, _, _, _) =>
            {
                lock (gate) reappliedProfiles.Add(profile);
                return Task.FromResult(new AmdSmuApplyResult(true, "OK"));
            };

            await engine.SetPowerModeAsync(PowerProfile.Performance, showOsd: false, trigger: "rapid-1");
            await engine.SetPowerModeAsync(PowerProfile.Turbo, showOsd: false, trigger: "rapid-2");
            await engine.SetPowerModeAsync(PowerProfile.Balanced, showOsd: false, trigger: "rapid-3");

            await engine.WaitPendingAmdSmuForTestAsync();

            PowerProfile[] applied;
            lock (gate) applied = reappliedProfiles.ToArray();
            Assert.Single(applied);
            Assert.Equal(PowerProfile.Balanced, applied[0]);
        }
        finally
        {
            PawnIo.ResetSmuPollingSuppressionForTest();
        }
    }

    [Fact]
    public async Task SetPowerMode_SchedulesDeferredSmuInsidePowerGate_SoStaleSwitchCannotCancelNewerMode()
    {
        PawnIo.ResetSmuPollingSuppressionForTest();
        using var smuGateHeld = new ManualResetEventSlim(false);
        using var releaseSmuGate = new ManualResetEventSlim(false);
        using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange);
        Task? smuGateBlocker = null;
        Task? fallbackReleaser = null;
        Task<(long Gen, object? Cts)>? gateWaiter = null;
        Task? switch1Task = null;
        try
        {
            engine.SkipHostSideEffectsForTest = true;
            engine.PowerModeSmuSettleMsForTest = 150;
            engine.PowerModeSmuPollingSuppressMsForTest = 1500;

            var smuReapplyGateField = typeof(NHelperEngine).GetField("_smuReapplyGate", BindingFlags.Instance | BindingFlags.NonPublic);
            var smuGenField = typeof(NHelperEngine).GetField("_smuApplyGeneration", BindingFlags.Instance | BindingFlags.NonPublic);
            var smuCtsField = typeof(NHelperEngine).GetField("_smuReapplyCts", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(smuReapplyGateField);
            Assert.NotNull(smuGenField);
            Assert.NotNull(smuCtsField);

            var smuReapplyGate = smuReapplyGateField!.GetValue(engine);
            Assert.NotNull(smuReapplyGate);

            var appliedGate = new object();
            var reappliedProfiles = new List<PowerProfile>();

            engine.SetPowerModeOverrideForTest = _ => Task.CompletedTask;
            engine.ReapplyAmdSmuOverrideForTest = (profile, _, _, _) =>
            {
                lock (appliedGate) reappliedProfiles.Add(profile);
                return Task.FromResult(new AmdSmuApplyResult(true, "OK"));
            };

            var gateAcquired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            long genBeforeRelease = 0;
            int hookArmed = 1;

            engine.SetFansWithSettleOverrideForTest = (_, _, _) =>
            {
                if (Interlocked.Exchange(ref hookArmed, 0) == 1)
                {
                    genBeforeRelease = (long)smuGenField!.GetValue(engine)!;

                    // Hold _smuReapplyGate while SetPowerModeCoreAsync completes fans so the ordering
                    // between ScheduleDeferredAmdSmuReapply and _powerGate.Release() is deterministic:
                    // - Bug (after Release): switch 1 releases _powerGate and blocks on _smuReapplyGate,
                    //   so gateWaiter immediately acquires _powerGate and observes unscheduled SMU state.
                    // - Fix (before Release): switch 1 holds _powerGate until _smuReapplyGate is released
                    //   and scheduling completes, so gateWaiter observes gen > genBeforeRelease and non-null CTS.
                    smuGateBlocker = Task.Run(() =>
                    {
                        lock (smuReapplyGate!)
                        {
                            smuGateHeld.Set();
                            releaseSmuGate.Wait(TimeSpan.FromSeconds(5));
                        }
                    });

                    Assert.True(smuGateHeld.Wait(TimeSpan.FromSeconds(2)), "Timed out acquiring _smuReapplyGate.");

                    gateWaiter = Task.Run(async () =>
                    {
                        var acquired = await engine.PowerGateForTest.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                        Assert.True(acquired, "Timed out waiting for _powerGate.");
                        try
                        {
                            var gen = (long)smuGenField!.GetValue(engine)!;
                            var cts = smuCtsField!.GetValue(engine);
                            gateAcquired.TrySetResult();
                            releaseSmuGate.Set();
                            return (gen, cts);
                        }
                        finally
                        {
                            releaseSmuGate.Set();
                            engine.PowerGateForTest.Release();
                        }
                    });

                    fallbackReleaser = Task.Run(async () =>
                    {
                        await Task.WhenAny(gateAcquired.Task, Task.Delay(250)).ConfigureAwait(false);
                        releaseSmuGate.Set();
                    });
                }

                return Task.FromResult(true);
            };

            switch1Task = engine.SetPowerModeAsync(PowerProfile.Performance, showOsd: false, trigger: "race-1");
            await switch1Task;

            Assert.NotNull(gateWaiter);
            var observed = await gateWaiter!;

            Assert.True(
                observed.Gen > genBeforeRelease,
                $"Expected _smuApplyGeneration > {genBeforeRelease} before _powerGate was released, observed {observed.Gen}.");
            Assert.NotNull(observed.Cts);

            // Release gateWaiter (already released) and run switch 2 (Balanced); only Balanced should apply.
            await engine.SetPowerModeAsync(PowerProfile.Balanced, showOsd: false, trigger: "race-2");
            await engine.WaitPendingAmdSmuForTestAsync();

            PowerProfile[] applied;
            lock (appliedGate) applied = reappliedProfiles.ToArray();
            Assert.Single(applied);
            Assert.Equal(PowerProfile.Balanced, applied[0]);
        }
        finally
        {
            releaseSmuGate.Set();
            if (smuGateBlocker != null) { try { await smuGateBlocker; } catch { } }
            if (fallbackReleaser != null) { try { await fallbackReleaser; } catch { } }
            if (gateWaiter != null) { try { await gateWaiter; } catch { } }
            if (switch1Task != null) { try { await switch1Task; } catch { } }
            PawnIo.ResetSmuPollingSuppressionForTest();
        }
    }

    [Fact]
    public async Task AppProfile_GameEntryWithSceneAndPreset_DeduplicatesAmdSmuToSingleDeferredApply()
    {
        PawnIo.ResetSmuPollingSuppressionForTest();
        try
        {
            using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange);
            engine.SkipHostSideEffectsForTest = true;
            engine.PowerModeSmuSettleMsForTest = 200;
            engine.PowerModeSmuPollingSuppressMsForTest = 1500;

            var gate = new object();
            var events = new List<string>();
            var reapplyCalls = new List<(PowerProfile Profile, string Trigger)>();
            var applyCalls = new List<(PowerProfile Profile, AmdSmuLimits Limits, string Trigger)>();
            bool suppressedDuringWmiMode = false;

            engine.SetPowerModeOverrideForTest = profile =>
            {
                suppressedDuringWmiMode = PawnIo.IsSmuPollingSuppressed;
                lock (gate) events.Add($"wmi:mode:{profile}");
                return Task.CompletedTask;
            };

            engine.SetFansWithSettleOverrideForTest = (_, _, _) =>
            {
                lock (gate) events.Add("wmi:fans");
                return Task.FromResult(true);
            };

            engine.ReapplyAmdSmuOverrideForTest = (profile, _, trigger, _) =>
            {
                lock (gate)
                {
                    reapplyCalls.Add((profile, trigger));
                    events.Add($"smu:reapply:{trigger}");
                }
                return Task.FromResult(new AmdSmuApplyResult(true, "OK"));
            };

            engine.ApplyAmdSmuOverrideForTest = (profile, _, limits, trigger, _) =>
            {
                lock (gate)
                {
                    applyCalls.Add((profile, limits, trigger));
                    events.Add($"smu:apply:{trigger}");
                }
                return Task.FromResult(new AmdSmuApplyResult(true, "OK", limits));
            };

            // Establish Balanced as the pre-rule baseline so entry (Performance) and restore (Balanced) are distinct.
            await engine.SetPowerModeAsync(PowerProfile.Balanced, showOsd: false, trigger: "baseline");
            await engine.WaitPendingAmdSmuForTestAsync();

            void ResetTrace()
            {
                lock (gate)
                {
                    events.Clear();
                    reapplyCalls.Clear();
                    applyCalls.Clear();
                }
                suppressedDuringWmiMode = false;
                PawnIo.ResetSmuPollingSuppressionForTest();
            }

            var scene = new Scene
            {
                Id = "scene-cs2",
                Name = "CS2 Gaming",
                SetProfile = true,
                Profile = PowerProfile.Performance,
                SetFan = true,
                Fan = AppFanMode.Auto
            };

            var cs2Rule = new AppProfileRule
            {
                Executable = "cs2.exe",
                DisplayName = "CS2",
                SceneId = scene.Id,
                AmdSmuPreset = "Max",
                Enabled = true
            };

            using var cts = new CancellationTokenSource();
            using var coordinator = new AppProfileCoordinator(
                engine,
                cts.Token,
                isEnabled: () => true,
                loadRules: () => new List<AppProfileRule> { cs2Rule },
                findScene: id => string.Equals(id, scene.Id, StringComparison.Ordinal) ? scene : null,
                persistActiveRule: _ => { });

            // 1. Game entry: Scene switches EC mode + fans with suppressed SMU reapply, then ONE deferred Max preset apply.
            ResetTrace();
            await coordinator.EvaluateRunningProcessesAsync(
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "cs2" });
            await engine.WaitPendingAmdSmuForTestAsync();

            Assert.True(suppressedDuringWmiMode);
            lock (gate)
            {
                Assert.Empty(reapplyCalls);
                Assert.Single(applyCalls);
                Assert.Equal(PowerProfile.Performance, applyCalls[0].Profile);
                Assert.Equal(new AmdSmuLimits(54, 54, 65, 93), applyCalls[0].Limits);
                Assert.Equal("app:cs2", applyCalls[0].Trigger);
                Assert.Equal(
                    new[] { "wmi:mode:Performance", "wmi:fans", "smu:apply:app:cs2" },
                    events.ToArray());
            }

            // 2. Game exit: Restore switches EC mode + fans first with suppression active, then ONE deferred app:restore SMU apply.
            ResetTrace();
            await coordinator.EvaluateRunningProcessesAsync(
                new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            await engine.WaitPendingAmdSmuForTestAsync();

            Assert.True(suppressedDuringWmiMode);
            lock (gate)
            {
                Assert.Empty(reapplyCalls);
                Assert.Single(applyCalls);
                Assert.Equal(PowerProfile.Balanced, applyCalls[0].Profile);
                Assert.Equal(
                    AmdRyzenSmuManager.GetDefaultLimits(PowerProfile.Balanced, onBattery: false),
                    applyCalls[0].Limits);
                Assert.Equal("app:restore", applyCalls[0].Trigger);
                Assert.Equal(
                    new[] { "wmi:mode:Balanced", "wmi:fans", "smu:apply:app:restore" },
                    events.ToArray());
            }

            // 3. Invalid preset fallback: Scene + unknown AmdSmuPreset falls back to ScheduleAmdSmuReapplyAsync (1 reapply, 0 apply).
            ResetTrace();
            var invalidPresetRule = new AppProfileRule
            {
                Executable = "invalidpreset.exe",
                DisplayName = "InvalidPreset",
                SceneId = scene.Id,
                AmdSmuPreset = "DoesNotExist",
                Enabled = true
            };

            using var invalidCoordinator = new AppProfileCoordinator(
                engine,
                cts.Token,
                isEnabled: () => true,
                loadRules: () => new List<AppProfileRule> { invalidPresetRule },
                findScene: id => string.Equals(id, scene.Id, StringComparison.Ordinal) ? scene : null,
                persistActiveRule: _ => { });

            await invalidCoordinator.EvaluateRunningProcessesAsync(
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "invalidpreset" });
            await engine.WaitPendingAmdSmuForTestAsync();

            Assert.True(suppressedDuringWmiMode);
            lock (gate)
            {
                Assert.Empty(applyCalls);
                Assert.Single(reapplyCalls);
                Assert.Equal(PowerProfile.Performance, reapplyCalls[0].Profile);
                Assert.Equal("app:invalidpreset", reapplyCalls[0].Trigger);
                Assert.Equal(
                    new[] { "wmi:mode:Performance", "wmi:fans", "smu:reapply:app:invalidpreset" },
                    events.ToArray());
            }
        }
        finally
        {
            PawnIo.ResetSmuPollingSuppressionForTest();
        }
    }

    [Fact]
    public async Task PawnIo_SuppressSmuPollingWindow_BlocksReadRyzenPmTableAndTelemetryPollerUntilExpiredAndScopeReleased()
    {
        PawnIo.ResetSmuPollingSuppressionForTest();
        try
        {
            var t0 = new DateTime(2026, 12, 20, 14, 0, 0, DateTimeKind.Utc);
            long nowTickMs = 10_000;
            var wallNow = t0;
            PawnIo.TickCountMsProviderForTest = () => nowTickMs;
            PawnIo.UtcNowProviderForTest = () => wallNow;

            Assert.False(PawnIo.IsSmuPollingSuppressed);

            PawnIo.SuppressSmuPollingFor(TimeSpan.FromMilliseconds(1500));
            Assert.Equal(t0.AddMilliseconds(1500), PawnIo.SuppressSmuPollingUntilUtc);
            Assert.True(PawnIo.IsSmuPollingSuppressed);

            // Shorter suppression request must never shrink an active longer window.
            PawnIo.SuppressSmuPollingFor(TimeSpan.FromMilliseconds(300));
            Assert.Equal(t0.AddMilliseconds(1500), PawnIo.SuppressSmuPollingUntilUtc);
            Assert.True(PawnIo.IsSmuPollingSuppressed);

            // Suppressed ReadRyzenPmTable short-circuits immediately to null.
            Assert.Null(PawnIo.ReadRyzenPmTable());

            // Wall-clock NTP jumps (forward +30s and backward -30s) must NOT expire or alter monotonic suppression.
            wallNow = t0.AddSeconds(30);
            Assert.True(PawnIo.IsSmuPollingSuppressed);
            wallNow = t0.AddSeconds(-30);
            Assert.True(PawnIo.IsSmuPollingSuppressed);
            wallNow = t0;

            // Verify NHelperEngine.ComputeRemainingEcSettleMs() uses monotonic TickCount64 (immune to wall-clock NTP jumps).
            using (var settleEngine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange))
            {
                settleEngine.SkipHostSideEffectsForTest = true;
                settleEngine.PowerModeSmuSettleMsForTest = 800;
                settleEngine.PowerModeSmuPollingSuppressMsForTest = 0;
                settleEngine.SetPowerModeOverrideForTest = _ => Task.CompletedTask;
                settleEngine.SetFansWithSettleOverrideForTest = (_, _, _) => Task.FromResult(true);

                await settleEngine.SetPowerModeAsync(PowerProfile.Balanced, showOsd: false, trigger: "monotonic-settle");
                Assert.Equal(800, settleEngine.ComputeRemainingEcSettleMs());

                wallNow = t0.AddSeconds(30);
                Assert.Equal(800, settleEngine.ComputeRemainingEcSettleMs());
                wallNow = t0.AddSeconds(-30);
                Assert.Equal(800, settleEngine.ComputeRemainingEcSettleMs());
                wallNow = t0;

                nowTickMs += 300;
                Assert.Equal(500, settleEngine.ComputeRemainingEcSettleMs());

                nowTickMs += 500;
                Assert.Equal(0, settleEngine.ComputeRemainingEcSettleMs());
            }

            // 1499ms elapsed from initial suppression -> still suppressed; 1500ms elapsed -> expired.
            nowTickMs = 10_000 + 1499;
            Assert.True(PawnIo.IsSmuPollingSuppressed);

            nowTickMs = 10_000 + 1500;
            Assert.False(PawnIo.IsSmuPollingSuppressed);
            Assert.Equal(DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc), PawnIo.SuppressSmuPollingUntilUtc);

            // Active scope keeps suppression on past the timestamp window, and double-dispose is idempotent.
            var scope = PawnIo.BeginSmuPollingSuppressionScope();
            Assert.True(PawnIo.IsSmuPollingSuppressed);
            nowTickMs += 10_000;
            wallNow = t0.AddSeconds(10);
            Assert.True(PawnIo.IsSmuPollingSuppressed);

            scope.Dispose();
            Assert.False(PawnIo.IsSmuPollingSuppressed);
            scope.Dispose();
            Assert.False(PawnIo.IsSmuPollingSuppressed);

            // TelemetryPoller integration: skips extended AMD PM-table probe while suppressed and preserves cached snapshot values.
            var host = new FakeTelemetryHost(
                new NTelemetrySnapshot(
                    CpuTempC: 55,
                    CpuWatts: 20.0,
                    CpuClockMhz: 3800,
                    CpuRpm: 2400,
                    GpuTempC: 45,
                    GpuRpm: 2200,
                    GpuSleepingD3: true,
                    GpuWatts: null,
                    GpuLoadPct: null,
                    GpuClockMhz: null,
                    IgpuLoadPct: 5,
                    BatteryPct: 80,
                    IsAcPower: true,
                    IsCharging: false,
                    BatteryRateW: 0.0,
                    PawnState: PawnIoDriverState.Running,
                    ActiveAppProfileName: null,
                    CalibrationRunning: false,
                    CalibrationStatusText: null,
                    CpuVcoreV: 1.12,
                    PmStapmW: 45.0,
                    PmSlowW: 50.0,
                    PmFastW: 58.0));

            int extCalls = 0;
            using var cts = new CancellationTokenSource();
            using var poller = new TelemetryPoller(host, cts.Token)
            {
                SkipExternalProbesForTest = true,
                ReadAmdExtendedTelemetryOverrideForTest = () =>
                {
                    extCalls++;
                    return new AmdExtendedTelemetry(
                        CoreVoltageV: 1.24,
                        StapmLimitW: 54.0,
                        SlowLimitW: 54.0,
                        FastLimitW: 65.0,
                        Igpu: null);
                }
            };

            PawnIo.SuppressSmuPollingFor(TimeSpan.FromMilliseconds(1500));
            Assert.True(PawnIo.IsSmuPollingSuppressed);

            // Tick 1 (odd): suppressed -> extended probe skipped, previous PM values retained.
            await poller.PollHardwareOnceAsync();
            Assert.Equal(0, extCalls);
            Assert.Equal(45.0, host.Telemetry.PmStapmW);
            Assert.Equal(1.12, host.Telemetry.CpuVcoreV);

            // Advance monotonic clock past the 1500ms suppression window.
            nowTickMs += 1500;
            Assert.False(PawnIo.IsSmuPollingSuppressed);

            // Tick 2 (even): extended probe only runs on odd ticks.
            await poller.PollHardwareOnceAsync();
            Assert.Equal(0, extCalls);
            Assert.Equal(45.0, host.Telemetry.PmStapmW);
            Assert.Equal(1.12, host.Telemetry.CpuVcoreV);

            // Tick 3 (odd): unsuppressed -> extended probe executes and updates snapshot.
            await poller.PollHardwareOnceAsync();
            Assert.Equal(1, extCalls);
            Assert.Equal(54.0, host.Telemetry.PmStapmW);
            Assert.Equal(54.0, host.Telemetry.PmSlowW);
            Assert.Equal(65.0, host.Telemetry.PmFastW);
            Assert.Equal(1.24, host.Telemetry.CpuVcoreV);
        }
        finally
        {
            PawnIo.ResetSmuPollingSuppressionForTest();
        }
    }

    [Fact]
    public void PawnIo_BeginSmuPollingSuppressionScope_DoesNotLeakCountWhenClockThrows()
    {
        PawnIo.ResetSmuPollingSuppressionForTest();
        try
        {
            PawnIo.TickCountMsProviderForTest = () => throw new InvalidOperationException("clock failure");

            Assert.Throws<InvalidOperationException>(
                () => PawnIo.BeginSmuPollingSuppressionScope(TimeSpan.FromMilliseconds(500)));

            // Restore monotonic clock without calling ResetSmuPollingSuppressionForTest yet:
            // leaked _activeSmuApplyScopes would keep IsSmuPollingSuppressed permanently true.
            PawnIo.TickCountMsProviderForTest = () => 10_000L;
            Assert.False(PawnIo.IsSmuPollingSuppressed);
        }
        finally
        {
            PawnIo.ResetSmuPollingSuppressionForTest();
        }
    }

    [Fact]
    public void AmdCpuTelemetry_WhenSmuPollingSuppressed_SkipsReadAmdSmnAndUsesEcFallbackTemp()
    {
        PawnIo.ResetSmuPollingSuppressionForTest();
        AmdCpuTelemetry.ResetBaselines();
        try
        {
            Assert.False(AmdCpuTelemetry.SmnMissLoggedForTest);
            PawnIo.TickCountMsProviderForTest = () => 10_000L;

            PawnIo.SuppressSmuPollingFor(TimeSpan.FromMilliseconds(1500));
            Assert.True(PawnIo.IsSmuPollingSuppressed);

            int smnCalls = 0;
            int raplCalls = 0;
            int msrClockCalls = 0;

            var suppressedTemp = AmdCpuTelemetry.ReadTemperatureOnlyCore(
                63,
                PawnIo.IsSmuPollingSuppressed,
                _ =>
                {
                    smnCalls++;
                    return 0x12340000u;
                });

            Assert.Equal(63.0, suppressedTemp);
            Assert.Equal(0, smnCalls);

            var suppressedSample = AmdCpuTelemetry.ReadSampleCore(
                63,
                PawnIo.IsSmuPollingSuppressed,
                readSmn: _ =>
                {
                    smnCalls++;
                    return 0x12340000u;
                },
                readRaplWatts: () =>
                {
                    raplCalls++;
                    return 28.5;
                },
                readMsrClock: () =>
                {
                    msrClockCalls++;
                    return 4150;
                },
                readWindowsClock: () => 3800);

            Assert.Equal(63.0, suppressedSample.TempC);
            Assert.Equal(28.5, suppressedSample.PowerWatts);
            Assert.Equal(4150, suppressedSample.ClockMhz);
            Assert.Equal(CpuTelemetrySource.EcWmi, suppressedSample.Source);
            Assert.Equal(0, smnCalls);
            Assert.Equal(1, raplCalls);
            Assert.Equal(1, msrClockCalls);
            Assert.False(AmdCpuTelemetry.SmnMissLoggedForTest);

            // Clear suppression -> SMN Tctl reads resume and decode into PawnIoSmu readings.
            PawnIo.ResetSmuPollingSuppressionForTest();
            Assert.False(PawnIo.IsSmuPollingSuppressed);

            // 72.0 C = 576 * 0.125 => raw = (72 * 8) << 21 = 0x48000000u (no 49 C offset bits set).
            const uint validTctlRaw = (72u * 8u) << 21;

            var liveTemp = AmdCpuTelemetry.ReadTemperatureOnlyCore(
                63,
                PawnIo.IsSmuPollingSuppressed,
                _ =>
                {
                    smnCalls++;
                    return validTctlRaw;
                });

            Assert.Equal(72.0, liveTemp);
            Assert.Equal(1, smnCalls);

            var liveSample = AmdCpuTelemetry.ReadSampleCore(
                63,
                PawnIo.IsSmuPollingSuppressed,
                readSmn: _ =>
                {
                    smnCalls++;
                    return validTctlRaw;
                },
                readRaplWatts: () =>
                {
                    raplCalls++;
                    return 31.2;
                },
                readMsrClock: () =>
                {
                    msrClockCalls++;
                    return 4325;
                },
                readWindowsClock: () => 3800);

            Assert.Equal(72.0, liveSample.TempC);
            Assert.Equal(31.2, liveSample.PowerWatts);
            Assert.Equal(4325, liveSample.ClockMhz);
            Assert.Equal(CpuTelemetrySource.PawnIoSmu, liveSample.Source);
            Assert.Equal(2, smnCalls);
            Assert.Equal(2, raplCalls);
            Assert.Equal(2, msrClockCalls);
            Assert.False(AmdCpuTelemetry.SmnMissLoggedForTest);
        }
        finally
        {
            AmdCpuTelemetry.ResetBaselines();
            PawnIo.ResetSmuPollingSuppressionForTest();
        }
    }

    // =========================================================================
    // Block 3: AMD Ryzen SMU MP1 Mailbox Pre-Write Busy Guard & PSMU Fallback
    // =========================================================================

    [Fact]
    public void SendMp1CommandCore_WhenMailboxBusyZero_WritesNothingReleasesPciLockSleeps300MsAndAbortsAfter2Retries()
    {
        bool pciLockHeld = false;
        int lockAcquires = 0;
        int lockReleases = 0;
        var writes = new List<(uint Addr, uint Value)>();
        var sleeps = new List<(int DelayMs, bool LockHeldDuringSleep)>();

        var io = new AmdRyzenSmuManager.SmuIoOps(
            GetCodeName: () => 23,
            WithPciLock: (action, _) =>
            {
                pciLockHeld = true;
                lockAcquires++;
                try
                {
                    return action();
                }
                finally
                {
                    pciLockHeld = false;
                    lockReleases++;
                }
            },
            ReadRegister: _ => 0u,
            WriteRegister: (addr, val) =>
            {
                writes.Add((addr, val));
                return true;
            },
            SendRsmuCommand: (_, _) => null,
            SleepMs: ms => sleeps.Add((ms, pciLockHeld)),
            BypassEnvironmentChecks: true);

        var result = AmdRyzenSmuManager.SendMp1CommandCore(
            AmdRyzenSmuManager.Mp1AddrRspDefault,
            AmdRyzenSmuManager.Mp1CmdSetStapmLimit,
            45000u,
            io);

        Assert.Equal(AmdRyzenSmuManager.Mp1CommandOutcome.BusyOrTimeout, result.Outcome);
        Assert.Equal(0u, result.Response);
        Assert.Empty(writes);
        Assert.Equal(3, lockAcquires);
        Assert.Equal(3, lockReleases);
        Assert.False(pciLockHeld);
        Assert.Equal(
            new[] { (300, false), (300, false) },
            sleeps.ToArray());
    }

    [Fact]
    public void SendMp1CommandCore_WhenBusyTwiceThenIdle_SucceedsOnSecondRetry()
    {
        bool pciLockHeld = false;
        int lockAcquires = 0;
        int lockReleases = 0;
        var readQueue = new Queue<uint>(new[] { 0u, 0u, 1u, 1u });
        var writes = new List<(int Attempt, uint Addr, uint Value)>();
        var sleeps = new List<(int DelayMs, bool LockHeldDuringSleep)>();

        var io = new AmdRyzenSmuManager.SmuIoOps(
            GetCodeName: () => 23,
            WithPciLock: (action, _) =>
            {
                pciLockHeld = true;
                lockAcquires++;
                try
                {
                    return action();
                }
                finally
                {
                    pciLockHeld = false;
                    lockReleases++;
                }
            },
            ReadRegister: _ => readQueue.Dequeue(),
            WriteRegister: (addr, val) =>
            {
                writes.Add((lockAcquires - 1, addr, val));
                return true;
            },
            SendRsmuCommand: (_, _) => null,
            SleepMs: ms => sleeps.Add((ms, pciLockHeld)),
            BypassEnvironmentChecks: true);

        var result = AmdRyzenSmuManager.SendMp1CommandCore(
            AmdRyzenSmuManager.Mp1AddrRspDefault,
            AmdRyzenSmuManager.Mp1CmdSetStapmLimit,
            45000u,
            io);

        Assert.True(result.IsOk);
        Assert.Equal(AmdRyzenSmuManager.Mp1CommandOutcome.Ok, result.Outcome);
        Assert.Equal(AmdRyzenSmuManager.SmuStatusOk, result.Response);
        Assert.Equal(3, lockAcquires);
        Assert.Equal(3, lockReleases);
        Assert.False(pciLockHeld);
        Assert.Empty(readQueue);
        Assert.Equal(
            new[] { (300, false), (300, false) },
            sleeps.ToArray());
        Assert.Equal(8, writes.Count);
        Assert.All(writes, w => Assert.Equal(2, w.Attempt));
        Assert.Equal((2, AmdRyzenSmuManager.Mp1AddrMsg, AmdRyzenSmuManager.Mp1CmdSetStapmLimit), writes[^1]);
    }

    [Fact]
    public async Task SendMp1CommandCore_CancellationDuring300MsBusyRetry_AbortsImmediatelyWithoutWrites()
    {
        using var cts = new CancellationTokenSource();
        using var firstCheckDone = new ManualResetEventSlim(false);

        int lockAcquires = 0;
        int lockReleases = 0;
        int readCalls = 0;
        var writes = new List<(uint Addr, uint Value)>();
        var unexpectedSleeps = new List<int>();

        var io = new AmdRyzenSmuManager.SmuIoOps(
            GetCodeName: () => 23,
            WithPciLock: (action, _) =>
            {
                Interlocked.Increment(ref lockAcquires);
                try
                {
                    return action();
                }
                finally
                {
                    Interlocked.Increment(ref lockReleases);
                }
            },
            ReadRegister: _ =>
            {
                if (Interlocked.Increment(ref readCalls) == 1)
                    firstCheckDone.Set();
                return 0u;
            },
            WriteRegister: (addr, val) =>
            {
                lock (writes) writes.Add((addr, val));
                return true;
            },
            SendRsmuCommand: (_, _) => null,
            SleepMs: ms => { lock (unexpectedSleeps) unexpectedSleeps.Add(ms); },
            BypassEnvironmentChecks: true);

        var sendTask = Task.Run(() => AmdRyzenSmuManager.SendMp1CommandCore(
            AmdRyzenSmuManager.Mp1AddrRspDefault,
            AmdRyzenSmuManager.Mp1CmdSetStapmLimit,
            45000u,
            io,
            cts.Token));

        Assert.True(firstCheckDone.Wait(TimeSpan.FromSeconds(2)), "Timed out waiting for initial MP1 pre-write check.");
        var sw = Stopwatch.StartNew();
        Thread.Sleep(30);
        cts.Cancel();

        var result = await sendTask.WaitAsync(TimeSpan.FromSeconds(2));
        sw.Stop();

        Assert.Equal(AmdRyzenSmuManager.Mp1CommandOutcome.Canceled, result.Outcome);
        Assert.True(result.IsCanceled);
        Assert.True(
            sw.ElapsedMilliseconds < 240,
            $"Expected immediate wakeup from 300 ms retry wait after cancellation (< 240 ms), observed {sw.ElapsedMilliseconds} ms.");
        Assert.Empty(writes);
        Assert.Empty(unexpectedSleeps);
        Assert.Equal(1, Volatile.Read(ref lockAcquires));
        Assert.Equal(1, Volatile.Read(ref lockReleases));

        // Non-canceled Global\Access_PCI mutex timeout (WithPciLock returns null) retries twice with 300ms backoff and writes nothing.
        int mutexAttempts = 0;
        var mutexWrites = new List<(uint Addr, uint Value)>();
        var mutexSleeps = new List<int>();

        var mutexTimeoutIo = new AmdRyzenSmuManager.SmuIoOps(
            GetCodeName: () => 23,
            WithPciLock: (_, _) =>
            {
                mutexAttempts++;
                return null;
            },
            ReadRegister: _ => AmdRyzenSmuManager.SmuStatusOk,
            WriteRegister: (addr, val) =>
            {
                mutexWrites.Add((addr, val));
                return true;
            },
            SendRsmuCommand: (_, _) => null,
            SleepMs: ms => mutexSleeps.Add(ms),
            BypassEnvironmentChecks: true);

        var mutexRes = AmdRyzenSmuManager.SendMp1CommandCore(
            AmdRyzenSmuManager.Mp1AddrRspDefault,
            AmdRyzenSmuManager.Mp1CmdSetStapmLimit,
            45000u,
            mutexTimeoutIo,
            CancellationToken.None);

        Assert.Equal(AmdRyzenSmuManager.Mp1CommandOutcome.BusyOrTimeout, mutexRes.Outcome);
        Assert.True(mutexRes.IsBusyOrTimeout);
        Assert.Equal(0u, mutexRes.Response);
        Assert.Equal(3, mutexAttempts);
        Assert.Empty(mutexWrites);
        Assert.Equal(new[] { 300, 300 }, mutexSleeps.ToArray());
    }

    [Fact]
    public void ApplyCore_OnPostDispatchTimeout_AbortsRemainingCommandsAndSkipsPsmuFallback()
    {
        AmdRyzenSmuManager.ResetVerificationCache();
        try
        {
            var limits = new AmdSmuLimits(45, 50, 58, 90);

            // Subcase A: Rembrandt (10, unconfirmed) — STAPM (0x14) times out after dispatch -> abort entire series & skip PSMU 0x31.
            AmdRyzenSmuManager.Mp1VerifiedForTest = true;
            var dispatchedA = new List<uint>();
            int rsmuCallsA = 0;
            uint? activeCmdA = null;

            var ioA = new AmdRyzenSmuManager.SmuIoOps(
                GetCodeName: () => 10,
                WithPciLock: (action, _) => action(),
                ReadRegister: _ =>
                {
                    if (activeCmdA is null) return AmdRyzenSmuManager.SmuStatusOk; // pre-check idle
                    return 0u; // post-dispatch timeout across MaxRetries polls
                },
                WriteRegister: (addr, val) =>
                {
                    if (addr == AmdRyzenSmuManager.Mp1AddrMsg)
                    {
                        dispatchedA.Add(val);
                        activeCmdA = val;
                    }
                    return true;
                },
                SendRsmuCommand: (_, _) =>
                {
                    rsmuCallsA++;
                    return new ulong[] { 1 };
                },
                SleepMs: _ => { },
                BypassEnvironmentChecks: true);

            var resA = AmdRyzenSmuManager.ApplyCore(PowerProfile.Performance, onBattery: false, limits, "test:timeout-a", ioA);

            Assert.Equal(new[] { AmdRyzenSmuManager.Mp1CmdSetStapmLimit }, dispatchedA.ToArray());
            Assert.Equal(0, rsmuCallsA);
            Assert.False(resA.Ok);
            Assert.False(resA.PartialSuccess);
            Assert.Equal(0, resA.AppliedCount);

            // Subcase B: Phoenix (23) — STAPM (0x14) succeeds, Slow (0x16) times out post-dispatch -> Fast/Temp NEVER sent.
            AmdRyzenSmuManager.ResetVerificationCache();
            AmdRyzenSmuManager.Mp1VerifiedForTest = true;
            var dispatchedB = new List<uint>();
            int rsmuCallsB = 0;
            uint? activeCmdB = null;

            var ioB = new AmdRyzenSmuManager.SmuIoOps(
                GetCodeName: () => 23,
                WithPciLock: (action, _) => action(),
                ReadRegister: _ =>
                {
                    if (activeCmdB is null) return AmdRyzenSmuManager.SmuStatusOk; // pre-check idle
                    if (activeCmdB == AmdRyzenSmuManager.Mp1CmdSetStapmLimit)
                    {
                        activeCmdB = null;
                        return AmdRyzenSmuManager.SmuStatusOk;
                    }
                    return 0u; // Slow (0x16) post-dispatch timeout
                },
                WriteRegister: (addr, val) =>
                {
                    if (addr == AmdRyzenSmuManager.Mp1AddrMsg)
                    {
                        dispatchedB.Add(val);
                        activeCmdB = val;
                    }
                    return true;
                },
                SendRsmuCommand: (_, _) =>
                {
                    rsmuCallsB++;
                    return new ulong[] { 1 };
                },
                SleepMs: _ => { },
                BypassEnvironmentChecks: true);

            var resB = AmdRyzenSmuManager.ApplyCore(PowerProfile.Performance, onBattery: false, limits, "test:timeout-b", ioB);

            Assert.Equal(
                new[] { AmdRyzenSmuManager.Mp1CmdSetStapmLimit, AmdRyzenSmuManager.Mp1CmdSetSlowLimit },
                dispatchedB.ToArray());
            Assert.Equal(0, rsmuCallsB);
            Assert.True(resB.Ok);
            Assert.True(resB.PartialSuccess);
            Assert.Equal(1, resB.AppliedCount);
        }
        finally
        {
            AmdRyzenSmuManager.ResetVerificationCache();
        }
    }

    [Fact]
    public void ApplyCore_IoError_AbortsRemainingCommands()
    {
        AmdRyzenSmuManager.ResetVerificationCache();
        try
        {
            AmdRyzenSmuManager.Mp1VerifiedForTest = true;
            var limits = new AmdSmuLimits(45, 50, 58, 90);
            int readCount = 0;
            int writeCount = 0;
            int rsmuCalls = 0;

            var io = new AmdRyzenSmuManager.SmuIoOps(
                GetCodeName: () => 23,
                WithPciLock: (action, _) => action(),
                ReadRegister: _ =>
                {
                    readCount++;
                    return null; // pre-write ReadRegister fails -> Mp1CommandOutcome.IoError
                },
                WriteRegister: (_, _) =>
                {
                    writeCount++;
                    return true;
                },
                SendRsmuCommand: (_, _) =>
                {
                    rsmuCalls++;
                    return new ulong[] { 1 };
                },
                SleepMs: _ => { },
                BypassEnvironmentChecks: true);

            var res = AmdRyzenSmuManager.ApplyCore(PowerProfile.Performance, onBattery: false, limits, "test:io-error", io);

            Assert.Equal(1, readCount);
            Assert.Equal(0, writeCount);
            Assert.Equal(0, rsmuCalls);
            Assert.False(res.Ok);
            Assert.False(res.PartialSuccess);
            Assert.Equal(0, res.AppliedCount);
        }
        finally
        {
            AmdRyzenSmuManager.ResetVerificationCache();
        }
    }

    [Fact]
    public void ApplyCore_Psmu0x31Fallback_OnlyOnExplicitNonZeroRejectionForUnconfirmedFamily()
    {
        AmdRyzenSmuManager.ResetVerificationCache();
        try
        {
            var limits = new AmdSmuLimits(45, 50, 58, 90);

            static AmdRyzenSmuManager.SmuIoOps CreateIo(
                int codeName,
                Func<uint, uint> responseForCommand,
                List<(uint Cmd, uint Arg0)> rsmuCalls,
                bool preWriteBusy = false)
            {
                uint? activeCmd = null;
                return new AmdRyzenSmuManager.SmuIoOps(
                    GetCodeName: () => codeName,
                    WithPciLock: (action, _) => action(),
                    ReadRegister: _ =>
                    {
                        if (preWriteBusy) return 0u;
                        if (activeCmd is null) return AmdRyzenSmuManager.SmuStatusOk;
                        var cmd = activeCmd.Value;
                        activeCmd = null;
                        return responseForCommand(cmd);
                    },
                    WriteRegister: (addr, val) =>
                    {
                        if (addr == AmdRyzenSmuManager.Mp1AddrMsg)
                            activeCmd = val;
                        return true;
                    },
                    SendRsmuCommand: (cmd, arg0) =>
                    {
                        rsmuCalls.Add((cmd, arg0));
                        return new ulong[] { 1 };
                    },
                    SleepMs: _ => { },
                    BypassEnvironmentChecks: true);
            }

            // Subcase 1: Rembrandt (10, unconfirmed), STAPM (0x14) explicitly rejected (0xFE) -> PSMU 0x31 fallback fires once.
            AmdRyzenSmuManager.ResetVerificationCache();
            AmdRyzenSmuManager.Mp1VerifiedForTest = true;
            var rsmu1 = new List<(uint Cmd, uint Arg0)>();
            var io1 = CreateIo(10, cmd => cmd == AmdRyzenSmuManager.Mp1CmdSetStapmLimit ? 0xFEu : AmdRyzenSmuManager.SmuStatusOk, rsmu1);
            var res1 = AmdRyzenSmuManager.ApplyCore(PowerProfile.Performance, false, limits, "test:fb-1", io1);

            Assert.True(res1.Ok);
            Assert.Single(rsmu1);
            Assert.Equal((AmdRyzenSmuManager.PsmuCmdSetStapmFallback, 45000u), rsmu1[0]);

            // Subcase 2: Phoenix (23, confirmed family), STAPM (0x14) explicitly rejected (0xFE) -> PSMU 0x31 fallback skipped.
            AmdRyzenSmuManager.ResetVerificationCache();
            AmdRyzenSmuManager.Mp1VerifiedForTest = true;
            var rsmu2 = new List<(uint Cmd, uint Arg0)>();
            var io2 = CreateIo(23, cmd => cmd == AmdRyzenSmuManager.Mp1CmdSetStapmLimit ? 0xFEu : AmdRyzenSmuManager.SmuStatusOk, rsmu2);
            var res2 = AmdRyzenSmuManager.ApplyCore(PowerProfile.Performance, false, limits, "test:fb-2", io2);

            Assert.Empty(rsmu2);
            Assert.True(res2.PartialSuccess);
            Assert.Equal(3, res2.AppliedCount);

            // Subcase 3: Rembrandt (10) succeeds once on STAPM (0x14) (runtime-confirmed) -> later 0xFE skips PSMU 0x31.
            AmdRyzenSmuManager.ResetVerificationCache();
            AmdRyzenSmuManager.Mp1VerifiedForTest = true;
            var rsmu3 = new List<(uint Cmd, uint Arg0)>();
            var io3Ok = CreateIo(10, _ => AmdRyzenSmuManager.SmuStatusOk, rsmu3);
            var res3First = AmdRyzenSmuManager.ApplyCore(PowerProfile.Performance, false, limits, "test:fb-3a", io3Ok);
            Assert.True(res3First.Ok);
            Assert.False(res3First.PartialSuccess);
            Assert.Empty(rsmu3);

            var io3Reject = CreateIo(10, cmd => cmd == AmdRyzenSmuManager.Mp1CmdSetStapmLimit ? 0xFEu : AmdRyzenSmuManager.SmuStatusOk, rsmu3);
            var res3Second = AmdRyzenSmuManager.ApplyCore(PowerProfile.Performance, false, limits, "test:fb-3b", io3Reject);
            Assert.Empty(rsmu3);
            Assert.True(res3Second.PartialSuccess);
            Assert.Equal(3, res3Second.AppliedCount);

            // Subcase 4: Rembrandt (10, unconfirmed), STAPM (0x14) pre-write busy (0) -> PSMU 0x31 fallback skipped.
            AmdRyzenSmuManager.ResetVerificationCache();
            AmdRyzenSmuManager.Mp1VerifiedForTest = true;
            var rsmu4 = new List<(uint Cmd, uint Arg0)>();
            var io4 = CreateIo(10, _ => 0u, rsmu4, preWriteBusy: true);
            var res4 = AmdRyzenSmuManager.ApplyCore(PowerProfile.Performance, false, limits, "test:fb-4", io4);

            Assert.Empty(rsmu4);
            Assert.False(res4.Ok);
            Assert.Equal(0, res4.AppliedCount);
            Assert.False(AmdRyzenSmuManager.ShouldAllowPsmuStapmFallback(
                10,
                new AmdRyzenSmuManager.Mp1CommandResult(AmdRyzenSmuManager.Mp1CommandOutcome.BusyOrTimeout, 0u)));
        }
        finally
        {
            AmdRyzenSmuManager.ResetVerificationCache();
        }
    }

    [Fact]
    public void ApplyCore_Cezanne0x03B10564_PreWriteBusyGuardAndExplicitRejectionFallback()
    {
        AmdRyzenSmuManager.ResetVerificationCache();
        try
        {
            var limits = new AmdSmuLimits(45, 50, 58, 90);

            // Case 1: Cezanne (codeName = 13 -> 0x03B10564) without Mp1VerifiedForTest.
            // Pre-write busy (0) on 0x03B10564 -> writes nothing, sleeps [300, 300], returns failure, never calls SendRsmuCommand.
            var readAddrs1 = new List<uint>();
            var writes1 = new List<(uint Addr, uint Value)>();
            var sleeps1 = new List<int>();
            var rsmuCalls1 = new List<(uint Cmd, uint Arg0)>();

            var io1 = new AmdRyzenSmuManager.SmuIoOps(
                GetCodeName: () => 13,
                WithPciLock: (action, _) => action(),
                ReadRegister: addr =>
                {
                    readAddrs1.Add(addr);
                    return 0u;
                },
                WriteRegister: (addr, val) =>
                {
                    writes1.Add((addr, val));
                    return true;
                },
                SendRsmuCommand: (cmd, arg0) =>
                {
                    rsmuCalls1.Add((cmd, arg0));
                    return new ulong[] { 1 };
                },
                SleepMs: ms => sleeps1.Add(ms),
                BypassEnvironmentChecks: true);

            var res1 = AmdRyzenSmuManager.ApplyCore(PowerProfile.Performance, onBattery: false, limits, "test:cezanne-busy", io1);

            Assert.False(res1.Ok);
            Assert.Equal(0, res1.AppliedCount);
            Assert.Empty(writes1);
            Assert.Equal(new[] { 300, 300 }, sleeps1.ToArray());
            Assert.Empty(rsmuCalls1);
            Assert.Equal(3, readAddrs1.Count);
            Assert.All(readAddrs1, addr => Assert.Equal(AmdRyzenSmuManager.Mp1AddrRspRenoirCezanne, addr));
            Assert.DoesNotContain(AmdRyzenSmuManager.Mp1AddrRspDefault, readAddrs1);

            // Case 2: Probe (0x02) succeeds on 0x03B10564, then STAPM (0x14) explicitly rejects (0xFE) on 0x03B10564.
            // Cezanne (13) is not in ConfirmedMp1StapmFamilies -> PSMU 0x31 fallback fires once with (0x31, 45000),
            // and all response register reads/writes target 0x03B10564 (never 0x03B10578).
            AmdRyzenSmuManager.ResetVerificationCache();
            var readAddrs2 = new List<uint>();
            var writeAddrs2 = new List<uint>();
            var dispatchedCmds2 = new List<uint>();
            var rsmuCalls2 = new List<(uint Cmd, uint Arg0)>();
            uint? activeCmd2 = null;

            var io2 = new AmdRyzenSmuManager.SmuIoOps(
                GetCodeName: () => 13,
                WithPciLock: (action, _) => action(),
                ReadRegister: addr =>
                {
                    readAddrs2.Add(addr);
                    if (activeCmd2 is null) return AmdRyzenSmuManager.SmuStatusOk;
                    var cmd = activeCmd2.Value;
                    activeCmd2 = null;
                    return cmd == AmdRyzenSmuManager.Mp1CmdSetStapmLimit
                        ? 0xFEu
                        : AmdRyzenSmuManager.SmuStatusOk;
                },
                WriteRegister: (addr, val) =>
                {
                    writeAddrs2.Add(addr);
                    if (addr == AmdRyzenSmuManager.Mp1AddrMsg)
                    {
                        dispatchedCmds2.Add(val);
                        activeCmd2 = val;
                    }
                    return true;
                },
                SendRsmuCommand: (cmd, arg0) =>
                {
                    rsmuCalls2.Add((cmd, arg0));
                    return new ulong[] { 1 };
                },
                SleepMs: _ => { },
                BypassEnvironmentChecks: true);

            var res2 = AmdRyzenSmuManager.ApplyCore(PowerProfile.Performance, onBattery: false, limits, "test:cezanne-reject", io2);

            Assert.True(res2.Ok);
            Assert.False(res2.PartialSuccess);
            Assert.Equal(4, res2.AppliedCount);
            Assert.True(AmdRyzenSmuManager.IsMp1VerifiedFor(AmdRyzenSmuManager.Mp1AddrRspRenoirCezanne));
            Assert.False(AmdRyzenSmuManager.IsMp1VerifiedFor(AmdRyzenSmuManager.Mp1AddrRspDefault));
            Assert.Equal(
                new[]
                {
                    AmdRyzenSmuManager.Mp1CmdGetSmuVersion,
                    AmdRyzenSmuManager.Mp1CmdSetStapmLimit,
                    AmdRyzenSmuManager.Mp1CmdSetSlowLimit,
                    AmdRyzenSmuManager.Mp1CmdSetFastLimit,
                    AmdRyzenSmuManager.Mp1CmdSetTctlTemp
                },
                dispatchedCmds2.ToArray());
            Assert.Single(rsmuCalls2);
            Assert.Equal((AmdRyzenSmuManager.PsmuCmdSetStapmFallback, 45000u), rsmuCalls2[0]);
            Assert.NotEmpty(readAddrs2);
            Assert.All(readAddrs2, addr => Assert.Equal(AmdRyzenSmuManager.Mp1AddrRspRenoirCezanne, addr));
            Assert.Contains(AmdRyzenSmuManager.Mp1AddrRspRenoirCezanne, writeAddrs2);
            Assert.DoesNotContain(AmdRyzenSmuManager.Mp1AddrRspDefault, readAddrs2);
            Assert.DoesNotContain(AmdRyzenSmuManager.Mp1AddrRspDefault, writeAddrs2);
        }
        finally
        {
            AmdRyzenSmuManager.ResetVerificationCache();
        }
    }

    [Fact]
    public void ReapplyIfManagedCore_CancellationBetweenCoAndApply_SkipsApplyAndCrashGuard()
    {
        using var settingsScope = SettingsManager.UseInMemoryStoreForTest();
        AmdRyzenSmuManager.ResetVerificationCache();
        CrashGuard.MarkAllClean();
        try
        {
            var limits = new AmdSmuLimits(45, 50, 58, 90);

            // Part A: Cancellation triggered between Curve Optimizer apply and power-limit apply skips applyLimits & CrashGuard.
            using var ctsA = new CancellationTokenSource();
            bool coCalled = false;
            bool applyCalled = false;

            var resA = AmdRyzenSmuManager.ReapplyIfManagedCore(
                PowerProfile.Performance,
                onBattery: false,
                trigger: "test:cancel-after-co",
                loadCoOffset: () => -15,
                canRunHardware: () => true,
                applyCo: (offset, _, _) =>
                {
                    coCalled = true;
                    ctsA.Cancel();
                    return new AmdCoApplyResult(true, "OK", offset);
                },
                isManaged: () => true,
                hasSavedFor: (_, _) => true,
                loadFor: (_, _) => limits,
                applyLimits: (_, _, lim, _, _) =>
                {
                    applyCalled = true;
                    return new AmdSmuApplyResult(true, "OK", lim);
                },
                ct: ctsA.Token);

            Assert.True(coCalled);
            Assert.False(applyCalled);
            Assert.False(resA.Ok);
            Assert.Equal(TuningDomains.None, CrashGuard.ActiveDirty);

            // Part B1: ApplyCore with an already-canceled token performs zero hardware reads/writes and keeps CrashGuard clean.
            AmdRyzenSmuManager.Mp1VerifiedForTest = true;
            using var ctsPreCanceled = new CancellationTokenSource();
            ctsPreCanceled.Cancel();

            var writesPre = new List<(uint Addr, uint Value)>();
            int rsmuCallsPre = 0;

            var ioPre = new AmdRyzenSmuManager.SmuIoOps(
                GetCodeName: () => 23,
                WithPciLock: (action, _) => action(),
                ReadRegister: _ => AmdRyzenSmuManager.SmuStatusOk,
                WriteRegister: (addr, val) =>
                {
                    writesPre.Add((addr, val));
                    return true;
                },
                SendRsmuCommand: (_, _) =>
                {
                    rsmuCallsPre++;
                    return new ulong[] { 1 };
                },
                SleepMs: _ => { },
                BypassEnvironmentChecks: true);

            var resPre = AmdRyzenSmuManager.ApplyCore(
                PowerProfile.Performance,
                onBattery: false,
                limits,
                "test:apply-pre-canceled",
                ioPre,
                ctsPreCanceled.Token);

            Assert.Empty(writesPre);
            Assert.Equal(0, rsmuCallsPre);
            Assert.False(resPre.Ok);
            Assert.Equal(0, resPre.AppliedCount);
            Assert.Equal(TuningDomains.None, CrashGuard.ActiveDirty);

            // Part B2: ApplyCore canceled during STAPM busy retry aborts with zero writes, zero RSMU fallback calls, and clean CrashGuard.
            AmdRyzenSmuManager.ResetVerificationCache();
            AmdRyzenSmuManager.Mp1VerifiedForTest = true;
            using var ctsDuringRetry = new CancellationTokenSource();

            var writesRetry = new List<(uint Addr, uint Value)>();
            var waitDelays = new List<int>();
            int rsmuCallsRetry = 0;

            var ioRetry = new AmdRyzenSmuManager.SmuIoOps(
                GetCodeName: () => 10, // Rembrandt (unconfirmed): proves PSMU 0x31 fallback is skipped on cancellation
                WithPciLock: (action, _) => action(),
                ReadRegister: _ => 0u, // STAPM pre-write busy
                WriteRegister: (addr, val) =>
                {
                    writesRetry.Add((addr, val));
                    return true;
                },
                SendRsmuCommand: (_, _) =>
                {
                    rsmuCallsRetry++;
                    return new ulong[] { 1 };
                },
                SleepMs: _ => { },
                BypassEnvironmentChecks: true,
                WaitBusyRetryMs: (ms, _) =>
                {
                    waitDelays.Add(ms);
                    ctsDuringRetry.Cancel();
                    return true;
                });

            var resRetry = AmdRyzenSmuManager.ApplyCore(
                PowerProfile.Performance,
                onBattery: false,
                limits,
                "test:apply-retry-canceled",
                ioRetry,
                ctsDuringRetry.Token);

            Assert.Equal(new[] { 300 }, waitDelays.ToArray());
            Assert.Empty(writesRetry);
            Assert.Equal(0, rsmuCallsRetry);
            Assert.False(resRetry.Ok);
            Assert.False(resRetry.PartialSuccess);
            Assert.Equal(0, resRetry.AppliedCount);
            Assert.Equal(TuningDomains.None, CrashGuard.ActiveDirty);
        }
        finally
        {
            CrashGuard.MarkAllClean();
            AmdRyzenSmuManager.ResetVerificationCache();
        }
    }

    // =========================================================================
    // Block 4: CrashGuard Armed Across Tray Exit & SessionEnded with Event 41
    // =========================================================================

    [Fact]
    public void CrashGuard_AmdSmuOnManualTrayExit_TripsWithEvent41AndClearsCleanlyWithoutEvent41()
    {
        using var settingsScope = SettingsManager.UseInMemoryStoreForTest();

        var bootT0 = new DateTime(2026, 12, 20, 8, 0, 0, DateTimeKind.Utc);
        var exitUtc = bootT0.AddMinutes(40);
        var bootT1 = bootT0.AddHours(2);

        // Verify pure & DI CrashGuard manual-exit transitions.
        var memDirty = TuningDomains.AmdSmu;
        var memStore = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);

        CrashGuard.MarkCleanOnManualTrayExit(
            getActiveDirty: () => memDirty,
            queryLatestEvent41RecordId: () => 500L,
            markClean: d => memDirty &= ~d,
            saveSetting: (k, v) => memStore[k] = v,
            deleteSetting: k => memStore.Remove(k),
            utcNow: () => exitUtc);

        Assert.True(memDirty.HasFlag(TuningDomains.AmdSmu));
        var memMarkerRaw = Assert.IsType<string>(memStore[CrashGuard.ManualExitKey]);
        var memMarker = CrashGuard.ParseManualExitMarker(memMarkerRaw);
        Assert.True(memMarker.IsManualExit);
        Assert.Equal(exitUtc, memMarker.ExitUtc);
        Assert.Equal(500L, memMarker.BaselineEvent41RecordId);

        Assert.Equal(
            CrashGuard.BootDomainAction.TripAndRecover,
            CrashGuard.EvaluateDomainAtBoot(bootT0, bootT1, manualExit: true, _ => true));
        Assert.Equal(TuningDomains.AmdSmu, CrashGuard.EvaluateCrashRecovery(TuningDomains.AmdSmu));
        Assert.Equal(
            CrashGuard.BootDomainAction.ClearAfterNormalShutdown,
            CrashGuard.EvaluateDomainAtBoot(bootT0, bootT1, manualExit: true, _ => false));

        // Full SettingsManager end-to-end round-trip (runs unconditionally via in-memory test store).
        // Phase 1: Manual tray exit followed by BSOD (Kernel-Power EventID 41 present) -> trips & disables ManageAmdSmu.
        CrashGuard.MarkAllClean();
        CrashGuard.DismissBanner();
        Assert.True(SettingsManager.TrySave("ManageAmdSmu", 1));
        CrashGuard.MarkActive(TuningDomains.AmdSmu, bootT0);

        CrashGuard.MarkCleanOnManualTrayExit(
            getActiveDirty: () => CrashGuard.ActiveDirty,
            queryLatestEvent41RecordId: () => 500L,
            markClean: CrashGuard.MarkClean,
            saveSetting: SettingsManager.Save,
            deleteSetting: SettingsManager.Delete,
            utcNow: () => exitUtc);

        Assert.True(CrashGuard.ActiveDirty.HasFlag(TuningDomains.AmdSmu));
        var rawMarker1 = SettingsManager.Get(CrashGuard.ManualExitKey, string.Empty);
        Assert.False(string.IsNullOrWhiteSpace(rawMarker1));

        var recovered = CrashGuard.CheckAndRecoverOnBoot(bootT1, _ => true);
        Assert.Equal(TuningDomains.AmdSmu, recovered);
        Assert.Equal(0, SettingsManager.Get("ManageAmdSmu", 1));
        Assert.True(CrashGuard.TrippedDomains.HasFlag(TuningDomains.AmdSmu));
        Assert.Equal(TuningDomains.None, CrashGuard.ActiveDirty);
        Assert.Equal(string.Empty, SettingsManager.Get(CrashGuard.ManualExitKey, string.Empty));

        // Phase 2: Manual tray exit followed by normal Windows shutdown (no EventID 41) -> clears cleanly, no false positive.
        CrashGuard.MarkAllClean();
        CrashGuard.DismissBanner();
        Assert.True(SettingsManager.TrySave("ManageAmdSmu", 1));
        CrashGuard.MarkActive(TuningDomains.AmdSmu, bootT0);

        CrashGuard.MarkCleanOnManualTrayExit(
            getActiveDirty: () => CrashGuard.ActiveDirty,
            queryLatestEvent41RecordId: () => 500L,
            markClean: CrashGuard.MarkClean,
            saveSetting: SettingsManager.Save,
            deleteSetting: SettingsManager.Delete,
            utcNow: () => exitUtc);

        Assert.True(CrashGuard.ActiveDirty.HasFlag(TuningDomains.AmdSmu));
        Assert.False(string.IsNullOrWhiteSpace(SettingsManager.Get(CrashGuard.ManualExitKey, string.Empty)));

        var normal = CrashGuard.CheckAndRecoverOnBoot(bootT1, _ => false);
        Assert.Equal(TuningDomains.None, normal);
        Assert.Equal(1, SettingsManager.Get("ManageAmdSmu", 0));
        Assert.Equal(TuningDomains.None, CrashGuard.ActiveDirty);
        Assert.Equal(TuningDomains.None, CrashGuard.TrippedDomains);
        Assert.Equal(string.Empty, SettingsManager.Get(CrashGuard.ManualExitKey, string.Empty));
    }

    [Fact]
    public void CrashGuard_SessionEnded_TripsWithEvent41ClearsWithoutEvent41AndPreservesExistingBaselineRecordId()
    {
        using var settingsScope = SettingsManager.UseInMemoryStoreForTest();

        var bootT0 = new DateTime(2026, 12, 20, 9, 0, 0, DateTimeKind.Utc);
        var exitUtc = bootT0.AddMinutes(30);
        var sessionEndUtc = exitUtc.AddSeconds(2);
        var bootT1 = bootT0.AddHours(3);
        var allDomains = TuningDomains.GpuOc | TuningDomains.AmdSmu | TuningDomains.AmdCo;

        // Verify MarkSessionEnded baseline preservation and EventID 41 stream evaluation via DI store.
        var memStore = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [CrashGuard.ManualExitKey] = CrashGuard.FormatManualExitMarker(exitUtc, 555L)
        };

        CrashGuard.MarkSessionEnded(
            getActiveDirty: () => allDomains,
            queryLatestEvent41RecordId: () => null, // EventLog stopping during Windows shutdown
            getExistingMarker: () => memStore.TryGetValue(CrashGuard.ManualExitKey, out var m) ? m : string.Empty,
            saveSetting: (k, v) => memStore[k] = Convert.ToString(v) ?? string.Empty,
            deleteSetting: k => memStore.Remove(k),
            utcNow: () => sessionEndUtc);

        var memPreserved = CrashGuard.ParseManualExitMarker(memStore[CrashGuard.ManualExitKey]);
        Assert.True(memPreserved.IsManualExit);
        Assert.Equal(exitUtc, memPreserved.ExitUtc);
        Assert.Equal(555L, memPreserved.BaselineEvent41RecordId);

        // Stale prior marker (> ExistingMarkerReuseWindow) is NOT reused when EventLog returns null.
        var staleStore = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [CrashGuard.ManualExitKey] = CrashGuard.FormatManualExitMarker(exitUtc, 555L)
        };
        var staleSessionEndUtc = exitUtc + CrashGuard.ExistingMarkerReuseWindow + TimeSpan.FromMinutes(1);
        CrashGuard.MarkSessionEnded(
            getActiveDirty: () => TuningDomains.AmdSmu,
            queryLatestEvent41RecordId: () => null,
            getExistingMarker: () => staleStore.TryGetValue(CrashGuard.ManualExitKey, out var m) ? m : string.Empty,
            saveSetting: (k, v) => staleStore[k] = Convert.ToString(v) ?? string.Empty,
            deleteSetting: k => staleStore.Remove(k),
            utcNow: () => staleSessionEndUtc);

        var memFallbackUtc = CrashGuard.ParseManualExitMarker(staleStore[CrashGuard.ManualExitKey]);
        Assert.True(memFallbackUtc.IsManualExit);
        Assert.Null(memFallbackUtc.BaselineEvent41RecordId);
        Assert.Equal(staleSessionEndUtc, memFallbackUtc.ExitUtc);

        // Verify EvaluateEvent41Stream for concrete RecordId, fallback ExitUtc (null RecordId), and clean shutdown.
        Assert.True(CrashGuard.EvaluateEvent41Stream(
            new (DateTime? TimeCreated, long? RecordId)[] { (bootT1.AddSeconds(6), 556L) },
            bootT0,
            memPreserved));
        Assert.True(CrashGuard.EvaluateEvent41Stream(
            new (DateTime? TimeCreated, long? RecordId)[] { (bootT1.AddSeconds(6), null) },
            bootT0,
            memFallbackUtc));
        Assert.False(CrashGuard.EvaluateEvent41Stream(
            new (DateTime? TimeCreated, long? RecordId)[] { (bootT0.AddSeconds(8), 555L) },
            bootT0,
            memPreserved));

        // Full SettingsManager end-to-end recovery & non-tripping (runs unconditionally via in-memory test store).
        // 1. MarkSessionEnded keeps GpuOc | AmdSmu | AmdCo armed and preserves recent BaselineEvent41RecordId=555
        //    when EventLog is already stopping (queryLatestEvent41RecordId returns null).
        CrashGuard.MarkAllClean();
        CrashGuard.DismissBanner();
        CrashGuard.MarkActive(allDomains, bootT0);
        SettingsManager.Save(CrashGuard.ManualExitKey, CrashGuard.FormatManualExitMarker(exitUtc, 555L));

        CrashGuard.MarkSessionEnded(
            getActiveDirty: () => CrashGuard.ActiveDirty,
            queryLatestEvent41RecordId: () => null,
            getExistingMarker: () => SettingsManager.Get(CrashGuard.ManualExitKey, string.Empty),
            saveSetting: SettingsManager.Save,
            deleteSetting: SettingsManager.Delete,
            utcNow: () => sessionEndUtc);

        Assert.Equal(allDomains, CrashGuard.ActiveDirty);
        var preservedMarker = CrashGuard.ParseManualExitMarker(SettingsManager.Get(CrashGuard.ManualExitKey, string.Empty));
        Assert.True(preservedMarker.IsManualExit);
        Assert.Equal(exitUtc, preservedMarker.ExitUtc);
        Assert.Equal(555L, preservedMarker.BaselineEvent41RecordId);

        // 2. Exact real Windows shutdown sequence:
        //    MarkActive(AmdSmu, bootT0)
        //    -> MarkCleanOnManualTrayExit() (_engine.Dispose() capturing baseline 555L)
        //    -> MarkSessionEnded() (TrayApplicationContext.OnSessionEnded when EventLog returns null)
        //    -> CheckAndRecoverOnBoot(): trips on EventID 41 (556L), clears cleanly on stale EventID 41 (555L).
        void RunDisposeThenSessionEndedSequence()
        {
            CrashGuard.MarkAllClean();
            CrashGuard.DismissBanner();
            Assert.True(SettingsManager.TrySave("ManageAmdSmu", 1));
            CrashGuard.MarkActive(TuningDomains.AmdSmu, bootT0);

            CrashGuard.MarkCleanOnManualTrayExit(
                getActiveDirty: () => CrashGuard.ActiveDirty,
                queryLatestEvent41RecordId: () => 555L,
                markClean: CrashGuard.MarkClean,
                saveSetting: SettingsManager.Save,
                deleteSetting: SettingsManager.Delete,
                utcNow: () => exitUtc);

            Assert.Equal(TuningDomains.AmdSmu, CrashGuard.ActiveDirty);
            var afterDisposeMarker = CrashGuard.ParseManualExitMarker(SettingsManager.Get(CrashGuard.ManualExitKey, string.Empty));
            Assert.True(afterDisposeMarker.IsManualExit);
            Assert.Equal(exitUtc, afterDisposeMarker.ExitUtc);
            Assert.Equal(555L, afterDisposeMarker.BaselineEvent41RecordId);

            CrashGuard.MarkSessionEnded(
                getActiveDirty: () => CrashGuard.ActiveDirty,
                queryLatestEvent41RecordId: () => null,
                getExistingMarker: () => SettingsManager.Get(CrashGuard.ManualExitKey, string.Empty),
                saveSetting: SettingsManager.Save,
                deleteSetting: SettingsManager.Delete,
                utcNow: () => sessionEndUtc);

            Assert.Equal(TuningDomains.AmdSmu, CrashGuard.ActiveDirty);
        }

        // 2a. Real sequence + new EventID 41 (556L) -> trips AmdSmu and sets ManageAmdSmu = 0.
        RunDisposeThenSessionEndedSequence();
        var seqTripMarker = CrashGuard.ParseManualExitMarker(SettingsManager.Get(CrashGuard.ManualExitKey, string.Empty));
        Assert.True(seqTripMarker.IsManualExit);
        Assert.Equal(exitUtc, seqTripMarker.ExitUtc);
        Assert.Equal(555L, seqTripMarker.BaselineEvent41RecordId);

        var seqTripped = CrashGuard.CheckAndRecoverOnBoot(
            bootT1,
            domainBoot => CrashGuard.EvaluateEvent41Stream(
                new (DateTime? TimeCreated, long? RecordId)[] { (bootT1.AddSeconds(6), 556L) },
                domainBoot,
                seqTripMarker));

        Assert.Equal(TuningDomains.AmdSmu, seqTripped);
        Assert.Equal(0, SettingsManager.Get("ManageAmdSmu", 1));
        Assert.True(CrashGuard.TrippedDomains.HasFlag(TuningDomains.AmdSmu));
        Assert.Equal(TuningDomains.None, CrashGuard.ActiveDirty);
        Assert.Equal(string.Empty, SettingsManager.Get(CrashGuard.ManualExitKey, string.Empty));

        // 2b. Real sequence + no new EventID 41 (only baseline 555L) -> clears cleanly keeping ManageAmdSmu == 1.
        RunDisposeThenSessionEndedSequence();
        var seqCleanMarker = CrashGuard.ParseManualExitMarker(SettingsManager.Get(CrashGuard.ManualExitKey, string.Empty));
        Assert.True(seqCleanMarker.IsManualExit);
        Assert.Equal(exitUtc, seqCleanMarker.ExitUtc);
        Assert.Equal(555L, seqCleanMarker.BaselineEvent41RecordId);

        var seqClean = CrashGuard.CheckAndRecoverOnBoot(
            bootT1,
            domainBoot => CrashGuard.EvaluateEvent41Stream(
                new (DateTime? TimeCreated, long? RecordId)[] { (bootT0.AddSeconds(8), 555L) },
                domainBoot,
                seqCleanMarker));

        Assert.Equal(TuningDomains.None, seqClean);
        Assert.Equal(1, SettingsManager.Get("ManageAmdSmu", 0));
        Assert.Equal(TuningDomains.None, CrashGuard.ActiveDirty);
        Assert.Equal(TuningDomains.None, CrashGuard.TrippedDomains);
        Assert.Equal(string.Empty, SettingsManager.Get(CrashGuard.ManualExitKey, string.Empty));

        // 3. End-to-end WITH new EventID 41 (concrete RecordId > 555) -> trips AmdSmu and sets ManageAmdSmu = 0.
        CrashGuard.MarkAllClean();
        CrashGuard.DismissBanner();
        SettingsManager.Save("ManageAmdSmu", 1);
        CrashGuard.MarkActive(TuningDomains.AmdSmu, bootT0);

        CrashGuard.MarkSessionEnded(
            getActiveDirty: () => CrashGuard.ActiveDirty,
            queryLatestEvent41RecordId: () => 555L,
            getExistingMarker: () => SettingsManager.Get(CrashGuard.ManualExitKey, string.Empty),
            saveSetting: SettingsManager.Save,
            deleteSetting: SettingsManager.Delete,
            utcNow: () => sessionEndUtc);

        var markerWithId = CrashGuard.ParseManualExitMarker(SettingsManager.Get(CrashGuard.ManualExitKey, string.Empty));
        Assert.Equal(555L, markerWithId.BaselineEvent41RecordId);

        var trippedById = CrashGuard.CheckAndRecoverOnBoot(
            bootT1,
            domainBoot => CrashGuard.EvaluateEvent41Stream(
                new (DateTime? TimeCreated, long? RecordId)[] { (bootT1.AddSeconds(6), 556L) },
                domainBoot,
                markerWithId));

        Assert.Equal(TuningDomains.AmdSmu, trippedById);
        Assert.Equal(0, SettingsManager.Get("ManageAmdSmu", 1));
        Assert.True(CrashGuard.TrippedDomains.HasFlag(TuningDomains.AmdSmu));

        // 4. End-to-end WITH new EventID 41 when baseline RecordId is null (fallback ExitUtc comparison) -> trips AmdSmu.
        CrashGuard.MarkAllClean();
        CrashGuard.DismissBanner();
        SettingsManager.Save("ManageAmdSmu", 1);
        CrashGuard.MarkActive(TuningDomains.AmdSmu, bootT0);

        CrashGuard.MarkSessionEnded(
            getActiveDirty: () => CrashGuard.ActiveDirty,
            queryLatestEvent41RecordId: () => null,
            getExistingMarker: () => SettingsManager.Get(CrashGuard.ManualExitKey, string.Empty),
            saveSetting: SettingsManager.Save,
            deleteSetting: SettingsManager.Delete,
            utcNow: () => sessionEndUtc);

        var markerFallbackUtc = CrashGuard.ParseManualExitMarker(SettingsManager.Get(CrashGuard.ManualExitKey, string.Empty));
        Assert.True(markerFallbackUtc.IsManualExit);
        Assert.Null(markerFallbackUtc.BaselineEvent41RecordId);
        Assert.Equal(sessionEndUtc, markerFallbackUtc.ExitUtc);

        var trippedByUtc = CrashGuard.CheckAndRecoverOnBoot(
            bootT1,
            domainBoot => CrashGuard.EvaluateEvent41Stream(
                new (DateTime? TimeCreated, long? RecordId)[] { (bootT1.AddSeconds(6), null) },
                domainBoot,
                markerFallbackUtc));

        Assert.Equal(TuningDomains.AmdSmu, trippedByUtc);
        Assert.Equal(0, SettingsManager.Get("ManageAmdSmu", 1));
        Assert.True(CrashGuard.TrippedDomains.HasFlag(TuningDomains.AmdSmu));

        // 5. End-to-end WITHOUT new EventID 41 (only stale prior-boot EventID 41 <= 555) -> returns None & preserves ManageAmdSmu == 1.
        CrashGuard.MarkAllClean();
        CrashGuard.DismissBanner();
        SettingsManager.Save("ManageAmdSmu", 1);
        CrashGuard.MarkActive(TuningDomains.AmdSmu, bootT0);

        CrashGuard.MarkSessionEnded(
            getActiveDirty: () => CrashGuard.ActiveDirty,
            queryLatestEvent41RecordId: () => 555L,
            getExistingMarker: () => SettingsManager.Get(CrashGuard.ManualExitKey, string.Empty),
            saveSetting: SettingsManager.Save,
            deleteSetting: SettingsManager.Delete,
            utcNow: () => sessionEndUtc);

        var cleanMarker = CrashGuard.ParseManualExitMarker(SettingsManager.Get(CrashGuard.ManualExitKey, string.Empty));

        var cleanResult = CrashGuard.CheckAndRecoverOnBoot(
            bootT1,
            domainBoot => CrashGuard.EvaluateEvent41Stream(
                new (DateTime? TimeCreated, long? RecordId)[] { (bootT0.AddSeconds(8), 555L) },
                domainBoot,
                cleanMarker));

        Assert.Equal(TuningDomains.None, cleanResult);
        Assert.Equal(1, SettingsManager.Get("ManageAmdSmu", 0));
        Assert.Equal(TuningDomains.None, CrashGuard.ActiveDirty);
        Assert.Equal(TuningDomains.None, CrashGuard.TrippedDomains);
        Assert.Equal(string.Empty, SettingsManager.Get(CrashGuard.ManualExitKey, string.Empty));
    }

    [Fact]
    public void TrayApplicationContext_OnSessionEnded_MarksSessionEndedBeforeDispose_AndDisposePreservesMarker()
    {
        // 1. Live mode executes MarkSessionEnded -> KeepAwake off -> DisposeEngine in exact order.
        var liveOrder = new List<string>();
        TrayApplicationContext.HandleSessionEndedCore(
            isPreviewMode: false,
            markSessionEnded: () => liveOrder.Add("markSessionEnded"),
            disableKeepAwake: () => liveOrder.Add("keepAwakeOff"),
            disposeEngine: () => liveOrder.Add("disposeEngine"));
        Assert.Equal(new[] { "markSessionEnded", "keepAwakeOff", "disposeEngine" }, liveOrder.ToArray());

        // 2. Preview mode skips MarkSessionEnded while still releasing KeepAwake and disposing engine.
        var previewOrder = new List<string>();
        TrayApplicationContext.HandleSessionEndedCore(
            isPreviewMode: true,
            markSessionEnded: () => previewOrder.Add("markSessionEnded"),
            disableKeepAwake: () => previewOrder.Add("keepAwakeOff"),
            disposeEngine: () => previewOrder.Add("disposeEngine"));
        Assert.Equal(new[] { "keepAwakeOff", "disposeEngine" }, previewOrder.ToArray());

        // 3. End-to-end real shutdown sequence:
        //    MarkActive(AmdSmu, bootT0)
        //    -> MarkSessionEnded (captures 555L at sessionEndUtc)
        //    -> _engine.Dispose() -> MarkCleanOnManualTrayExit (EventLog already stopping -> returns null at disposeUtc)
        //    Preserves sessionEndUtc + 555L so next boot trips on EventID 41 (556L) and clears cleanly on stale (555L).
        using var settingsScope = SettingsManager.UseInMemoryStoreForTest();

        var bootT0 = new DateTime(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc);
        var sessionEndUtc = bootT0.AddMinutes(45);
        var disposeUtc = sessionEndUtc.AddSeconds(2);
        var bootT1 = bootT0.AddHours(4);

        void RunSessionEndedThenDisposeSequence()
        {
            CrashGuard.MarkAllClean();
            CrashGuard.DismissBanner();
            Assert.True(SettingsManager.TrySave("ManageAmdSmu", 1));
            CrashGuard.MarkActive(TuningDomains.AmdSmu, bootT0);

            var seqOrder = new List<string>();
            TrayApplicationContext.HandleSessionEndedCore(
                isPreviewMode: false,
                markSessionEnded: () =>
                {
                    seqOrder.Add("markSessionEnded");
                    CrashGuard.MarkSessionEnded(
                        getActiveDirty: () => CrashGuard.ActiveDirty,
                        queryLatestEvent41RecordId: () => 555L,
                        getExistingMarker: () => SettingsManager.Get(CrashGuard.ManualExitKey, string.Empty),
                        saveSetting: SettingsManager.Save,
                        deleteSetting: SettingsManager.Delete,
                        utcNow: () => sessionEndUtc);
                },
                disableKeepAwake: () => seqOrder.Add("keepAwakeOff"),
                disposeEngine: () =>
                {
                    seqOrder.Add("disposeEngine");
                    CrashGuard.MarkCleanOnManualTrayExit(
                        getActiveDirty: () => CrashGuard.ActiveDirty,
                        queryLatestEvent41RecordId: () => null,
                        markClean: CrashGuard.MarkClean,
                        saveSetting: SettingsManager.Save,
                        deleteSetting: SettingsManager.Delete,
                        utcNow: () => disposeUtc,
                        getExistingMarker: () => SettingsManager.Get(CrashGuard.ManualExitKey, string.Empty));
                });

            Assert.Equal(new[] { "markSessionEnded", "keepAwakeOff", "disposeEngine" }, seqOrder.ToArray());
            Assert.Equal(TuningDomains.AmdSmu, CrashGuard.ActiveDirty);

            var preserved = CrashGuard.ParseManualExitMarker(SettingsManager.Get(CrashGuard.ManualExitKey, string.Empty));
            Assert.True(preserved.IsManualExit);
            Assert.Equal(sessionEndUtc, preserved.ExitUtc);
            Assert.Equal(555L, preserved.BaselineEvent41RecordId);
        }

        // 3a. Next boot with new EventID 41 (556L) -> trips AmdSmu and sets ManageAmdSmu == 0.
        RunSessionEndedThenDisposeSequence();
        var tripMarker = CrashGuard.ParseManualExitMarker(SettingsManager.Get(CrashGuard.ManualExitKey, string.Empty));
        var tripped = CrashGuard.CheckAndRecoverOnBoot(
            bootT1,
            domainBoot => CrashGuard.EvaluateEvent41Stream(
                new (DateTime? TimeCreated, long? RecordId)[] { (bootT1.AddSeconds(6), 556L) },
                domainBoot,
                tripMarker));

        Assert.Equal(TuningDomains.AmdSmu, tripped);
        Assert.Equal(0, SettingsManager.Get("ManageAmdSmu", 1));
        Assert.True(CrashGuard.TrippedDomains.HasFlag(TuningDomains.AmdSmu));
        Assert.Equal(TuningDomains.None, CrashGuard.ActiveDirty);
        Assert.Equal(string.Empty, SettingsManager.Get(CrashGuard.ManualExitKey, string.Empty));

        // 3b. Next boot with only stale EventID 41 (555L) -> clears cleanly keeping ManageAmdSmu == 1.
        RunSessionEndedThenDisposeSequence();
        var cleanMarker = CrashGuard.ParseManualExitMarker(SettingsManager.Get(CrashGuard.ManualExitKey, string.Empty));
        var clean = CrashGuard.CheckAndRecoverOnBoot(
            bootT1,
            domainBoot => CrashGuard.EvaluateEvent41Stream(
                new (DateTime? TimeCreated, long? RecordId)[] { (bootT0.AddSeconds(8), 555L) },
                domainBoot,
                cleanMarker));

        Assert.Equal(TuningDomains.None, clean);
        Assert.Equal(1, SettingsManager.Get("ManageAmdSmu", 0));
        Assert.Equal(TuningDomains.None, CrashGuard.ActiveDirty);
        Assert.Equal(TuningDomains.None, CrashGuard.TrippedDomains);
        Assert.Equal(string.Empty, SettingsManager.Get(CrashGuard.ManualExitKey, string.Empty));
    }

    [Fact]
    public void FansPowerForm_UncheckingManageAmdSmu_DisarmsCrashGuardAmdSmu()
    {
        RunOnSta(() =>
        {
            using var settingsScope = SettingsManager.UseInMemoryStoreForTest();
            CrashGuard.MarkAllClean();
            try
            {
                SettingsManager.Save("ManageAmdSmu", 1);
                CrashGuard.MarkActive(TuningDomains.AmdSmu, DateTime.UtcNow);
                Assert.True(CrashGuard.ActiveDirty.HasFlag(TuningDomains.AmdSmu));

                using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange);
                using var form = new FansPowerForm(engine);

                var chkField = typeof(FansPowerForm).GetField("_chkSmuAuto", BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.NotNull(chkField);
                var chk = Assert.IsType<CheckBox>(chkField!.GetValue(form));
                Assert.True(chk.Checked);

                chk.Checked = false;

                Assert.Equal(0, SettingsManager.Get("ManageAmdSmu", 1));
                Assert.False(CrashGuard.ActiveDirty.HasFlag(TuningDomains.AmdSmu));
            }
            finally
            {
                CrashGuard.MarkAllClean();
            }
        });
    }

    // =========================================================================
    // Block 5: Issue #3 — Global Hotkeys Defaults, Clear/Reset UI & Localization
    // =========================================================================

    [Fact]
    public void HotkeyDefaults_ClearThenReset_RestoresShippedDefaultsAndClearsUnboundDefaults()
    {
        using var settingsScope = SettingsManager.UseInMemoryStoreForTest();

        HotkeyDefaults.EnsureSeeded();

        var defaulted = new (string Key, string Expected)[]
        {
            (HotkeyDefaults.DashboardKey, HotkeyDefaults.DashboardHotkey),
            (HotkeyDefaults.OverlayKey, HotkeyDefaults.OverlayHotkey),
            (HotkeyDefaults.MuteMicKey, HotkeyDefaults.MuteMicHotkey),
            (HotkeyDefaults.NvidiaKey, HotkeyDefaults.NvidiaHotkey)
        };

        var unbound = new[]
        {
            HotkeyDefaults.WinLockKey,
            HotkeyDefaults.CycleModeKey
        };

        foreach (var (key, expected) in defaulted)
        {
            Assert.True(HotkeyDefaults.TryGetDefault(key, out var binding));
            Assert.Equal(expected, binding);
            Assert.Equal(expected, HotkeyDefaults.GetDefault(key));
            Assert.Equal(expected, SettingsManager.Get(key, string.Empty));

            HotkeyDefaults.ClearBinding(key);
            var cleared = SettingsManager.Get(key, "sentinel");
            Assert.Equal(string.Empty, cleared);
            Assert.False(HotkeyBinding.TryParse(cleared, out _, out _));

            // EnsureSeeded() (even after a future revision bump) must NOT silently resurrect a user-cleared hotkey.
            SettingsManager.Delete("HotkeyDefaultsRevision");
            HotkeyDefaults.EnsureSeeded();
            var afterEnsureSeeded = SettingsManager.Get(key, "sentinel");
            Assert.Equal(string.Empty, afterEnsureSeeded);
            Assert.False(HotkeyBinding.TryParse(afterEnsureSeeded, out _, out _));

            var restored = HotkeyDefaults.ResetToDefault(key);
            Assert.Equal(expected, restored);
            Assert.True(HotkeyBinding.TryParse(restored, out _, out _));
            Assert.Equal(expected, SettingsManager.Get(key, string.Empty));
        }

        var customBinding = HotkeyBinding.Create(HotkeyBinding.ModControl | HotkeyBinding.ModShift, (uint)Keys.F9);
        foreach (var key in unbound)
        {
            Assert.False(HotkeyDefaults.TryGetDefault(key, out var binding));
            Assert.Equal(string.Empty, binding);
            Assert.Null(HotkeyDefaults.GetDefault(key));

            SettingsManager.Save(key, customBinding);
            Assert.Equal(customBinding, SettingsManager.Get(key, string.Empty));

            var reset = HotkeyDefaults.ResetToDefault(key);
            Assert.Equal(string.Empty, reset);
            Assert.Equal(string.Empty, SettingsManager.Get(key, "sentinel"));
        }
    }

    [Fact]
    public void ExtraForm_Issue3_DeleteThenResetRestoresDefaultInModelRegistryAndUi_AndLocalizesNone()
    {
        RunOnSta(() =>
        {
            using var settingsScope = SettingsManager.UseInMemoryStoreForTest();
            int hotkeysChangedCount = 0;
            void OnHotkeysChanged() => hotkeysChangedCount++;

            AppEvents.HotkeysChanged += OnHotkeysChanged;
            try
            {
                // Seed deterministic initial bindings before constructing ExtraForm.
                HotkeyDefaults.ResetToDefault(HotkeyDefaults.DashboardKey);
                HotkeyDefaults.ResetToDefault(HotkeyDefaults.OverlayKey);
                HotkeyDefaults.ResetToDefault(HotkeyDefaults.MuteMicKey);
                HotkeyDefaults.ResetToDefault(HotkeyDefaults.NvidiaKey);
                HotkeyDefaults.ClearBinding(HotkeyDefaults.WinLockKey);
                HotkeyDefaults.ClearBinding(HotkeyDefaults.CycleModeKey);

                Loc.SetCaptureOverride(Loc.Russian);

                using var engine = new NHelperEngine(previewMode: true);
                using var extra = new ExtraForm(engine, () => { });

                var rowsField = typeof(ExtraForm).GetField("_hotkeyRows", BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.NotNull(rowsField);
                var rows = Assert.IsType<(string RegKey, Label Label, NTileButton CaptureBtn, NTileButton ClearBtn, NTileButton ResetBtn)[]>(
                    rowsField!.GetValue(extra));
                Assert.Equal(6, rows.Length);

                var byKey = rows.ToDictionary(r => r.RegKey, StringComparer.OrdinalIgnoreCase);

                // Russian labels for Clear and Reset buttons across all rows.
                foreach (var row in rows)
                {
                    Assert.Equal("Очистить", row.ClearBtn.Text);
                    Assert.Equal("Сбросить", row.ResetBtn.Text);
                }

                // Clear -> Reset round-trip on Dashboard, Overlay, and MuteMic rows.
                foreach (var key in new[] { HotkeyDefaults.DashboardKey, HotkeyDefaults.OverlayKey, HotkeyDefaults.MuteMicKey })
                {
                    var row = byKey[key];
                    var expectedDefault = HotkeyDefaults.GetDefault(key)!;
                    var expectedFormatted = HotkeyBinding.Format(expectedDefault);

                    int beforeClear = hotkeysChangedCount;
                    InvokeClick(row.ClearBtn);
                    Assert.Equal(beforeClear + 1, hotkeysChangedCount);
                    Assert.Equal(string.Empty, SettingsManager.Get(key, "sentinel"));
                    Assert.Equal("Нет", row.CaptureBtn.Text);

                    int beforeReset = hotkeysChangedCount;
                    InvokeClick(row.ResetBtn);
                    Assert.Equal(beforeReset + 1, hotkeysChangedCount);
                    Assert.Equal(expectedDefault, SettingsManager.Get(key, string.Empty));
                    Assert.Equal(expectedFormatted, row.CaptureBtn.Text);
                }

                // Capture-mode keys on Dashboard row: Backspace clears, Reset restores, Delete clears, Reset restores, Escape cancels.
                var dash = byKey[HotkeyDefaults.DashboardKey];
                const string dashFormatted = "Ctrl + Home";

                int beforeBack = hotkeysChangedCount;
                InvokeClick(dash.CaptureBtn);
                Assert.True(dash.CaptureBtn.Active);
                Assert.Equal(Loc.Get("NH_HotkeyPressPrompt"), dash.CaptureBtn.Text);
                InvokeKeyDown(extra, new KeyEventArgs(Keys.Back));
                Assert.False(dash.CaptureBtn.Active);
                Assert.Equal(beforeBack + 1, hotkeysChangedCount);
                Assert.Equal(string.Empty, SettingsManager.Get(HotkeyDefaults.DashboardKey, "sentinel"));
                Assert.Equal("Нет", dash.CaptureBtn.Text);

                InvokeClick(dash.ResetBtn);
                Assert.Equal(HotkeyDefaults.DashboardHotkey, SettingsManager.Get(HotkeyDefaults.DashboardKey, string.Empty));
                Assert.Equal(dashFormatted, dash.CaptureBtn.Text);

                int beforeDelete = hotkeysChangedCount;
                InvokeClick(dash.CaptureBtn);
                Assert.True(dash.CaptureBtn.Active);
                InvokeKeyDown(extra, new KeyEventArgs(Keys.Delete));
                Assert.False(dash.CaptureBtn.Active);
                Assert.Equal(beforeDelete + 1, hotkeysChangedCount);
                Assert.Equal(string.Empty, SettingsManager.Get(HotkeyDefaults.DashboardKey, "sentinel"));
                Assert.Equal("Нет", dash.CaptureBtn.Text);

                InvokeClick(dash.ResetBtn);
                Assert.Equal(HotkeyDefaults.DashboardHotkey, SettingsManager.Get(HotkeyDefaults.DashboardKey, string.Empty));
                Assert.Equal(dashFormatted, dash.CaptureBtn.Text);

                var textBeforeEsc = dash.CaptureBtn.Text;
                int beforeEsc = hotkeysChangedCount;
                InvokeClick(dash.CaptureBtn);
                Assert.True(dash.CaptureBtn.Active);
                InvokeKeyDown(extra, new KeyEventArgs(Keys.Escape));
                Assert.False(dash.CaptureBtn.Active);
                Assert.Equal(beforeEsc, hotkeysChangedCount);
                Assert.Equal(textBeforeEsc, dash.CaptureBtn.Text);
                Assert.Equal(HotkeyDefaults.DashboardHotkey, SettingsManager.Get(HotkeyDefaults.DashboardKey, string.Empty));
                Assert.Equal(dashFormatted, dash.CaptureBtn.Text);

                // Switch to English and re-apply localization.
                Loc.SetCaptureOverride(Loc.English);
                extra.ApplyLocalization();

                foreach (var row in rows)
                {
                    Assert.Equal("Clear", row.ClearBtn.Text);
                    Assert.Equal("Reset", row.ResetBtn.Text);
                }

                Assert.Equal("None", byKey[HotkeyDefaults.WinLockKey].CaptureBtn.Text);
                Assert.Equal("None", byKey[HotkeyDefaults.CycleModeKey].CaptureBtn.Text);
                Assert.Equal("None", HotkeyBinding.Format(string.Empty, Loc.Get("NH_HotkeyNone")));
                Assert.Equal("None", HotkeyBinding.Format(string.Empty));

                // Switch back to Russian and confirm unbound rows update to "Нет".
                Loc.SetCaptureOverride(Loc.Russian);
                extra.ApplyLocalization();

                Assert.Equal("Нет", byKey[HotkeyDefaults.WinLockKey].CaptureBtn.Text);
                Assert.Equal("Нет", byKey[HotkeyDefaults.CycleModeKey].CaptureBtn.Text);
                Assert.Equal("Нет", HotkeyBinding.Format(string.Empty, Loc.Get("NH_HotkeyNone")));
                Assert.Equal("None", HotkeyBinding.Format(string.Empty));

                // EN/RU dictionary parity check for hotkey UI keys.
                var enMap = Loc.LoadMap(Loc.English);
                var ruMap = Loc.LoadMap(Loc.Russian);
                foreach (var locKey in new[] { "NH_HotkeyClear", "NH_HotkeyReset", "NH_HotkeyNone", "NH_HotkeyHint" })
                {
                    Assert.True(enMap.TryGetValue(locKey, out var enVal) && !string.IsNullOrWhiteSpace(enVal), $"Missing EN key {locKey}");
                    Assert.True(ruMap.TryGetValue(locKey, out var ruVal) && !string.IsNullOrWhiteSpace(ruVal), $"Missing RU key {locKey}");
                }
            }
            finally
            {
                AppEvents.HotkeysChanged -= OnHotkeysChanged;
                Loc.SetCaptureOverride(null);
            }
        });
    }

    [Fact]
    public void ExtraForm_ResetOrAssignConflictingHotkey_ClearsDuplicateRowBinding()
    {
        RunOnSta(() =>
        {
            using var settingsScope = SettingsManager.UseInMemoryStoreForTest();
            Loc.SetCaptureOverride(Loc.English);
            try
            {
                HotkeyDefaults.ResetToDefault(HotkeyDefaults.DashboardKey);
                HotkeyDefaults.ResetToDefault(HotkeyDefaults.OverlayKey);
                HotkeyDefaults.ResetToDefault(HotkeyDefaults.MuteMicKey);
                HotkeyDefaults.ResetToDefault(HotkeyDefaults.NvidiaKey);
                HotkeyDefaults.ClearBinding(HotkeyDefaults.WinLockKey);
                HotkeyDefaults.ClearBinding(HotkeyDefaults.CycleModeKey);

                using var engine = new NHelperEngine(previewMode: true);
                using var extra = new ExtraForm(engine, () => { });

                var rowsField = typeof(ExtraForm).GetField("_hotkeyRows", BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.NotNull(rowsField);
                var rows = Assert.IsType<(string RegKey, Label Label, NTileButton CaptureBtn, NTileButton ClearBtn, NTileButton ResetBtn)[]>(
                    rowsField!.GetValue(extra));
                var byKey = rows.ToDictionary(r => r.RegKey, StringComparer.OrdinalIgnoreCase);

                var dashRow = byKey[HotkeyDefaults.DashboardKey];
                var winLockRow = byKey[HotkeyDefaults.WinLockKey];
                var overlayRow = byKey[HotkeyDefaults.OverlayKey];
                var cycleRow = byKey[HotkeyDefaults.CycleModeKey];

                // Scenario A (Reset conflict):
                // Clear Dashboard, assign Ctrl + Home to WinLock, refresh ExtraForm, then click Reset on Dashboard.
                // Dashboard must regain Ctrl + Home and WinLock must be automatically cleared so no duplicate exists.
                InvokeClick(dashRow.ClearBtn);
                Assert.Equal(string.Empty, SettingsManager.Get(HotkeyDefaults.DashboardKey, "sentinel"));

                SettingsManager.Save(HotkeyDefaults.WinLockKey, HotkeyDefaults.DashboardHotkey);
                extra.ApplyLocalization();
                Assert.Equal("Ctrl + Home", winLockRow.CaptureBtn.Text);
                Assert.Equal("None", dashRow.CaptureBtn.Text);

                InvokeClick(dashRow.ResetBtn);

                Assert.Equal(HotkeyDefaults.DashboardHotkey, SettingsManager.Get(HotkeyDefaults.DashboardKey, string.Empty));
                Assert.Equal("Ctrl + Home", dashRow.CaptureBtn.Text);
                Assert.Equal(string.Empty, SettingsManager.Get(HotkeyDefaults.WinLockKey, "sentinel"));
                Assert.Equal("None", winLockRow.CaptureBtn.Text);

                // Scenario B (Capture assign conflict):
                // Click Capture on CycleMode and press Ctrl + Alt + O (currently bound to Overlay).
                // CycleMode must take Ctrl + Alt + O and Overlay must be automatically cleared.
                Assert.Equal(HotkeyDefaults.OverlayHotkey, SettingsManager.Get(HotkeyDefaults.OverlayKey, string.Empty));
                Assert.Equal("Ctrl + Alt + O", overlayRow.CaptureBtn.Text);
                Assert.Equal("None", cycleRow.CaptureBtn.Text);

                InvokeClick(cycleRow.CaptureBtn);
                Assert.True(cycleRow.CaptureBtn.Active);
                InvokeKeyDown(extra, new KeyEventArgs(Keys.Control | Keys.Alt | Keys.O));

                Assert.False(cycleRow.CaptureBtn.Active);
                Assert.Equal(HotkeyDefaults.OverlayHotkey, SettingsManager.Get(HotkeyDefaults.CycleModeKey, string.Empty));
                Assert.Equal("Ctrl + Alt + O", cycleRow.CaptureBtn.Text);
                Assert.Equal(string.Empty, SettingsManager.Get(HotkeyDefaults.OverlayKey, "sentinel"));
                Assert.Equal("None", overlayRow.CaptureBtn.Text);
            }
            finally
            {
                Loc.SetCaptureOverride(null);
            }
        });
    }

    // =========================================================================
    // Test Helpers
    // =========================================================================

    private static void RunOnSta(Action action)
    {
        Exception? caught = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                caught = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (caught != null)
            ExceptionDispatchInfo.Capture(caught).Throw();
    }

    private static void InvokeClick(Control control)
    {
        var onClick = typeof(Control).GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(onClick);
        onClick!.Invoke(control, new object[] { EventArgs.Empty });
    }

    private static void InvokeKeyDown(Control control, KeyEventArgs args)
    {
        var onKeyDown = control.GetType().GetMethod("OnKeyDown", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(onKeyDown);
        onKeyDown!.Invoke(control, new object[] { args });
    }

    private sealed class FakeTelemetryHost : ITelemetryHost
    {
        public FakeTelemetryHost(NTelemetrySnapshot initialSnapshot)
        {
            Telemetry = initialSnapshot;
        }

        public bool IsPreviewMode => false;
        public bool IsAmdCpu => true;
        public bool IsIntelCpu => false;
        public bool HasNvidiaGpu => false;
        public NvidiaGpuManager? GpuManager => null;
        public PowerProfile CurrentProfile => PowerProfile.Balanced;
        public NTelemetrySnapshot Telemetry { get; private set; }
        public string? ActiveAppProfileName => null;
        public long CalibrationStateVersion => 0;

        public void UpdateAcPower(bool isAcPower) { }

        public Task<GpuClockEnsureResult> TryRunGpuClockWatchdogAsync(CancellationToken cancellationToken) =>
            Task.FromResult(GpuClockEnsureResult.Skipped);

        public Task HandleTelemetrySnapshotAsync(
            NTelemetrySnapshot snapshot,
            CancellationToken cancellationToken,
            bool calibrationPolled = true,
            long? observedCalibrationVersion = null)
        {
            Telemetry = snapshot;
            return Task.CompletedTask;
        }

        public void HandleCalibrationCompleted(bool restored80Limit) { }
    }
}
