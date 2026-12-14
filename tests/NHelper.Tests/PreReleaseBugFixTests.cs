using System;
using System.Collections;
using System.Collections.Generic;
using System.Security;
using System.Threading.Tasks;
using Microsoft.Win32;
using NHelper.Diagnostics;
using NHelper.Engine;
using NHelper.Enums;
using NHelper.Helpers;
using NHelper.Managers;
using Xunit;

namespace NHelper.Tests;

public class PreReleaseBugFixTests
{
    [Theory]
    [InlineData(PowerProfile.Eco, true, true)]
    [InlineData(PowerProfile.Quiet, true, true)]
    [InlineData(PowerProfile.Balanced, true, false)]
    [InlineData(PowerProfile.Performance, true, false)]
    [InlineData(PowerProfile.Turbo, true, false)]
    [InlineData(PowerProfile.Eco, false, false)]
    [InlineData(PowerProfile.Quiet, false, false)]
    [InlineData(PowerProfile.Balanced, false, false)]
    [InlineData(PowerProfile.Performance, false, false)]
    [InlineData(PowerProfile.Turbo, false, false)]
    public void ShouldEnableWhisperMode_OnlyEnablesForQuietOrEcoWithNvidiaGpu(PowerProfile profile, bool hasNvidiaGpu, bool expected)
        => Assert.Equal(expected, NHelperEngine.ShouldEnableWhisperMode(profile, hasNvidiaGpu));

    [Fact]
    public async Task PreviewIgpuOnly_WhisperModeStaysDisabledWhenToggledOrSwitchedToQuiet()
    {
        using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.IgpuOnly);
        Assert.False(engine.HasNvidiaGpu);
        Assert.False(engine.WhisperModeEnabled);

        engine.SetWhisperMode(true);
        Assert.False(engine.WhisperModeEnabled);

