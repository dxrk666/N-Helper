using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NHelper.Engine;
using NHelper.Enums;
using NHelper.Managers;
using Xunit;

namespace NHelper.Tests;

public class FanStickinessTests
{
    private static (NHelperEngine Engine, List<string> Events, List<(FanProfile Profile, int SettleMs)> FanWrites, List<(int Cpu, int Gpu, int SettleMs)> CustomWrites, List<PowerProfile> PowerWrites)
        CreateInstrumentedEngine()
    {
        var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange)
        {
            SkipHostSideEffectsForTest = true
        };

        var events = new List<string>();
        var fanWrites = new List<(FanProfile Profile, int SettleMs)>();
        var customWrites = new List<(int Cpu, int Gpu, int SettleMs)>();
        var powerWrites = new List<PowerProfile>();

        engine.SetPowerModeOverrideForTest = profile =>
        {
            powerWrites.Add(profile);
            events.Add($"power:{profile}");
            return Task.CompletedTask;
        };

        engine.SetFansWithSettleOverrideForTest = (fan, settleMs, _) =>
        {
            fanWrites.Add((fan, settleMs));
            events.Add($"fan:{fan}:{settleMs}");
            return Task.FromResult(true);
        };

        engine.SetCustomFansWithSettleOverrideForTest = (cpu, gpu, settleMs, _) =>
        {
            customWrites.Add((cpu, gpu, settleMs));
            events.Add($"custom:{settleMs}");
            return Task.FromResult(true);
        };

