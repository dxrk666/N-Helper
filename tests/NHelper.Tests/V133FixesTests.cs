using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using NHelper.Diagnostics;
using NHelper.Engine;
using NHelper.Enums;
using NHelper.Helpers;
using NHelper.Localization;
using NHelper.Managers;
using NHelper.Managers.Acer;
using NHelper.Ui;
using NHelper.Ui.Controls;
using Xunit;

namespace NHelper.Tests;

[Collection("AppEventsStatic")]
public class V133FixesTests
{
    // =========================================================================
    // Block 1: AntiThrottle dwell, 8s grace window, SetAntiThrottle(false) race,
    //          hardware-specific default threshold
    // =========================================================================

    [Fact]
    public void Block1_AntiThrottle_RequiresThreeConsecutiveHotTicks_AndResetsDwellOnCoolTick()
    {
        long nowMs = 100_000;
        var ctl = new AntiThrottleController(() => nowMs);

        // Tick 1 & Tick 2 above threshold must NOT engage yet (3-tick dwell required).
        var tick1 = ctl.Evaluate(cpuTempC: 89, gpuTempC: 50, cpuLimitC: 95, gpuLimitC: 87);
        Assert.False(tick1.ShouldOverrideAuto);

        var tick2 = ctl.Evaluate(cpuTempC: 89, gpuTempC: 50, cpuLimitC: 95, gpuLimitC: 87);
        Assert.False(tick2.ShouldOverrideAuto);

        // Cool tick resets dwell counter.
        var cool = ctl.Evaluate(cpuTempC: 70, gpuTempC: 50, cpuLimitC: 95, gpuLimitC: 87);
        Assert.False(cool.ShouldOverrideAuto);

        // Two hot ticks after reset still must NOT engage.
        var postCool1 = ctl.Evaluate(cpuTempC: 89, gpuTempC: 50, cpuLimitC: 95, gpuLimitC: 87);
        Assert.False(postCool1.ShouldOverrideAuto);

        var postCool2 = ctl.Evaluate(cpuTempC: 89, gpuTempC: 50, cpuLimitC: 95, gpuLimitC: 87);
        Assert.False(postCool2.ShouldOverrideAuto);

        // 3rd consecutive hot tick engages protective boost at 100%.
        var postCool3 = ctl.Evaluate(cpuTempC: 89, gpuTempC: 50, cpuLimitC: 95, gpuLimitC: 87);
        Assert.True(postCool3.ShouldOverrideAuto);
        Assert.Equal(100, postCool3.CpuBoostPercent);

        // Advance past the 50 s minimum hold duration; cooling into 9 C hysteresis band (74.1 C >= 83 - 9 = 74 C) keeps override active.
        nowMs += AntiThrottleController.MinHoldDurationMs;
        var hysteresisHold = ctl.Evaluate(cpuTempC: 74.1, gpuTempC: 50, cpuLimitC: 95, gpuLimitC: 87);
        Assert.True(hysteresisHold.ShouldOverrideAuto);

        // Dropping below hysteresis band (< 74 C) cleanly releases override.
        var released = ctl.Evaluate(cpuTempC: 73.9, gpuTempC: 50, cpuLimitC: 95, gpuLimitC: 87);
        Assert.False(released.ShouldOverrideAuto);
    }