        await engine.SetPowerModeAsync(PowerProfile.Quiet, showOsd: false);
        Assert.Equal(PowerProfile.Quiet, engine.CurrentProfile);
        Assert.False(engine.WhisperModeEnabled);
    }

    [Fact]
    public void SetAntiThrottle_WhenDisabled_ClearsOverrideFlagAndUpdatesState()
    {
        using var regGuard = new RegistryValueGuard(NHelperEngine.AntiThrottleEnabledKey, NHelperEngine.AntiThrottleTempKey);
        using var engine = new NHelperEngine(previewMode: true);

        engine.SetAntiThrottleOverrideForTest(true);
        Assert.True(engine.IsAntiThrottleOverridingAuto);

        engine.SetAntiThrottle(false, 90);

        Assert.False(engine.IsAntiThrottleOverridingAuto);
        Assert.False(engine.AntiThrottleEnabled);
        Assert.Equal(90, engine.AntiThrottleThresholdC);
    }

    [Fact]
    public async Task EngineDispose_IsIdempotentAndConcurrentCallsNeverThrowObjectDisposedException()
    {
        using var regGuard = new RegistryValueGuard(NHelperEngine.FanModeKey);

        var disposedEngine = new NHelperEngine(previewMode: true);
        disposedEngine.Dispose();
        disposedEngine.Dispose();
        await disposedEngine.SetPowerModeAsync(PowerProfile.Balanced, showOsd: false);
        await disposedEngine.SetFanModeAsync(AppFanMode.Auto);

        var racingEngine = new NHelperEngine(previewMode: true);
        await Task.WhenAll(
            Task.Run(() => racingEngine.SetPowerModeAsync(PowerProfile.Quiet, showOsd: false)),
            Task.Run(() => racingEngine.SetFanModeAsync(AppFanMode.Auto)),
            Task.Run(() => racingEngine.Dispose()),
            Task.Run(() => racingEngine.Dispose()));
    }

    [Theory]
    [InlineData(0, 1500)]
    [InlineData(20, 100)]
    [InlineData(-500, 100)]
    [InlineData(12000, 5000)]
    [InlineData(1800, 1800)]
    public void ClampCurveElapsed_NormalizesMinValueJitterSkewAndSleepGaps(int offsetMs, int expectedMs)
    {
        var now = new DateTime(2026, 12, 14, 12, 0, 0, DateTimeKind.Utc);
        var last = offsetMs == 0 ? DateTime.MinValue : now.AddMilliseconds(-offsetMs);
        Assert.Equal(TimeSpan.FromMilliseconds(expectedMs), NHelperEngine.ClampCurveElapsed(now, last));
    }

    [Fact]
    public void GetCpuCurve_ReturnsDefensiveCopyIsolatedFromCallerMutation()
    {
        using var engine = new NHelperEngine(previewMode: true);

        var first = engine.GetCpuCurve(PowerProfile.Balanced);
        Assert.NotEmpty(first);
        var originalCount = first.Count;
        var originalFirst = first[0];

        first[0] = new FanPoint(99, 99);
        first.Add(new FanPoint(100, 100));

        var second = engine.GetCpuCurve(PowerProfile.Balanced);
        Assert.Equal(originalCount, second.Count);
        Assert.Equal(originalFirst, second[0]);
    }

    [Theory]
    [InlineData("Off", FanRamp.Off)]
    [InlineData("off", FanRamp.Off)]
    [InlineData("Gentle", FanRamp.Gentle)]
    [InlineData(" GENTLE ", FanRamp.Gentle)]
    [InlineData("Balanced", FanRamp.Balanced)]
    [InlineData("Fast", FanRamp.Fast)]
    [InlineData("", FanRamp.Balanced)]
    [InlineData("   ", FanRamp.Balanced)]
    [InlineData("UltraTurbo", FanRamp.Balanced)]
    public void SetFanRampPreset_AcceptsValidPresetsAndNormalizesInvalidToBalanced(string input, string expected)
    {
        using var regGuard = new RegistryValueGuard(NHelperEngine.FanRampPresetKey);
        using var engine = new NHelperEngine(previewMode: true);

        engine.SetFanRampPreset(input);
        Assert.Equal(expected, engine.FanRampPreset);
    }

    [Fact]
    public void AppPreRuleSnapshot_PreservesAllSevenFieldsWithRecordValueEquality()
    {
        var a = new AppPreRuleSnapshot(PowerProfile.Performance, AppFanMode.Custom, true, true, "APO4-Game3", RefreshMode.Fixed, 165);
        var b = new AppPreRuleSnapshot(PowerProfile.Performance, AppFanMode.Custom, true, true, "APO4-Game3", RefreshMode.Fixed, 165);

        Assert.Equal(PowerProfile.Performance, a.Profile);
        Assert.Equal(AppFanMode.Custom, a.FanMode);
        Assert.True(a.WinKeyLocked);
        Assert.True(a.LcdOverdriveEnabled);
        Assert.Equal("APO4-Game3", a.CurrentDtsPreset);
        Assert.Equal(RefreshMode.Fixed, a.RefreshMode);
        Assert.Equal(165, a.RefreshHz);
        Assert.Equal(a, b);
        foreach (var modified in new[]
        {
            a with { Profile = PowerProfile.Quiet }, a with { FanMode = AppFanMode.Auto },
            a with { WinKeyLocked = false }, a with { LcdOverdriveEnabled = false },
            a with { CurrentDtsPreset = "APO4-Automatic" }, a with { RefreshMode = RefreshMode.Auto }, a with { RefreshHz = 60 }
        }) Assert.NotEqual(a, modified);
    }

    [Theory]
    [InlineData(75, 100, 75)]
    [InlineData(0, 100, 0)]
    [InlineData(-1, 50, 50)]
    [InlineData(-1, 0, 0)]
    [InlineData(150, 50, 100)]
    [InlineData(-1, 150, 100)]
    [InlineData(-1, -10, 0)]
    public void LightingSync_ResolveSavedBrightnessLevel_PrefersPrimaryIncludingZeroAndClamps(int primaryPct, int legacyLevel, int expected)
        => Assert.Equal(expected, LightingSync.ResolveSavedBrightnessLevel(primaryPct, legacyLevel));

    [Fact]
    public async Task LightingSync_Pause_DoesNotShortenActivePauseAndClearsCleanly()
    {
        LightingSync.ClearPauseForTest();
        try
        {
            Assert.False(LightingSync.IsPaused);
            LightingSync.Pause(TimeSpan.FromMilliseconds(500));
            Assert.True(LightingSync.IsPaused);

            LightingSync.Pause(TimeSpan.FromMilliseconds(10));
            await Task.Delay(30);
            Assert.True(LightingSync.IsPaused);

            LightingSync.ClearPauseForTest();
            Assert.False(LightingSync.IsPaused);
        }
        finally { LightingSync.ClearPauseForTest(); }
    }

    [Fact]
    public void LightingSync_GetDiagnosticsSnapshot_ReturnsInMemoryMetricsWithoutDiskFile()
    {
        var snapshot = LightingSync.GetDiagnosticsSnapshot();
        Assert.NotNull(snapshot);
        Assert.IsType<bool>(snapshot["running"]);
        Assert.IsType<string>(snapshot["source"]);
        Assert.IsType<string>(snapshot["soundMode"]);
        Assert.IsType<bool>(snapshot["lastFrameWritten"]);
    }

    [Fact]
    public void PawnIo_AntiCheatPausedCache_OverridesWithoutWritingRegistryAndResetsCleanly()
    {
        try
        {
            PawnIo.SetAntiCheatPausedCache(true);
            Assert.True(PawnIo.IsAntiCheatPaused);
            PawnIo.SetAntiCheatPausedCache(false);
            Assert.False(PawnIo.IsAntiCheatPaused);
            PawnIo.SetAntiCheatPausedCache(null);
            PawnIo.SetAntiCheatPausedCache(true);
            Assert.True(PawnIo.IsAntiCheatPaused);
        }
        finally { PawnIo.ReloadAntiCheatPausedCache(); }
    }

    [Fact]
    public void DiagnosticsRedactor_RedactsSensitiveKeysCaseInsensitivelyAcrossNestedContainers()
    {
        var input = new Dictionary<string, object?>
        {
            ["SerialNumber"] = "SN-TOP-123",
            ["UUID"] = "",
            ["MachineGuid"] = null,
            ["Model"] = "Nitro ANV16-41",
            ["Nested"] = new Dictionary<string, object?> { ["biosserialnumber"] = "BIOS-999", ["BaseBoardSerial"] = "BB-888", ["systemuuid"] = "SYS-UUID-777" },
            ["Items"] = new List<object?> { new Hashtable { ["aSsEtTaG"] = "ASSET-42", ["machineguid"] = "guid-1234", ["SafeTableKey"] = "keep-me" } }
        };

        var redacted = Assert.IsAssignableFrom<IDictionary<string, object?>>(DiagnosticsRedactor.RedactObject(input));
        Assert.Equal("<redacted>", redacted["SerialNumber"]);
        Assert.Equal("", redacted["UUID"]);
        Assert.Null(redacted["MachineGuid"]);
        Assert.Equal("Nitro ANV16-41", redacted["Model"]);

        var nested = Assert.IsAssignableFrom<IDictionary<string, object?>>(redacted["Nested"]);
        Assert.Equal("<redacted>", nested["biosserialnumber"]);
        Assert.Equal("<redacted>", nested["BaseBoardSerial"]);
        Assert.Equal("<redacted>", nested["systemuuid"]);

        var items = Assert.IsAssignableFrom<IList<object?>>(redacted["Items"]);
        var table = Assert.IsAssignableFrom<IDictionary<string, object?>>(items[0]);
        Assert.Equal("<redacted>", table["AssetTag"]);
        Assert.Equal("<redacted>", table["MachineGuid"]);
        Assert.Equal("keep-me", table["SafeTableKey"]);
    }

    private sealed class RegistryValueGuard : IDisposable
    {
        private readonly bool _accessible;
        private readonly bool _subKeyExisted;
        private readonly Dictionary<string, (bool Exists, object? Value, RegistryValueKind Kind)> _saved = new();

        public RegistryValueGuard(params string[] valueNames)
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(AppIdentity.RegPath, writable: false);
                _accessible = true;
                _subKeyExisted = key != null;
                foreach (var name in valueNames)
                {
                    var val = key?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                    _saved[name] = val != null ? (true, val, key!.GetValueKind(name)) : (false, null, RegistryValueKind.Unknown);
                }
            }
            catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException) { _accessible = false; }
        }

        public void Dispose()
        {
            if (!_accessible) return;
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(AppIdentity.RegPath, writable: true);
                if (key == null) return;
                foreach (var (name, entry) in _saved)
                    if (entry.Exists && entry.Value != null) key.SetValue(name, entry.Value, entry.Kind);
                    else key.DeleteValue(name, throwOnMissingValue: false);
                if (!_subKeyExisted && key.ValueCount == 0 && key.SubKeyCount == 0) { key.Close(); Registry.CurrentUser.DeleteSubKey(AppIdentity.RegPath, throwOnMissingSubKey: false); }
            }
            catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException) { }
        }
    }
}
