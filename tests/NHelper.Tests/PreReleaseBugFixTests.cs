using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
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

[Collection("AppEventsStatic")]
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

        engine.SetAntiThrottle(true, 90);
        Assert.True(engine.AntiThrottleEnabled);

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
        Assert.True(disposedEngine.TryAcquireAndReleaseGatesAfterDispose());
        await disposedEngine.SetPowerModeAsync(PowerProfile.Balanced, showOsd: false);
        await disposedEngine.SetFanModeAsync(AppFanMode.Auto);
        Assert.True(disposedEngine.TryAcquireAndReleaseGatesAfterDispose());

        var racingEngine = new NHelperEngine(previewMode: true);
        await Task.WhenAll(
            Task.Run(() => racingEngine.SetPowerModeAsync(PowerProfile.Quiet, showOsd: false)),
            Task.Run(() => racingEngine.SetFanModeAsync(AppFanMode.Auto)),
            Task.Run(() => racingEngine.Dispose()),
            Task.Run(() => racingEngine.Dispose()),
            Task.Run(() => { _ = racingEngine.TryAcquireAndReleaseGatesAfterDispose(); }));
        Assert.True(racingEngine.TryAcquireAndReleaseGatesAfterDispose());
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

    [Theory]
    [InlineData(RefreshMode.Auto, 165)]
    [InlineData(RefreshMode.Fixed, 60)]
    public async Task AppPreRuleSnapshot_CaptureAndRestore_RestoresAllSevenEngineFields(RefreshMode preRuleRefreshMode, int preRuleRefreshHz)
    {
        using var regGuard = new RegistryValueGuard(NHelperEngine.FanModeKey, SceneStore.ActiveKey);
        using var engine = new NHelperEngine(previewMode: true);

        await engine.SetPowerModeAsync(PowerProfile.Performance, showOsd: false);
        await engine.SetFanModeAsync(AppFanMode.Custom);
        engine.SetWinKeyLock(true, showOsd: false);
        engine.SetLcdOverdrive(true);
        await engine.SetDtsPresetAsync("APO4-Game3");
        if (preRuleRefreshMode == RefreshMode.Fixed)
            engine.SetRefreshFixed(preRuleRefreshHz);
        else
            engine.SetRefreshAuto();

        var snap = engine.CapturePreRuleSnapshot();
        Assert.Equal(PowerProfile.Performance, snap.Profile);
        Assert.Equal(AppFanMode.Custom, snap.FanMode);
        Assert.True(snap.WinKeyLocked);
        Assert.True(snap.LcdOverdriveEnabled);
        Assert.Equal("APO4-Game3", snap.CurrentDtsPreset);
        Assert.Equal(preRuleRefreshMode, snap.RefreshMode);
        Assert.Equal(preRuleRefreshHz, snap.RefreshHz);

        // Mutate every tracked field (simulating an active per-app rule)
        await engine.SetPowerModeAsync(PowerProfile.Quiet, showOsd: false);
        await engine.SetFanModeAsync(AppFanMode.Auto);
        engine.SetWinKeyLock(false, showOsd: false);
        engine.SetLcdOverdrive(false);
        await engine.SetDtsPresetAsync("APO4-Automatic");
        if (preRuleRefreshMode == RefreshMode.Fixed)
            engine.SetRefreshAuto();
        else
            engine.SetRefreshFixed(60);

        Assert.Equal(PowerProfile.Quiet, engine.CurrentProfile);
        Assert.Equal(AppFanMode.Auto, engine.CurrentFanMode);
        Assert.False(engine.WinKeyLocked);
        Assert.False(engine.LcdOverdriveEnabled);
        Assert.Equal("APO4-Automatic", engine.CurrentDtsPreset);
        Assert.NotEqual(preRuleRefreshMode, engine.CurrentRefreshMode);
        Assert.NotEqual(preRuleRefreshHz, engine.CurrentRefreshHz);

        await engine.RestorePreRuleSnapshotAsync(snap, restoreRefresh: true, restoreSmu: false);

        Assert.Equal(PowerProfile.Performance, engine.CurrentProfile);
        Assert.Equal(AppFanMode.Custom, engine.CurrentFanMode);
        Assert.True(engine.WinKeyLocked);
        Assert.True(engine.LcdOverdriveEnabled);
        Assert.Equal("APO4-Game3", engine.CurrentDtsPreset);
        Assert.Equal(preRuleRefreshMode, engine.CurrentRefreshMode);
        Assert.Equal(preRuleRefreshHz, engine.CurrentRefreshHz);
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
        PawnIo.ReloadAntiCheatPausedCache();
        bool baseline = PawnIo.IsAntiCheatPaused;
        int regBefore = SettingsManager.Get(PawnIo.AntiCheatPausedKey, -999);
        try
        {
            PawnIo.SetAntiCheatPausedCache(!baseline);
            Assert.Equal(!baseline, PawnIo.IsAntiCheatPaused);
            Assert.Equal(regBefore, SettingsManager.Get(PawnIo.AntiCheatPausedKey, -999));

            AppEvents.RaiseSettingsImported();
            Assert.Equal(baseline, PawnIo.IsAntiCheatPaused);
            Assert.Equal(regBefore, SettingsManager.Get(PawnIo.AntiCheatPausedKey, -999));
        }
        finally { PawnIo.ReloadAntiCheatPausedCache(); }
    }

    [Fact]
    public async Task SettingsImported_InvalidatesEngineFanCurveCache()
    {
        const string key = "CpuCurve_Balanced";
        const string gpuKey = "GpuCurve_Balanced";
        using var regGuard = new RegistryValueGuard(key, gpuKey);
        using var engine = new NHelperEngine(previewMode: true);

        var customCurve = new List<FanPoint> { new(30, 99), new(100, 99) };
        await engine.SaveAndApplyCurvesAsync(PowerProfile.Balanced, customCurve, customCurve, activateCustom: false);
        Assert.Equal(customCurve, engine.GetCpuCurve(PowerProfile.Balanced));

        var importedCurve = new List<FanPoint> { new(30, 35), new(60, 65), new(100, 100) };
        bool registryWritable = SettingsManager.TrySave(key, FanCurveHelper.SerializeCurve(importedCurve));
        var expectedAfterReload = registryWritable
            ? importedCurve
            : FanCurveHelper.LoadCurveFromRegistry(key, FanCurveHelper.GetDefaultCpuCurve(PowerProfile.Balanced));

        Assert.NotEqual(customCurve, expectedAfterReload);
        // Before SettingsImported fires, engine still serves the stale cached curve
        Assert.Equal(customCurve, engine.GetCpuCurve(PowerProfile.Balanced));

        AppEvents.RaiseSettingsImported();
        Assert.Equal(expectedAfterReload, engine.GetCpuCurve(PowerProfile.Balanced));

        // Also verify SettingsBackupManager.ImportFromFile fires SettingsImported and invalidates the cache
        await engine.SaveAndApplyCurvesAsync(PowerProfile.Balanced, customCurve, customCurve, activateCustom: false);
        Assert.Equal(customCurve, engine.GetCpuCurve(PowerProfile.Balanced));

        var backupCurve = new List<FanPoint> { new(30, 45), new(60, 75), new(100, 100) };
        var backupJson = SettingsBackupManager.SerializeBackup(new Dictionary<string, object?>
        {
            [key] = FanCurveHelper.SerializeCurve(backupCurve)
        });
        var tempPath = Path.Combine(Path.GetTempPath(), $"nhelper-import-test-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(tempPath, backupJson);
            var result = SettingsBackupManager.ImportFromFile(tempPath);
            if (registryWritable)
            {
                Assert.True(result.Ok);
                Assert.Equal(backupCurve, engine.GetCpuCurve(PowerProfile.Balanced));
            }
            else
            {
                Assert.False(result.Ok);
                Assert.Equal(customCurve, engine.GetCpuCurve(PowerProfile.Balanced));

                var store = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                var memResult = SettingsBackupManager.ImportFromFile(
                    tempPath,
                    () => new Dictionary<string, object?>(store, StringComparer.OrdinalIgnoreCase),
                    (k, v) => { store[k] = v; return true; },
                    k => store.Remove(k),
                    AppEvents.RaiseSettingsImported);
                Assert.True(memResult.Ok);
                Assert.Equal(expectedAfterReload, engine.GetCpuCurve(PowerProfile.Balanced));
            }
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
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

    [Theory]
    [InlineData(0, 25)]
    [InlineData(25, 0)]
    [InlineData(50, 25)]
    [InlineData(75, 50)]
    [InlineData(100, 75)]
    public void PickNudgeBrightnessLevel_FullScale_StepsDownExceptAtZero(int targetLevel, int expected)
        => Assert.Equal(expected, AcerWmiManager.PickNudgeBrightnessLevel(targetLevel, AcerWmiManager.DefaultKeyboardBrightnessLevels));

    [Theory]
    [InlineData(0, 50)]
    [InlineData(50, 0)]
    [InlineData(100, 50)]
    public void PickNudgeBrightnessLevel_ReducedScale_SelectsAdjacentStep(int targetLevel, int expected)
        => Assert.Equal(expected, AcerWmiManager.PickNudgeBrightnessLevel(targetLevel, new[] { 0, 50, 100 }));

    [Fact]
    public void PickNudgeBrightnessLevel_DegenerateAndOffScaleCases_BehaveAsSpecified()
    {
        Assert.Null(AcerWmiManager.PickNudgeBrightnessLevel(50, null!));
        Assert.Null(AcerWmiManager.PickNudgeBrightnessLevel(50, Array.Empty<int>()));
        Assert.Null(AcerWmiManager.PickNudgeBrightnessLevel(100, new[] { 100 }));
        Assert.Null(AcerWmiManager.PickNudgeBrightnessLevel(50, new[] { 50, 50 }));

        // Off-scale / intermediate targets select the closest distinct step, preferring lower on ties.
        Assert.Equal(0, AcerWmiManager.PickNudgeBrightnessLevel(10, AcerWmiManager.DefaultKeyboardBrightnessLevels));
        Assert.Equal(25, AcerWmiManager.PickNudgeBrightnessLevel(30, AcerWmiManager.DefaultKeyboardBrightnessLevels));
        Assert.Equal(0, AcerWmiManager.PickNudgeBrightnessLevel(50, new[] { 0, 100 }));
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