    [Fact]
    public async Task Block1_Engine_GraceWindowAfterModeSwitch_BlocksAntiThrottleFor8SecondsOnMonotonicClock()
    {
        var prevTickProvider = PawnIo.TickCountMsProviderForTest;
        PawnIo.ResetSmuPollingSuppressionForTest();
        try
        {
            long nowMs = 100_000;
            PawnIo.TickCountMsProviderForTest = () => nowMs;

            var customCalls = new List<(int Cpu, int Gpu)>();
            using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange)
            {
                SkipHostSideEffectsForTest = true,
                PowerModeSmuPollingSuppressMsForTest = 0,
                SetPowerModeOverrideForTest = _ => Task.CompletedTask,
                SetFansWithSettleOverrideForTest = (_, _, _) => Task.FromResult(true),
                SetCustomFansWithSettleOverrideForTest = (cpu, gpu, _, _) =>
                {
                    customCalls.Add((cpu, gpu));
                    return Task.FromResult(true);
                }
            };

            await engine.SetPowerModeAsync(PowerProfile.Balanced, showOsd: false, trigger: "test");
            engine.SetAntiThrottle(true, 90);

            var hot = engine.Telemetry with { CpuTempC = 89, GpuTempC = 50, GpuSleepingD3 = true };

            // 4 hot ticks inside the 8,000 ms post-mode-switch grace window must never engage custom fans.
            foreach (var tickMs in new[] { 100_500L, 102_000L, 104_000L, 107_999L })
            {
                nowMs = tickMs;
                await engine.HandleTelemetrySnapshotForTestAsync(hot);
                Assert.Empty(customCalls);
            }

            // Grace expires at +8,000 ms (108_000); dwell was reset during grace, so 3 consecutive ticks are needed.
            nowMs = 108_000;
            await engine.HandleTelemetrySnapshotForTestAsync(hot);
            Assert.Empty(customCalls);

            nowMs = 109_500;
            await engine.HandleTelemetrySnapshotForTestAsync(hot);
            Assert.Empty(customCalls);

            nowMs = 111_000;
            await engine.HandleTelemetrySnapshotForTestAsync(hot);
            Assert.Single(customCalls);
        }
        finally
        {
            PawnIo.TickCountMsProviderForTest = prevTickProvider;
            PawnIo.ResetSmuPollingSuppressionForTest();
        }
    }

    [Fact]
    public async Task Block1_Engine_SetAntiThrottleFalse_WhilePowerGateHeldByHotTick_StillRestoresAuto()
    {
        long nowMs = 100_000;
        var fanWrites = new List<FanProfile>();
        var customWriteEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCustomWrite = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int customCallCount = 0;

        using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange)
        {
            SkipHostSideEffectsForTest = true,
            PowerModeSmuPollingSuppressMsForTest = 0,
            TickCountMsProviderForTest = () => nowMs,
            SetPowerModeOverrideForTest = _ => Task.CompletedTask,
            SetFansWithSettleOverrideForTest = (fan, _, _) =>
            {
                lock (fanWrites) fanWrites.Add(fan);
                return Task.FromResult(true);
            },
            SetCustomFansWithSettleOverrideForTest = async (_, _, _, _) =>
            {
                if (Interlocked.Increment(ref customCallCount) == 1)
                {
                    customWriteEntered.TrySetResult(true);
                    await releaseCustomWrite.Task.ConfigureAwait(false);
                }
                return true;
            }
        };

        await engine.SetPowerAndFanModeAsync(PowerProfile.Balanced, AppFanMode.Auto, showOsd: false, trigger: "setup");
        lock (fanWrites) fanWrites.Clear();

        // Advance past the 8-second post-mode-switch grace window so dwell can accumulate.
        nowMs += NHelperEngine.AntiThrottleModeSwitchGraceMs;
        engine.SetAntiThrottle(true, 90);
        var hot = engine.Telemetry with { CpuTempC = 89, GpuTempC = 50, GpuSleepingD3 = true };

        // 2 hot ticks prime dwell without engaging custom fans yet.
        await engine.HandleTelemetrySnapshotForTestAsync(hot);
        await engine.HandleTelemetrySnapshotForTestAsync(hot);
        Assert.False(customWriteEntered.Task.IsCompleted);
        Assert.False(engine.IsAntiThrottleOverridingAuto);

        // 3rd hot tick engages custom fan override and blocks inside _powerGate.
        var blockedTickTask = engine.HandleTelemetrySnapshotForTestAsync(hot);
        await customWriteEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(engine.IsAntiThrottleOverridingAuto);

        // Disable AntiThrottle while the hot telemetry tick is still inside _powerGate.
        engine.SetAntiThrottle(false, engine.AntiThrottleThresholdC);

        // Release the blocked custom fan write so the hot tick finishes and releases _powerGate.
        releaseCustomWrite.TrySetResult(true);
        await blockedTickTask.WaitAsync(TimeSpan.FromSeconds(5));

        if (engine.PendingAntiThrottleRestoreTaskForTest is { } restoreTask)
            await restoreTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(engine.IsAntiThrottleOverridingAuto);
        lock (fanWrites)
        {
            Assert.Contains(FanProfile.Auto, fanWrites);
        }
    }

    [Fact]
    public void Block1_Engine_MissingAntiThrottleTempKey_UsesHardwareDefaultLimit_PreservingSavedValue()
    {
        using var settingsScope = SettingsManager.UseInMemoryStoreForTest();
        using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange);

        // Missing registry key should use hardware-specific thermal limit instead of legacy hardcoded 90.
        SettingsManager.Delete(NHelperEngine.AntiThrottleTempKey);
        engine.LoadAntiThrottlePreferences();
        Assert.Equal(AntiThrottleController.CpuLimitForCurrentHardware, engine.AntiThrottleThresholdC);

        // Explicit user-saved value must be preserved unchanged.
        Assert.True(SettingsManager.TrySave(NHelperEngine.AntiThrottleTempKey, 86));
        engine.LoadAntiThrottlePreferences();
        Assert.Equal(86, engine.AntiThrottleThresholdC);
    }

    [Fact]
    public async Task Block1_Engine_ApplyTargetFanModeState_TransitionToCustom_ResetsAntiThrottleDwell()
    {
        using var settingsScope = SettingsManager.UseInMemoryStoreForTest();
        long nowMs = 100_000;
        var customCalls = new List<(int Cpu, int Gpu)>();

        using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange)
        {
            SkipHostSideEffectsForTest = true,
            PowerModeSmuPollingSuppressMsForTest = 0,
            TickCountMsProviderForTest = () => nowMs,
            SetPowerModeOverrideForTest = _ => Task.CompletedTask,
            SetFansWithSettleOverrideForTest = (_, _, _) => Task.FromResult(true),
            SetCustomFansWithSettleOverrideForTest = (cpu, gpu, _, _) =>
            {
                customCalls.Add((cpu, gpu));
                return Task.FromResult(true);
            }
        };

        await engine.SetPowerAndFanModeAsync(PowerProfile.Balanced, AppFanMode.Auto, showOsd: false, trigger: "setup");
        nowMs += NHelperEngine.AntiThrottleModeSwitchGraceMs;
        engine.SetAntiThrottle(true, 90);

        var hot = engine.Telemetry with { CpuTempC = 89, GpuTempC = 50, GpuSleepingD3 = true };

        // Prime 2 hot ticks in Auto (dwell = 2, not yet engaged).
        await engine.HandleTelemetrySnapshotForTestAsync(hot);
        await engine.HandleTelemetrySnapshotForTestAsync(hot);
        Assert.Empty(customCalls);
        Assert.False(engine.IsAntiThrottleOverridingAuto);

        // Transitioning to Custom resets dwell: SetFanModeAsync(Custom) evaluates once (dwell=1, curve < 100%)
        // and 1 more hot tick in Custom reaches dwell=2 (still curve < 100%, NOT 100% AntiThrottle boost).
        await engine.SetFanModeAsync(AppFanMode.Custom);
        await engine.HandleTelemetrySnapshotForTestAsync(hot);
        Assert.Equal(2, customCalls.Count);
        Assert.All(customCalls, c => Assert.True(c.Cpu < 100, $"Expected curve speed < 100% after dwell reset, got {c.Cpu}%."));

        // Switch back to Auto and confirm it still requires 3 fresh consecutive hot ticks to engage.
        await engine.SetFanModeAsync(AppFanMode.Auto);
        nowMs += NHelperEngine.AntiThrottleModeSwitchGraceMs;
        customCalls.Clear();

        await engine.HandleTelemetrySnapshotForTestAsync(hot);
        Assert.Empty(customCalls);

        await engine.HandleTelemetrySnapshotForTestAsync(hot);
        Assert.Empty(customCalls);

        await engine.HandleTelemetrySnapshotForTestAsync(hot);
        Assert.Single(customCalls);
        Assert.Equal((100, 66), customCalls[0]);
        Assert.True(engine.IsAntiThrottleOverridingAuto);
    }

    // =========================================================================
    // Block 2: FansPowerForm dirty flags + AC/DC-only EPP & Boost writes
    // =========================================================================

    [Fact]
    public void Block2_FansPowerForm_ApplyOnlyAmdSmu_DoesNotInvokeEppOrBoost()
    {
        Loc.SetCaptureOverride(Loc.English);
        try
        {
            RunOnStaAsync(async () =>
            {
                var backend = new FakePowerSchemeBackend { WriteSecondaryError = 2 };
                backend.SetValue(CpuPowerManager.EppSettingGuid, ac: 0, dc: 60);
                backend.SetValue(CpuPowerManager.BoostSettingGuid, ac: 2, dc: 3);

                int eppCalls = 0;
                int boostCalls = 0;
                int smuCalls = 0;

                using var scope = CpuPowerManager.UseBackendForTests(backend, new NoOpPowerBackupStore());
                using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange);
                var actions = new FansPowerForm.CpuPowerActions(
                    GetEppSnapshot: CpuPowerManager.GetEppSnapshot,
                    GetBoostModeSnapshot: CpuPowerManager.GetBoostModeSnapshot,
                    ApplyEppAsync: v =>
                    {
                        eppCalls++;
                        return CpuPowerManager.ApplyEppAsync(v);
                    },
                    ApplyBoostModeAsync: v =>
                    {
                        boostCalls++;
                        return CpuPowerManager.ApplyBoostModeAsync(v);
                    },
                    ApplyAmdSmuAsync: (_, _, l, _) =>
                    {
                        smuCalls++;
                        return Task.FromResult(new AmdSmuApplyResult(true, "SMU OK", l));
                    },
                    ApplyIntelCapAsync: (_, _, _) => Task.FromResult(new CpuPowerCap.Result(true, "PL OK")),
                    SkipPreviewPowerShortCircuit: true);

                using var form = new FansPowerForm(engine, actions);
                await form.RefreshWindowsPowerStateAsync();

                Assert.Equal(0, form.GetSelectedEppPercent());
                Assert.Equal(2, form.GetSelectedBoostMode());

                // User clicks an AMD SMU preset (adjusts SMU sliders) without touching EPP or Boost dropdowns.
                var smuPresetBtns = GetPrivateField<NTileButton?[]>(form, "_smuPresetBtns");
                var coolPresetBtn = smuPresetBtns[0];
                Assert.NotNull(coolPresetBtn);
                var onClick = typeof(NTileButton).GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.NotNull(onClick);
                onClick!.Invoke(coolPresetBtn, new object[] { EventArgs.Empty });

                await form.ApplyCpuSettingsAsync();

                Assert.Equal(1, smuCalls);
                Assert.Equal(0, eppCalls);
                Assert.Equal(0, boostCalls);
            });
        }
        finally
        {
            Loc.SetCaptureOverride(null);
        }
    }

    [Fact]
    public async Task Block2_CpuPowerManager_ApplyEppAsyncBoolOverload_WritesOnlyActivePowerSource()
    {
        var backend = new FakePowerSchemeBackend { WriteSecondaryError = 2 };
        backend.SetValue(CpuPowerManager.EppSettingGuid, ac: 25, dc: 60);

        using var scope = CpuPowerManager.UseBackendForTests(backend, new NoOpPowerBackupStore());

        var acRes = await CpuPowerManager.ApplyEppAsync(isOnline: true, percent: 50);
        Assert.True(acRes.Success, acRes.Message);
        Assert.Equal(50u, backend.Values[(CpuPowerManager.EppSettingGuid, true)]);
        Assert.Equal(60u, backend.Values[(CpuPowerManager.EppSettingGuid, false)]);

        var dcRes = await CpuPowerManager.ApplyEppAsync(isOnline: false, percent: 80);
        Assert.True(dcRes.Success, dcRes.Message);
        Assert.Equal(50u, backend.Values[(CpuPowerManager.EppSettingGuid, true)]);
        Assert.Equal(80u, backend.Values[(CpuPowerManager.EppSettingGuid, false)]);
    }

    [Fact]
    public async Task Block2_CpuPowerManager_ApplyBoostModeAsyncBoolOverload_WritesOnlyActivePowerSource()
    {
        var backend = new FakePowerSchemeBackend { WriteSecondaryError = 2 };
        backend.SetValue(CpuPowerManager.BoostSettingGuid, ac: 2, dc: 1);

        using var scope = CpuPowerManager.UseBackendForTests(backend, new NoOpPowerBackupStore());

        var acRes = await CpuPowerManager.ApplyBoostModeAsync(isOnline: true, value: 4);
        Assert.True(acRes.Success, acRes.Message);
        Assert.Equal(4u, backend.Values[(CpuPowerManager.BoostSettingGuid, true)]);
        Assert.Equal(1u, backend.Values[(CpuPowerManager.BoostSettingGuid, false)]);

        var dcRes = await CpuPowerManager.ApplyBoostModeAsync(isOnline: false, value: 0);
        Assert.True(dcRes.Success, dcRes.Message);
        Assert.Equal(4u, backend.Values[(CpuPowerManager.BoostSettingGuid, true)]);
        Assert.Equal(0u, backend.Values[(CpuPowerManager.BoostSettingGuid, false)]);
    }

    [Fact]
    public void Block2_FansPowerForm_DirtyFlags_ApplyWritesOnlyChangedControlForActivePowerSource()
    {
        Loc.SetCaptureOverride(Loc.English);
        try
        {
            RunOnStaAsync(async () =>
            {
                var backend = new FakePowerSchemeBackend { WriteSecondaryError = 2 };
                backend.SetValue(CpuPowerManager.EppSettingGuid, ac: 0, dc: 60);
                backend.SetValue(CpuPowerManager.BoostSettingGuid, ac: 2, dc: 1);

                var eppCalls = new List<(bool IsAc, int Value)>();
                var boostCalls = new List<(bool IsAc, int Value)>();

                using var scope = CpuPowerManager.UseBackendForTests(backend, new NoOpPowerBackupStore());
                using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange);
                var actions = new FansPowerForm.CpuPowerActions(
                    GetEppSnapshot: CpuPowerManager.GetEppSnapshot,
                    GetBoostModeSnapshot: CpuPowerManager.GetBoostModeSnapshot,
                    ApplyEppAsync: CpuPowerManager.ApplyEppAsync,
                    ApplyBoostModeAsync: CpuPowerManager.ApplyBoostModeAsync,
                    ApplyAmdSmuAsync: (_, _, l, _) => Task.FromResult(new AmdSmuApplyResult(true, "SMU OK", l)),
                    ApplyIntelCapAsync: (_, _, _) => Task.FromResult(new CpuPowerCap.Result(true, "PL OK")),
                    SkipPreviewPowerShortCircuit: true,
                    ApplyEppForSourceAsync: (isAc, val) =>
                    {
                        eppCalls.Add((isAc, val));
                        return CpuPowerManager.ApplyEppAsync(isAc, val);
                    },
                    ApplyBoostModeForSourceAsync: (isAc, val) =>
                    {
                        boostCalls.Add((isAc, val));
                        return CpuPowerManager.ApplyBoostModeAsync(isAc, val);
                    },
                    IsBestPerformanceAcOverlayActive: _ => false);

                using var form = new FansPowerForm(engine, actions);
                await form.RefreshWindowsPowerStateAsync();

                Assert.Equal(0, form.GetSelectedEppPercent());
                Assert.Equal(2, form.GetSelectedBoostMode());

                var cmbEpp = GetPrivateField<NComboBox>(form, "_cmbEpp");
                var cmbBoost = GetPrivateField<NComboBox>(form, "_cmbBoost");

                // 1) Change ONLY _cmbEpp to 50% (index 2 in [0, 33, 50, 80]) while AC.
                cmbEpp.SelectedIndex = 2;
                Assert.Equal(50, form.GetSelectedEppPercent());
                await form.ApplyCpuSettingsAsync();

                Assert.Single(eppCalls);
                Assert.Equal((true, 50), eppCalls[0]);
                Assert.Empty(boostCalls);

                // 2) Apply again without changing dropdowns -> dirty flags cleared, no EPP/Boost writes.
                await form.ApplyCpuSettingsAsync();
                Assert.Single(eppCalls);
                Assert.Empty(boostCalls);

                // 3) Switch engine to DC, refresh snapshots, and change ONLY _cmbBoost to 4 (index 3 in [0, 1, 2, 4]).
                SetPrivateProperty(engine, nameof(NHelperEngine.IsAcPower), false);
                await form.RefreshWindowsPowerStateAsync();
                Assert.Equal(60, form.GetSelectedEppPercent());
                Assert.Equal(1, form.GetSelectedBoostMode());

                cmbBoost.SelectedIndex = 3;
                Assert.Equal(4, form.GetSelectedBoostMode());
                await form.ApplyCpuSettingsAsync();

                Assert.Single(eppCalls);
                Assert.Single(boostCalls);
                Assert.Equal((false, 4), boostCalls[0]);
            });
        }
        finally
        {
            Loc.SetCaptureOverride(null);
        }
    }

    [Fact]
    public void Block2_CpuPowerManager_BestPerformanceAcOverlayDetection_AndFansPowerFormWarningBanner()
    {
        const string bestPerfGuid = "ded574b5-45a0-4f42-8737-46345c09c238";
        const string balancedGuid = "381b4222-f694-41f0-9685-ff5bb260df2e";

        Assert.True(CpuPowerManager.IsBestPerformanceAcOverlayActive(isAcPower: true, () => bestPerfGuid));
        Assert.True(CpuPowerManager.IsBestPerformanceAcOverlayActive(isAcPower: true, () => $"{{{bestPerfGuid.ToUpperInvariant()}}}"));
        Assert.False(CpuPowerManager.IsBestPerformanceAcOverlayActive(isAcPower: false, () => bestPerfGuid));
        Assert.False(CpuPowerManager.IsBestPerformanceAcOverlayActive(isAcPower: true, () => null));
        Assert.False(CpuPowerManager.IsBestPerformanceAcOverlayActive(isAcPower: true, () => string.Empty));
        Assert.False(CpuPowerManager.IsBestPerformanceAcOverlayActive(isAcPower: true, () => "not-a-guid"));
        Assert.False(CpuPowerManager.IsBestPerformanceAcOverlayActive(isAcPower: true, () => balancedGuid));

        Loc.SetCaptureOverride(Loc.English);
        try
        {
            RunOnStaAsync(async () =>
            {
                var backend = new FakePowerSchemeBackend { WriteSecondaryError = 2 };
                backend.SetValue(CpuPowerManager.EppSettingGuid, ac: 0, dc: 60);
                backend.SetValue(CpuPowerManager.BoostSettingGuid, ac: 2, dc: 1);

                bool overlayActive = true;
                using var scope = CpuPowerManager.UseBackendForTests(backend, new NoOpPowerBackupStore());
                using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange);
                var actions = new FansPowerForm.CpuPowerActions(
                    GetEppSnapshot: CpuPowerManager.GetEppSnapshot,
                    GetBoostModeSnapshot: CpuPowerManager.GetBoostModeSnapshot,
                    ApplyEppAsync: CpuPowerManager.ApplyEppAsync,
                    ApplyBoostModeAsync: CpuPowerManager.ApplyBoostModeAsync,
                    ApplyAmdSmuAsync: (_, _, l, _) => Task.FromResult(new AmdSmuApplyResult(true, "SMU OK", l)),
                    ApplyIntelCapAsync: (_, _, _) => Task.FromResult(new CpuPowerCap.Result(true, "PL OK")),
                    SkipPreviewPowerShortCircuit: true,
                    ApplyEppForSourceAsync: CpuPowerManager.ApplyEppAsync,
                    ApplyBoostModeForSourceAsync: CpuPowerManager.ApplyBoostModeAsync,
                    IsBestPerformanceAcOverlayActive: _ => overlayActive);

                using var form = new FansPowerForm(engine, actions);
                _ = form.Handle;

                await form.RefreshWindowsPowerStateAsync();
                Assert.True(form.IsWindowsOverlayWarningVisibleForTest);
                Assert.False(string.IsNullOrWhiteSpace(form.WindowsOverlayWarningTextForTest));
                Assert.Equal(Loc.Get("NH_WinOverlayBestPerfWarn"), form.WindowsOverlayWarningTextForTest);

                overlayActive = false;
                await form.RefreshWindowsPowerStateAsync();
                Assert.False(form.IsWindowsOverlayWarningVisibleForTest);
            });
        }
        finally
        {
            Loc.SetCaptureOverride(null);
        }
    }

    // =========================================================================
    // Block 3: AcerFanTelemetryService settle 120ms + fallback GPU readback check
    // =========================================================================

    [Fact]
    public void Block3_AcerFanTelemetryService_PowerModeFanSettleMs_Is120()
    {
        Assert.Equal(120, AcerFanTelemetryService.PowerModeFanSettleMs);
        Assert.Equal(120, NHelperEngine.PowerModeFanSettleMs);
    }

    [Fact]
    public async Task Block3_AcerFanTelemetryService_QueryAllRejected_FallbackCpuAutoButGpuMax_TriggersRetry()
    {
        var transport = new FakeAcerWmiTransport();
        transport.ClassMethods[AcerWmiProtocol.GamingClass] =
        [
            AcerWmiProtocol.SetGamingFanBehavior,
            AcerWmiProtocol.GetGamingFanBehavior
        ];

        int gpuReadCount = 0;
        transport.GamingMethodReader = (method, input, _) =>
        {
            Assert.Equal(AcerWmiProtocol.GetGamingFanBehavior, method);
            return input switch
            {
                AcerWmiProtocol.FanBehaviorQueryAll => 0x0001UL, // non-zero status -> fallback path
                AcerWmiProtocol.FanBehaviorQueryCpu => 0x0100UL, // CPU Auto
                0x04u => Interlocked.Increment(ref gpuReadCount) == 1
                    ? 0x8000UL // 1st readback: GPU still Max
                    : 0x4000UL, // retry readback: GPU now Auto
                _ => null
            };
        };

        var service = new AcerFanTelemetryService(transport, delayAsync: (_, _) => Task.CompletedTask);
        var ok = await service.SetFansAsync(FanProfile.Auto);

        Assert.True(ok);
        Assert.Equal(2, transport.GamingInvocations.Count);
        Assert.All(transport.GamingInvocations, call =>
            Assert.Equal((AcerWmiProtocol.SetGamingFanBehavior, AcerWmiProtocol.FanBehaviorAuto), call));
    }

    [Fact]
    public async Task Block3_AcerFanTelemetryService_QueryAllRejected_FallbackCpuOnlyUnverifiedGpu_LogsOneTimeInfoAndDoesNotFalseRetry()
    {
        using var log = new IsolatedLogScope();
        var transport = new FakeAcerWmiTransport();
        transport.ClassMethods[AcerWmiProtocol.GamingClass] =
        [
            AcerWmiProtocol.SetGamingFanBehavior,
            AcerWmiProtocol.GetGamingFanBehavior
        ];

        var queryInputs = new List<uint>();
        transport.GamingMethodReader = (method, input, _) =>
        {
            Assert.Equal(AcerWmiProtocol.GetGamingFanBehavior, method);
            queryInputs.Add(input);
            return input switch
            {
                AcerWmiProtocol.FanBehaviorQueryAll => 0x0001UL, // non-zero status -> fallback
                AcerWmiProtocol.FanBehaviorQueryCpu => 0x0100UL, // CPU Auto
                AcerWmiProtocol.FanBehaviorQueryGpuB => 0x0000UL,
                AcerWmiProtocol.FanBehaviorQueryGpuA => 0x0000UL,
                _ => null
            };
        };

        var service = new AcerFanTelemetryService(transport, delayAsync: (_, _) => Task.CompletedTask);

        Assert.True(await service.SetFansAsync(FanProfile.Auto));
        Assert.Single(transport.GamingInvocations);
        Assert.Equal((AcerWmiProtocol.SetGamingFanBehavior, AcerWmiProtocol.FanBehaviorAuto), transport.GamingInvocations[0]);
        Assert.DoesNotContain(0u, queryInputs);
        Assert.Contains(AcerWmiProtocol.FanBehaviorQueryGpuB, queryInputs);
        Assert.Contains(AcerWmiProtocol.FanBehaviorQueryGpuA, queryInputs);

        Assert.True(await service.SetFansAsync(FanProfile.Auto));
        Assert.Equal(2, transport.GamingInvocations.Count);
        Assert.All(transport.GamingInvocations, call =>
            Assert.Equal((AcerWmiProtocol.SetGamingFanBehavior, AcerWmiProtocol.FanBehaviorAuto), call));
        Assert.DoesNotContain(0u, queryInputs);

        var cpuOnlyLines = log.ReadAllLines()
            .Where(l => l.Contains("confirmed CPU fan Auto only", StringComparison.Ordinal))
            .ToArray();
        Assert.Single(cpuOnlyLines);
        Assert.Contains("[INFO]", cpuOnlyLines[0], StringComparison.Ordinal);
    }

    // =========================================================================
    // Block 4: AppProfileCoordinator ActiveSceneId capture & restore
    // =========================================================================

    [Fact]
    public async Task Block4_AppProfileCoordinator_RestoresPreviousActiveSceneId_AndNullWhenNoneWasActive()
    {
        var dailyScene = new Scene
        {
            Id = "daily-occasion",
            Name = "Daily",
            SetProfile = true,
            Profile = PowerProfile.Quiet,
            SetFan = true,
            Fan = AppFanMode.Auto
        };
        var gamingScene = new Scene
        {
            Id = "gaming-occasion",
            Name = "Gaming",
            SetProfile = true,
            Profile = PowerProfile.Turbo,
            SetFan = true,
            Fan = AppFanMode.Max
        };
        var rules = new List<AppProfileRule>
        {
            new()
            {
                Executable = "Game.exe",
                DisplayName = "Game",
                SceneId = gamingScene.Id,
                Enabled = true
            }
        };

        // Case A: Prior scene "daily-occasion" was active -> game starts ("gaming-occasion") -> game exits -> restores "daily-occasion" without re-invoking ApplyScene.
        using (var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange)
        {
            SkipHostSideEffectsForTest = true,
            PowerModeSmuPollingSuppressMsForTest = 0,
            SetPowerModeOverrideForTest = _ => Task.CompletedTask,
            SetFansWithSettleOverrideForTest = (_, _, _) => Task.FromResult(true)
        })
        {
            await engine.ApplySceneAsync(dailyScene);
            Assert.Equal("daily-occasion", engine.ActiveSceneId);

            // Mutate profile after dailyScene so exit rollback proves RestorePreRuleSnapshotAsync ran (Balanced) instead of re-applying dailyScene (Quiet).
            await engine.SetPowerModeAsync(PowerProfile.Balanced, showOsd: false, trigger: "manual");
            Assert.Equal("daily-occasion", engine.ActiveSceneId);

            var osdTitles = new List<string>();
            engine.StatusOsdRequested += (title, _) => osdTitles.Add(title);
            var findSceneCalls = new List<string>();

            using var cts = new CancellationTokenSource();
            using var coordinator = new AppProfileCoordinator(
                engine,
                cts.Token,
                isEnabled: () => true,
                loadRules: () => rules,
                findScene: id =>
                {
                    findSceneCalls.Add(id);
                    return id == gamingScene.Id ? gamingScene : id == dailyScene.Id ? dailyScene : null;
                },
                persistActiveRule: _ => { });

            await coordinator.EvaluateRunningProcessesAsync(
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Game" });

            Assert.Equal("gaming-occasion", engine.ActiveSceneId);
            Assert.Equal(PowerProfile.Turbo, engine.CurrentProfile);
            Assert.Equal(AppFanMode.Max, engine.CurrentFanMode);

            osdTitles.Clear();
            findSceneCalls.Clear();

            await coordinator.EvaluateRunningProcessesAsync(
                new HashSet<string>(StringComparer.OrdinalIgnoreCase));

            Assert.Equal("daily-occasion", engine.ActiveSceneId);
            Assert.Equal(PowerProfile.Balanced, engine.CurrentProfile);
            Assert.Equal(AppFanMode.Auto, engine.CurrentFanMode);
            Assert.Empty(osdTitles);
            Assert.Empty(findSceneCalls);
        }

        // Case B: No scene was active before game launch -> game exits -> ActiveSceneId restored to null/empty.
        using (var engineNoScene = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange)
        {
            SkipHostSideEffectsForTest = true,
            PowerModeSmuPollingSuppressMsForTest = 0,
            SetPowerModeOverrideForTest = _ => Task.CompletedTask,
            SetFansWithSettleOverrideForTest = (_, _, _) => Task.FromResult(true)
        })
        {
            Assert.True(string.IsNullOrEmpty(engineNoScene.ActiveSceneId));

            using var cts = new CancellationTokenSource();
            using var coordinator = new AppProfileCoordinator(
                engineNoScene,
                cts.Token,
                isEnabled: () => true,
                loadRules: () => rules,
                findScene: id => id == gamingScene.Id ? gamingScene : null,
                persistActiveRule: _ => { });

            await coordinator.EvaluateRunningProcessesAsync(
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Game" });
            Assert.Equal("gaming-occasion", engineNoScene.ActiveSceneId);

            await coordinator.EvaluateRunningProcessesAsync(
                new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            Assert.True(string.IsNullOrEmpty(engineNoScene.ActiveSceneId));
        }
    }

    [Fact]
    public async Task Block4_AppProfileCoordinator_RestoresActiveSceneRegistryStateOnly_WithoutWritingSceneRequest()
    {
        using var settingsScope = SettingsManager.UseInMemoryStoreForTest();

        // Direct SceneStore contract: SetActive writes both ActiveKey and RequestKey;
        // SetActiveStateOnly updates ActiveKey without modifying RequestKey.
        SceneStore.SetActive("gaming-occasion");
        Assert.Equal("gaming-occasion", SceneStore.ActiveId);
        Assert.Equal("gaming-occasion", SettingsManager.Get(SceneStore.ActiveKey, ""));
        var initialRequest = SettingsManager.Get(SceneStore.RequestKey, "");
        Assert.StartsWith("gaming-occasion|", initialRequest, StringComparison.Ordinal);

        SceneStore.SetActiveStateOnly("daily-occasion");
        Assert.Equal("daily-occasion", SettingsManager.Get(SceneStore.ActiveKey, ""));
        Assert.Equal(initialRequest, SettingsManager.Get(SceneStore.RequestKey, ""));

        SceneStore.SetActiveStateOnly(null);
        Assert.Equal("", SettingsManager.Get(SceneStore.ActiveKey, ""));
        Assert.Equal(initialRequest, SettingsManager.Get(SceneStore.RequestKey, ""));

        // End-to-end AppProfileCoordinator restore with real NHelperEngine (previewMode: true, SkipHostSideEffectsForTest: false)
        // updates SceneStore.ActiveKey without rewriting SceneStore.RequestKey.
        var dailyScene = new Scene
        {
            Id = "daily-occasion",
            Name = "Daily",
            SetProfile = true,
            Profile = PowerProfile.Quiet,
            SetFan = true,
            Fan = AppFanMode.Auto
        };
        var gamingScene = new Scene
        {
            Id = "gaming-occasion",
            Name = "Gaming",
            SetProfile = true,
            Profile = PowerProfile.Turbo,
            SetFan = true,
            Fan = AppFanMode.Max
        };
        var rules = new List<AppProfileRule>
        {
            new()
            {
                Executable = "Game.exe",
                DisplayName = "Game",
                SceneId = gamingScene.Id,
                Enabled = true
            }
        };

        using (var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange))
        {
            await engine.ApplySceneAsync(dailyScene);
            Assert.Equal("daily-occasion", SettingsManager.Get(SceneStore.ActiveKey, ""));
            var dailyRequest = SettingsManager.Get(SceneStore.RequestKey, "");
            Assert.StartsWith("daily-occasion|", dailyRequest, StringComparison.Ordinal);

            using var cts = new CancellationTokenSource();
            using var coordinator = new AppProfileCoordinator(
                engine,
                cts.Token,
                isEnabled: () => true,
                loadRules: () => rules,
                findScene: id => id == gamingScene.Id ? gamingScene : id == dailyScene.Id ? dailyScene : null,
                persistActiveRule: _ => { });

            await coordinator.EvaluateRunningProcessesAsync(
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Game" });

            Assert.Equal("gaming-occasion", SettingsManager.Get(SceneStore.ActiveKey, ""));
            var gamingRequest = SettingsManager.Get(SceneStore.RequestKey, "");
            Assert.StartsWith("gaming-occasion|", gamingRequest, StringComparison.Ordinal);
            Assert.NotEqual(dailyRequest, gamingRequest);

            await coordinator.EvaluateRunningProcessesAsync(
                new HashSet<string>(StringComparer.OrdinalIgnoreCase));

            Assert.Equal("daily-occasion", engine.ActiveSceneId);
            Assert.Equal("daily-occasion", SettingsManager.Get(SceneStore.ActiveKey, ""));
            Assert.Equal(gamingRequest, SettingsManager.Get(SceneStore.RequestKey, ""));
        }

        using (var engineNoScene = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange))
        {
            using var cts = new CancellationTokenSource();
            using var coordinator = new AppProfileCoordinator(
                engineNoScene,
                cts.Token,
                isEnabled: () => true,
                loadRules: () => rules,
                findScene: id => id == gamingScene.Id ? gamingScene : null,
                persistActiveRule: _ => { });

            await coordinator.EvaluateRunningProcessesAsync(
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Game" });
            var gamingRequest = SettingsManager.Get(SceneStore.RequestKey, "");
            Assert.Equal("gaming-occasion", SettingsManager.Get(SceneStore.ActiveKey, ""));

            await coordinator.EvaluateRunningProcessesAsync(
                new HashSet<string>(StringComparer.OrdinalIgnoreCase));

            Assert.True(string.IsNullOrEmpty(engineNoScene.ActiveSceneId));
            Assert.Equal("", SettingsManager.Get(SceneStore.ActiveKey, ""));
            Assert.Equal(gamingRequest, SettingsManager.Get(SceneStore.RequestKey, ""));
        }
    }

    [Fact]
    public async Task Block4_AppProfileRestore_ManagedAmdSmuWithoutSavedBalancedCustom_AppliesDefaultBalancedSmuAndRestoresActiveScene()
    {
        using var settingsScope = SettingsManager.UseInMemoryStoreForTest();
        PawnIo.ResetSmuPollingSuppressionForTest();
        try
        {
            SettingsManager.Save("ManageAmdSmu", 1);
            AmdRyzenSmuManager.SaveFor(PowerProfile.Performance, onBattery: false, new AmdSmuLimits(54, 54, 65, 90));
            AmdRyzenSmuManager.ClearSavedFor(PowerProfile.Balanced, onBattery: false);
            SettingsManager.Save(SceneStore.ActiveKey, "");

            Assert.True(AmdRyzenSmuManager.IsManaged);
            Assert.False(AmdRyzenSmuManager.HasSavedFor(PowerProfile.Balanced, onBattery: false));

            var gate = new object();
            var reapplyAppliedCalls = new List<(PowerProfile Profile, bool OnBattery, AmdSmuLimits Limits, string Trigger)>();
            var applyCalls = new List<(PowerProfile Profile, bool OnBattery, AmdSmuLimits Limits, string Trigger)>();

            using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange)
            {
                SkipHostSideEffectsForTest = true,
                HonorAmdSmuSettingsInTests = true,
                PersistSceneStateInTests = true,
                PowerModeSmuSettleMsForTest = 20,
                PowerModeSmuPollingSuppressMsForTest = 100,
                SetPowerModeOverrideForTest = _ => Task.CompletedTask,
                SetFansWithSettleOverrideForTest = (_, _, _) => Task.FromResult(true),
                ReapplyAmdSmuOverrideForTest = (profile, onBattery, trigger, ct) =>
                {
                    var result = AmdRyzenSmuManager.ReapplyIfManagedCore(
                        profile,
                        onBattery,
                        trigger,
                        loadCoOffset: static () => 0,
                        canRunHardware: static () => false,
                        applyCo: static (offset, _, _) => new AmdCoApplyResult(true, "OK", offset),
                        isManaged: static () => AmdRyzenSmuManager.IsManaged,
                        hasSavedFor: AmdRyzenSmuManager.HasSavedFor,
                        loadFor: AmdRyzenSmuManager.LoadFor,
                        applyLimits: (p, batt, limits, trig, _) =>
                        {
                            lock (gate) reapplyAppliedCalls.Add((p, batt, limits, trig));
                            return new AmdSmuApplyResult(true, "OK", limits);
                        },
                        ct: ct);
                    return Task.FromResult(result);
                },
                ApplyAmdSmuOverrideForTest = (profile, onBattery, limits, trigger, _) =>
                {
                    lock (gate) applyCalls.Add((profile, onBattery, limits, trigger));
                    return Task.FromResult(new AmdSmuApplyResult(true, "OK", limits));
                }
            };

            // Establish Balanced/AC baseline with no active scene before game launch.
            await engine.SetPowerModeAsync(PowerProfile.Balanced, showOsd: false, trigger: "baseline");
            await engine.WaitPendingAmdSmuForTestAsync();
            Assert.Equal(PowerProfile.Balanced, engine.CurrentProfile);
            Assert.Null(engine.ActiveSceneId);
            Assert.Equal("", SettingsManager.Get(SceneStore.ActiveKey, ""));

            var gamingScene = new Scene
            {
                Id = "gaming-occasion",
                Name = "Gaming occasion",
                SetProfile = true,
                Profile = PowerProfile.Performance,
                SetFan = true,
                Fan = AppFanMode.Auto
            };
            var cs2Rule = new AppProfileRule
            {
                Executable = "cs2.exe",
                DisplayName = "CS2",
                SceneId = gamingScene.Id,
                AmdSmuPreset = "Max",
                Enabled = true
            };

            using var cts = new CancellationTokenSource();
            using var coordinator = new AppProfileCoordinator(
                engine,
                cts.Token,
                isEnabled: () => true,
                loadRules: () => new List<AppProfileRule> { cs2Rule },
                findScene: id => string.Equals(id, gamingScene.Id, StringComparison.Ordinal) ? gamingScene : null,
                persistActiveRule: _ => { });

            // 1. Game entry: applies gaming-occasion + Max SMU preset (54/54/65W @ 93C).
            lock (gate)
            {
                reapplyAppliedCalls.Clear();
                applyCalls.Clear();
            }

            await coordinator.EvaluateRunningProcessesAsync(
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "cs2" });
            await engine.WaitPendingAmdSmuForTestAsync();

            Assert.Equal("gaming-occasion", engine.ActiveSceneId);
            Assert.Equal("gaming-occasion", SettingsManager.Get(SceneStore.ActiveKey, ""));
            var gamingRequest = SettingsManager.Get(SceneStore.RequestKey, "");
            lock (gate)
            {
                Assert.Empty(reapplyAppliedCalls);
                Assert.Single(applyCalls);
                Assert.Equal(
                    (PowerProfile.Performance, false, new AmdSmuLimits(54, 54, 65, 93), "app:cs2"),
                    applyCalls[0]);
            }

            // 2. Game exit: Balanced/AC has no saved custom SMU limits, so app:restore MUST apply Balanced/AC defaults
            //    and restore ActiveScene back to null / "".
            lock (gate)
            {
                reapplyAppliedCalls.Clear();
                applyCalls.Clear();
            }

            await coordinator.EvaluateRunningProcessesAsync(
                new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            await engine.WaitPendingAmdSmuForTestAsync();

            lock (gate)
            {
                Assert.Empty(reapplyAppliedCalls);
                Assert.Single(applyCalls);
                Assert.Equal(
                    (PowerProfile.Balanced, false, AmdRyzenSmuManager.GetDefaultLimits(PowerProfile.Balanced, onBattery: false), "app:restore"),
                    applyCalls[0]);
            }
            Assert.Null(engine.ActiveSceneId);
            Assert.Equal("", SettingsManager.Get(SceneStore.ActiveKey, ""));
            Assert.Equal(gamingRequest, SettingsManager.Get(SceneStore.RequestKey, ""));
        }
        finally
        {
            PawnIo.ResetSmuPollingSuppressionForTest();
        }
    }

    [Fact]
    public async Task Block4_AppProfileRestore_ManagedAmdSmuWithSavedBalancedCustom_ReappliesCustomInsteadOfDefault()
    {
        using var settingsScope = SettingsManager.UseInMemoryStoreForTest();
        PawnIo.ResetSmuPollingSuppressionForTest();
        try
        {
            SettingsManager.Save("ManageAmdSmu", 1);
            AmdRyzenSmuManager.SaveFor(PowerProfile.Performance, onBattery: false, new AmdSmuLimits(54, 54, 65, 90));
            var customBalanced = new AmdSmuLimits(30, 38, 44, 82);
            AmdRyzenSmuManager.SaveFor(PowerProfile.Balanced, onBattery: false, customBalanced);

            Assert.True(AmdRyzenSmuManager.IsManaged);
            Assert.True(AmdRyzenSmuManager.HasSavedFor(PowerProfile.Balanced, onBattery: false));

            var gate = new object();
            var reapplyAppliedCalls = new List<(PowerProfile Profile, bool OnBattery, AmdSmuLimits Limits, string Trigger)>();
            var applyCalls = new List<(PowerProfile Profile, bool OnBattery, AmdSmuLimits Limits, string Trigger)>();

            using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange)
            {
                SkipHostSideEffectsForTest = true,
                HonorAmdSmuSettingsInTests = true,
                PersistSceneStateInTests = true,
                PowerModeSmuSettleMsForTest = 20,
                PowerModeSmuPollingSuppressMsForTest = 100,
                SetPowerModeOverrideForTest = _ => Task.CompletedTask,
                SetFansWithSettleOverrideForTest = (_, _, _) => Task.FromResult(true),
                ReapplyAmdSmuOverrideForTest = (profile, onBattery, trigger, ct) =>
                {
                    var result = AmdRyzenSmuManager.ReapplyIfManagedCore(
                        profile,
                        onBattery,
                        trigger,
                        loadCoOffset: static () => 0,
                        canRunHardware: static () => false,
                        applyCo: static (offset, _, _) => new AmdCoApplyResult(true, "OK", offset),
                        isManaged: static () => AmdRyzenSmuManager.IsManaged,
                        hasSavedFor: AmdRyzenSmuManager.HasSavedFor,
                        loadFor: AmdRyzenSmuManager.LoadFor,
                        applyLimits: (p, batt, limits, trig, _) =>
                        {
                            lock (gate) reapplyAppliedCalls.Add((p, batt, limits, trig));
                            return new AmdSmuApplyResult(true, "OK", limits);
                        },
                        ct: ct);
                    return Task.FromResult(result);
                },
                ApplyAmdSmuOverrideForTest = (profile, onBattery, limits, trigger, _) =>
                {
                    lock (gate) applyCalls.Add((profile, onBattery, limits, trigger));
                    return Task.FromResult(new AmdSmuApplyResult(true, "OK", limits));
                }
            };

            var dailyScene = new Scene
            {
                Id = "daily-occasion",
                Name = "Daily occasion",
                SetProfile = true,
                Profile = PowerProfile.Balanced,
                SetFan = true,
                Fan = AppFanMode.Auto
            };
            var gamingScene = new Scene
            {
                Id = "gaming-occasion",
                Name = "Gaming occasion",
                SetProfile = true,
                Profile = PowerProfile.Performance,
                SetFan = true,
                Fan = AppFanMode.Auto
            };
            var cs2Rule = new AppProfileRule
            {
                Executable = "cs2.exe",
                DisplayName = "CS2",
                SceneId = gamingScene.Id,
                AmdSmuPreset = "Max",
                Enabled = true
            };

            // Establish pre-game daily-occasion scene (Balanced/AC).
            await engine.ApplySceneAsync(dailyScene);
            await engine.WaitPendingAmdSmuForTestAsync();
            Assert.Equal(PowerProfile.Balanced, engine.CurrentProfile);
            Assert.Equal("daily-occasion", engine.ActiveSceneId);
            Assert.Equal("daily-occasion", SettingsManager.Get(SceneStore.ActiveKey, ""));

            using var cts = new CancellationTokenSource();
            using var coordinator = new AppProfileCoordinator(
                engine,
                cts.Token,
                isEnabled: () => true,
                loadRules: () => new List<AppProfileRule> { cs2Rule },
                findScene: id => id == gamingScene.Id ? gamingScene : id == dailyScene.Id ? dailyScene : null,
                persistActiveRule: _ => { });

            // 1. Game entry: applies gaming-occasion + Max SMU preset (54/54/65W @ 93C).
            lock (gate)
            {
                reapplyAppliedCalls.Clear();
                applyCalls.Clear();
            }

            await coordinator.EvaluateRunningProcessesAsync(
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "cs2" });
            await engine.WaitPendingAmdSmuForTestAsync();

            Assert.Equal("gaming-occasion", engine.ActiveSceneId);
            Assert.Equal("gaming-occasion", SettingsManager.Get(SceneStore.ActiveKey, ""));
            var gamingRequest = SettingsManager.Get(SceneStore.RequestKey, "");
            lock (gate)
            {
                Assert.Empty(reapplyAppliedCalls);
                Assert.Single(applyCalls);
                Assert.Equal(
                    (PowerProfile.Performance, false, new AmdSmuLimits(54, 54, 65, 93), "app:cs2"),
                    applyCalls[0]);
            }

            // 2. Game exit: Balanced/AC HAS saved custom limits, so app:restore MUST reapply custom limits
            //    without clobbering them with defaults, and restore ActiveScene back to "daily-occasion".
            lock (gate)
            {
                reapplyAppliedCalls.Clear();
                applyCalls.Clear();
            }

            await coordinator.EvaluateRunningProcessesAsync(
                new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            await engine.WaitPendingAmdSmuForTestAsync();

            lock (gate)
            {
                Assert.Single(reapplyAppliedCalls);
                Assert.Equal(
                    (PowerProfile.Balanced, false, customBalanced, "app:restore"),
                    reapplyAppliedCalls[0]);
                Assert.Empty(applyCalls);
            }
            Assert.Equal("daily-occasion", engine.ActiveSceneId);
            Assert.Equal("daily-occasion", SettingsManager.Get(SceneStore.ActiveKey, ""));
            Assert.Equal(gamingRequest, SettingsManager.Get(SceneStore.RequestKey, ""));
        }
        finally
        {
            PawnIo.ResetSmuPollingSuppressionForTest();
        }
    }

    [Fact]
    public async Task Block4_AppProfileRestore_WithCapturedStockBaseline_RestoresBaselineAndRespectsAntiCheatPause()
    {
        using var settingsScope = SettingsManager.UseInMemoryStoreForTest();
        PawnIo.ResetSmuPollingSuppressionForTest();
        AmdRyzenSmuManager.ResetBaselineStateForTest();
        try
        {
            SettingsManager.Save("ManageAmdSmu", 1);
            AmdRyzenSmuManager.ClearSavedFor(PowerProfile.Balanced, onBattery: false);

            // Capture laptop's real stock PM table baseline (41 / 46 / 54 W) before game rule applies Max.
            Assert.True(AmdRyzenSmuManager.TryCaptureStockBaseline(41.0, 46.0, 54.0));

            var gate = new object();
            var applyCalls = new List<(PowerProfile Profile, bool OnBattery, AmdSmuLimits Limits, string Trigger)>();

            using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange)
            {
                SkipHostSideEffectsForTest = true,
                HonorAmdSmuSettingsInTests = true,
                PowerModeSmuSettleMsForTest = 0,
                PowerModeSmuPollingSuppressMsForTest = 0,
                SetPowerModeOverrideForTest = _ => Task.CompletedTask,
                SetFansWithSettleOverrideForTest = (_, _, _) => Task.FromResult(true),
                ApplyAmdSmuOverrideForTest = (profile, onBattery, limits, trigger, _) =>
                {
                    lock (gate) applyCalls.Add((profile, onBattery, limits, trigger));
                    return Task.FromResult(new AmdSmuApplyResult(true, "OK", limits));
                }
            };

            var rule = new AppProfileRule
            {
                Executable = "cs2.exe",
                DisplayName = "CS2",
                Profile = PowerProfile.Performance,
                AmdSmuPreset = "Max",
                Enabled = true
            };

            using var cts = new CancellationTokenSource();
            using var coordinator = new AppProfileCoordinator(
                engine,
                cts.Token,
                isEnabled: () => true,
                loadRules: () => new List<AppProfileRule> { rule },
                findScene: _ => null,
                persistActiveRule: _ => { });

            await engine.SetPowerModeAsync(PowerProfile.Balanced, showOsd: false, trigger: "baseline");
            await coordinator.EvaluateRunningProcessesAsync(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "cs2" });
            await engine.WaitPendingAmdSmuForTestAsync();

            lock (gate) applyCalls.Clear();

            await coordinator.EvaluateRunningProcessesAsync(new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            await engine.WaitPendingAmdSmuForTestAsync();

            // Restored captured stock PM baseline (41/46/54W @ Balanced default temp 85C) instead of generic 35/42/48W defaults.
            lock (gate)
            {
                Assert.Single(applyCalls);
                Assert.Equal(
                    (PowerProfile.Balanced, false, new AmdSmuLimits(41, 46, 54, 85), "app:restore"),
                    applyCalls[0]);
            }

            // When PawnIO is paused in Anti-Cheat Mode (no test override), RestoreDefaultAmdSmuIfUnmanagedAsync skips cleanly.
            PawnIo.SetAntiCheatPausedCache(true);
            engine.ApplyAmdSmuOverrideForTest = null;
            await ((IAppProfileHost)engine).RestoreDefaultAmdSmuIfUnmanagedAsync(PowerProfile.Balanced);
            await engine.WaitPendingAmdSmuForTestAsync();
            Assert.True(PawnIo.IsAntiCheatPaused);
        }
        finally
        {
            PawnIo.SetAntiCheatPausedCache(null);
            AmdRyzenSmuManager.ResetBaselineStateForTest();
            PawnIo.ResetSmuPollingSuppressionForTest();
        }
    }

    // =========================================================================
    // Test helpers (local to V133FixesTests)
    // =========================================================================

    private static void RunOnStaAsync(Func<Task> action)
    {
        Exception? caught = null;
        var thread = new Thread(() =>
        {
            var prevCtx = SynchronizationContext.Current;
            var wfCtx = new WindowsFormsSynchronizationContext();
            SynchronizationContext.SetSynchronizationContext(wfCtx);
            try
            {
                var task = action();
                while (!task.IsCompleted)
                {
                    Application.DoEvents();
                    Thread.Sleep(5);
                }
                task.GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                caught = ex;
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(prevCtx);
                wfCtx.Dispose();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (caught != null)
            ExceptionDispatchInfo.Capture(caught).Throw();
    }

    private static T GetPrivateField<T>(object instance, string fieldName) where T : class
    {
        var field = instance.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        return Assert.IsAssignableFrom<T>(field!.GetValue(instance));
    }

    private static void SetPrivateProperty(object instance, string propName, object value)
    {
        var prop = instance.GetType().GetProperty(propName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        Assert.NotNull(prop);
        prop!.SetValue(instance, value);
    }

    private sealed class IsolatedLogScope : IDisposable
    {
        public string TempDir { get; }
        public string LogPath => Path.Combine(TempDir, "nhelper.log");

        public IsolatedLogScope()
        {
            TempDir = Path.Combine(Path.GetTempPath(), $"NHelper_V133LogTest_{Guid.NewGuid():N}");
            Logger.LogDirectoryOverride = TempDir;
            Logger.SuppressFileOutput = false;
        }

        public string[] ReadAllLines() =>
            File.Exists(LogPath)
                ? File.ReadAllLines(LogPath)
                : Array.Empty<string>();

        public void Dispose()
        {
            Logger.SuppressFileOutput = true;
            Logger.LogDirectoryOverride = null;

            if (Directory.Exists(TempDir))
            {
                try { Directory.Delete(TempDir, recursive: true); }
                catch { }
            }
        }
    }

    private sealed class NoOpPowerBackupStore : CpuPowerManager.IPowerBackupStore
    {
        public string[] GetValueNames() => Array.Empty<string>();
        public int GetInt(string key, int defaultValue) => defaultValue;
        public bool TrySaveInt(string key, int value) => false;
        public void Delete(string key) { }
    }

    private sealed class FakePowerSchemeBackend : CpuPowerManager.IPowerSchemeBackend
    {
        private static readonly Guid TestSchemeGuid = new("381b4222-f694-41f0-9685-ff5bb260df2e");

        public Guid ActiveScheme { get; set; } = TestSchemeGuid;
        public uint WriteSecondaryError { get; set; } = 2;
        public Dictionary<(Guid Setting, bool IsAc), uint> Values { get; } = new();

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
            if (IsSecondary(powerSettingGuid) && WriteSecondaryError != 0)
                return WriteSecondaryError;
            Values[(powerSettingGuid, true)] = valueIndex;
            return 0;
        }

        public uint WriteDcValueIndex(Guid schemeGuid, Guid subGroupGuid, Guid powerSettingGuid, uint valueIndex)
        {
            if (IsSecondary(powerSettingGuid) && WriteSecondaryError != 0)
                return WriteSecondaryError;
            Values[(powerSettingGuid, false)] = valueIndex;
            return 0;
        }

        public uint SetActiveScheme(Guid schemeGuid) => 0;

        public (int ExitCode, string StdOut, string StdErr) RunPowerCfg(string arguments) =>
            (1, string.Empty, "powercfg mock not configured");

        private static bool IsSecondary(Guid settingGuid) =>
            settingGuid == CpuPowerManager.Epp1SettingGuid ||
            settingGuid == CpuPowerManager.Boost1SettingGuid;
    }

    private sealed class FakeAcerWmiTransport : IAcerWmiTransport
    {
        public Dictionary<string, string[]> ClassMethods { get; } = new(StringComparer.Ordinal);
        public Func<string, uint, bool, ulong?>? GamingMethodReader { get; set; }
        public List<(string Method, ulong Input)> GamingInvocations { get; } = new();

        public bool IsHardwareSupported() => true;
        public void InvalidateConnections() { }
        public void InvalidateGaming() { }
        public void InvalidateBattery() { }
        public T ExecuteLocked<T>(Func<T> action) => action();
        public bool IsGamingAvailable() => true;

        public bool InvokeGaming(string methodName, ulong input)
        {
            GamingInvocations.Add((methodName, input));
            return true;
        }

        public ulong? InvokeGamingRaw(string methodName, ulong input)
        {
            GamingInvocations.Add((methodName, input));
            return null;
        }

        public bool TryInvokeGamingRaw(string methodName, ulong input, out ulong? output)
        {
            GamingInvocations.Add((methodName, input));
            output = null;
            return true;
        }

        public ulong? ReadGamingMethod(string methodName, uint input, bool logFailure = true) =>
            GamingMethodReader?.Invoke(methodName, input, logFailure);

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

        public WmiClassInfo ProbeGamingClass() =>
            ClassMethods.TryGetValue(AcerWmiProtocol.GamingClass, out var methods)
                ? new WmiClassInfo(true, null, methods)
                : new WmiClassInfo(false, null, Array.Empty<string>());

        public WmiClassInfo ProbeBatteryClass() => new(false, null, Array.Empty<string>());

        public bool TryGetClassMethods(string className, out string[] methods)
        {
            if (ClassMethods.TryGetValue(className, out var found))
            {
                methods = found;
                return true;
            }
            methods = Array.Empty<string>();
            return false;
        }

        public bool IsActionClassPresent() => false;
        public string[] GetClassMethods(string className) =>
            ClassMethods.TryGetValue(className, out var methods) ? methods : Array.Empty<string>();
    }
}