        return (engine, events, fanWrites, customWrites, powerWrites);
    }

    [Fact]
    public async Task RestorePreRuleSnapshot_TurboMaxToBalancedAuto_WritesTargetAtomicallyWithZeroIntermediateMaxWrite()
    {
        var (engine, events, fanWrites, customWrites, powerWrites) = CreateInstrumentedEngine();
        using var _ = engine;

        // Establish pre-rule state: Balanced + Auto
        await engine.SetPowerAndFanModeAsync(PowerProfile.Balanced, AppFanMode.Auto, showOsd: false, trigger: "setup");
        var snapshot = engine.CapturePreRuleSnapshot();
        Assert.Equal(PowerProfile.Balanced, snapshot.Profile);
        Assert.Equal(AppFanMode.Auto, snapshot.FanMode);

        // Activate a gaming scene: Turbo + Max
        await engine.ApplySceneAsync(new Scene
        {
            Id = "game",
            Name = "Game",
            SetProfile = true,
            Profile = PowerProfile.Turbo,
            SetFan = true,
            Fan = AppFanMode.Max
        });
        Assert.Equal(PowerProfile.Turbo, engine.CurrentProfile);
        Assert.Equal(AppFanMode.Max, engine.CurrentFanMode);

        events.Clear();
        fanWrites.Clear();
        customWrites.Clear();
        powerWrites.Clear();

        // Restore pre-rule snapshot atomically
        await engine.RestorePreRuleSnapshotAsync(snapshot, restoreRefresh: false, restoreSmu: false);

        Assert.Equal(PowerProfile.Balanced, engine.CurrentProfile);
        Assert.Equal(AppFanMode.Auto, engine.CurrentFanMode);
        Assert.Equal(new[] { PowerProfile.Balanced }, powerWrites);
        Assert.Equal(new[] { (FanProfile.Auto, NHelperEngine.PowerModeFanSettleMs) }, fanWrites);
        Assert.Empty(customWrites);
        Assert.Equal(
            new[]
            {
                $"power:{PowerProfile.Balanced}",
                $"fan:{FanProfile.Auto}:{NHelperEngine.PowerModeFanSettleMs}"
            },
            events);
    }

    [Fact]
    public async Task RestorePreRuleSnapshot_TurboMaxToBalancedCustom_WritesCustomDirectlyWithoutIntermediateMaxWrite()
    {
        var (engine, events, fanWrites, customWrites, powerWrites) = CreateInstrumentedEngine();
        using var _ = engine;

        await engine.SetPowerAndFanModeAsync(PowerProfile.Balanced, AppFanMode.Custom, showOsd: false, trigger: "setup");
        var snapshot = engine.CapturePreRuleSnapshot();

        await engine.SetPowerAndFanModeAsync(PowerProfile.Turbo, AppFanMode.Max, showOsd: false, trigger: "rule");
        events.Clear();
        fanWrites.Clear();
        customWrites.Clear();
        powerWrites.Clear();

        await engine.RestorePreRuleSnapshotAsync(snapshot, restoreRefresh: false, restoreSmu: false);

        Assert.Equal(PowerProfile.Balanced, engine.CurrentProfile);
        Assert.Equal(AppFanMode.Custom, engine.CurrentFanMode);
        Assert.Equal(new[] { PowerProfile.Balanced }, powerWrites);
        Assert.Empty(fanWrites);
        var customWrite = Assert.Single(customWrites);
        Assert.Equal(NHelperEngine.PowerModeFanSettleMs, customWrite.SettleMs);
        Assert.Equal(
            new[]
            {
                $"power:{PowerProfile.Balanced}",
                $"custom:{NHelperEngine.PowerModeFanSettleMs}"
            },
            events);
    }

    [Fact]
    public async Task ApplySceneAsync_AllFourProfileFanCombinationsAndLeave_ExecuteAtomicallyWithoutSpuriousWrites()
    {
        var (engine, events, fanWrites, customWrites, powerWrites) = CreateInstrumentedEngine();
        using var _ = engine;

        await engine.SetPowerAndFanModeAsync(PowerProfile.Balanced, AppFanMode.Auto, showOsd: false, trigger: "init");

        // 1. SetProfile=true, SetFan=true (Max): single atomic power + Max fan with settle delay
        events.Clear();
        fanWrites.Clear();
        powerWrites.Clear();
        await engine.ApplySceneAsync(new Scene
        {
            Id = "s1",
            Name = "Both",
            SetProfile = true,
            Profile = PowerProfile.Performance,
            SetFan = true,
            Fan = AppFanMode.Max
        });
        Assert.Equal(PowerProfile.Performance, engine.CurrentProfile);
        Assert.Equal(AppFanMode.Max, engine.CurrentFanMode);
        Assert.Equal(
            new[]
            {
                $"power:{PowerProfile.Performance}",
                $"fan:{FanProfile.Max}:{NHelperEngine.PowerModeFanSettleMs}"
            },
            events);

        // 2a. SetProfile=true, SetFan=false: preserves current fan mode (Max) and reapplies with settle
        events.Clear();
        await engine.ApplySceneAsync(new Scene
        {
            Id = "s2a",
            Name = "ProfileOnly",
            SetProfile = true,
            Profile = PowerProfile.Turbo,
            SetFan = false,
            Fan = AppFanMode.Auto
        });
        Assert.Equal(PowerProfile.Turbo, engine.CurrentProfile);
        Assert.Equal(AppFanMode.Max, engine.CurrentFanMode);
        Assert.Equal(
            new[]
            {
                $"power:{PowerProfile.Turbo}",
                $"fan:{FanProfile.Max}:{NHelperEngine.PowerModeFanSettleMs}"
            },
            events);

        // 2b. SetProfile=true, SetFan=true, Fan=Leave: behaves identically to SetFan=false (preserves Max)
        events.Clear();
        await engine.ApplySceneAsync(new Scene
        {
            Id = "s2b",
            Name = "ProfileWithLeaveFan",
            SetProfile = true,
            Profile = PowerProfile.Balanced,
            SetFan = true,
            Fan = AppFanMode.Leave
        });
        Assert.Equal(PowerProfile.Balanced, engine.CurrentProfile);
        Assert.Equal(AppFanMode.Max, engine.CurrentFanMode);
        Assert.Equal(
            new[]
            {
                $"power:{PowerProfile.Balanced}",
                $"fan:{FanProfile.Max}:{NHelperEngine.PowerModeFanSettleMs}"
            },
            events);

        // 3. SetProfile=false, SetFan=true (Auto): 0 power writes, 1 fan write with settle=0
        events.Clear();
        await engine.ApplySceneAsync(new Scene
        {
            Id = "s3",
            Name = "FanOnly",
            SetProfile = false,
            Profile = PowerProfile.Quiet,
            SetFan = true,
            Fan = AppFanMode.Auto
        });
        Assert.Equal(PowerProfile.Balanced, engine.CurrentProfile);
        Assert.Equal(AppFanMode.Auto, engine.CurrentFanMode);
        Assert.Equal(new[] { $"fan:{FanProfile.Auto}:0" }, events);

        // 4a. SetProfile=false, SetFan=false: 0 power writes, 0 fan writes
        events.Clear();
        await engine.ApplySceneAsync(new Scene
        {
            Id = "s4a",
            Name = "Neither",
            SetProfile = false,
            SetFan = false
        });
        Assert.Empty(events);
        Assert.Equal(PowerProfile.Balanced, engine.CurrentProfile);
        Assert.Equal(AppFanMode.Auto, engine.CurrentFanMode);

        // 4b. SetProfile=false, SetFan=true, Fan=Leave: 0 power writes, 0 fan writes
        events.Clear();
        await engine.ApplySceneAsync(new Scene
        {
            Id = "s4b",
            Name = "NeitherLeave",
            SetProfile = false,
            SetFan = true,
            Fan = AppFanMode.Leave
        });
        Assert.Empty(events);
        Assert.Equal(PowerProfile.Balanced, engine.CurrentProfile);
        Assert.Equal(AppFanMode.Auto, engine.CurrentFanMode);
        Assert.Empty(customWrites);
    }

    [Fact]
    public async Task SetPowerModeAsync_SameProfile_StillReappliesHardwareAndFans()
    {
        var (engine, events, _, _, _) = CreateInstrumentedEngine();
        using var _ = engine;

        await engine.SetPowerAndFanModeAsync(PowerProfile.Balanced, AppFanMode.Auto, showOsd: false, trigger: "init");
        events.Clear();

        // Calling SetPowerModeAsync with the already-current profile MUST NOT short-circuit
        await engine.SetPowerModeAsync(PowerProfile.Balanced, showOsd: false, trigger: "power-change");

        Assert.Equal(
            new[]
            {
                $"power:{PowerProfile.Balanced}",
                $"fan:{FanProfile.Auto}:{NHelperEngine.PowerModeFanSettleMs}"
            },
            events);
    }

    [Fact]
    public async Task SetFanModeAsync_Standalone_WritesImmediatelyWithZeroSettleDelayAndZeroPowerWrites()
    {
        var (engine, events, fanWrites, customWrites, powerWrites) = CreateInstrumentedEngine();
        using var _ = engine;

        await engine.SetPowerAndFanModeAsync(PowerProfile.Balanced, AppFanMode.Auto, showOsd: false, trigger: "init");
        events.Clear();
        fanWrites.Clear();
        customWrites.Clear();
        powerWrites.Clear();

        await engine.SetFanModeAsync(AppFanMode.Max);
        await engine.SetFanModeAsync(AppFanMode.Custom);
        await engine.SetFanModeAsync(AppFanMode.Auto);

        Assert.Empty(powerWrites);
        Assert.Equal(
            new[]
            {
                (FanProfile.Max, 0),
                (FanProfile.Auto, 0)
            },
            fanWrites);
        var customWrite = Assert.Single(customWrites);
        Assert.Equal(0, customWrite.SettleMs);
        Assert.Equal(new[] { "fan:Max:0", "custom:0", "fan:Auto:0" }, events);
    }

    [Theory]
    [InlineData(PowerProfile.Quiet, AppFanMode.Max)]
    [InlineData(PowerProfile.Quiet, AppFanMode.Custom)]
    [InlineData(PowerProfile.Eco, AppFanMode.Max)]
    [InlineData(PowerProfile.Eco, AppFanMode.Custom)]
    public async Task SetPowerAndFanModeAsync_LockedProfile_WritesAutoHardwareWhilePreservingPreferredFanMode(
        PowerProfile lockedProfile,
        AppFanMode requestedFanMode)
    {
        var (engine, events, fanWrites, customWrites, powerWrites) = CreateInstrumentedEngine();
        using var _ = engine;

        await engine.SetPowerAndFanModeAsync(lockedProfile, requestedFanMode, showOsd: false, trigger: "app:restore");

        Assert.Equal(lockedProfile, engine.CurrentProfile);
        Assert.Equal(requestedFanMode, engine.CurrentFanMode);
        Assert.True(engine.IsFanModeLocked);
        Assert.Equal(AppFanMode.Auto, engine.EffectiveFanMode);
        Assert.Equal(new[] { lockedProfile }, powerWrites);
        Assert.Equal(new[] { (FanProfile.Auto, NHelperEngine.PowerModeFanSettleMs) }, fanWrites);
        Assert.Empty(customWrites);
        Assert.Equal(
            new[]
            {
                $"power:{lockedProfile}",
                $"fan:{FanProfile.Auto}:{NHelperEngine.PowerModeFanSettleMs}"
            },
            events);
    }

    [Fact]
    public async Task DisposedEngine_DoesNotMutateProfileOrFanModeOrWriteHardware()
    {
        var (engine, events, _, _, _) = CreateInstrumentedEngine();
        await engine.SetPowerAndFanModeAsync(PowerProfile.Balanced, AppFanMode.Auto, showOsd: false, trigger: "init");
        events.Clear();

        engine.Dispose();

        await engine.SetFanModeAsync(AppFanMode.Max);
        await engine.SetPowerModeAsync(PowerProfile.Turbo, showOsd: false, trigger: "after-dispose");
        await engine.SetPowerAndFanModeAsync(PowerProfile.Performance, AppFanMode.Custom, showOsd: false, trigger: "after-dispose");
        await engine.ApplySceneAsync(new Scene
        {
            Id = "after-dispose",
            Name = "AfterDispose",
            SetProfile = true,
            Profile = PowerProfile.Turbo,
            SetFan = true,
            Fan = AppFanMode.Max
        });

        Assert.Equal(PowerProfile.Balanced, engine.CurrentProfile);
        Assert.Equal(AppFanMode.Auto, engine.CurrentFanMode);
        Assert.Empty(events);

        // Also verify preview-mode early return guards against post-dispose mutation
        var previewEngine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange);
        var initialProfile = previewEngine.CurrentProfile;
        var initialFan = previewEngine.CurrentFanMode;
        previewEngine.Dispose();

        await previewEngine.SetPowerModeAsync(PowerProfile.Quiet, showOsd: false);
        await previewEngine.SetPowerAndFanModeAsync(PowerProfile.Quiet, AppFanMode.Max, showOsd: false);
        await previewEngine.SetFanModeAsync(AppFanMode.Custom);

        Assert.Equal(initialProfile, previewEngine.CurrentProfile);
        Assert.Equal(initialFan, previewEngine.CurrentFanMode);
    }
}
