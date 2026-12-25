using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NHelper.Engine;
using NHelper.Enums;
using NHelper.Localization;
using NHelper.Managers;
using NHelper.Ui;
using Xunit;

namespace NHelper.Tests;

[Collection("AppEventsStatic")]
public class V131FixesTests
{
    [Theory]
    [InlineData(null, null, 0)]
    [InlineData(null, 150, 150)]
    [InlineData(0, 150, 150)]
    [InlineData(200, 150, 200)]
    [InlineData(0, 0, 0)]
    [InlineData(100, null, 100)]
    [InlineData(0, -50, -50)]
    public void NvidiaGpuManager_ResolveMemoryOffsetValue_ResolvesCoexistenceAndFallbacks(
        int? canonicalValue,
        int? legacyValue,
        int expected)
    {
        var actual = NvidiaGpuManager.ResolveMemoryOffsetValue(canonicalValue, legacyValue);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void NvidiaGpuManager_MigrateLegacyMemoryKeyNames_CoexistenceAndIdempotent()
    {
        var store = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["GpuMemory_Performance"] = 0,
            ["GpuMem_Performance"] = 150
        };
        var writes = 0;
        var deletes = 0;

        int GetInt(string key, int defaultValue) =>
            store.TryGetValue(key, out var val) ? val : defaultValue;

        void Save(string key, object value)
        {
            writes++;
            store[key] = Convert.ToInt32(value);
        }

        void Delete(string key)
        {
            deletes++;
            store.Remove(key);
        }

        NvidiaGpuManager.MigrateLegacyMemoryKeyNames(GetInt, Save, Delete);

        Assert.Equal(150, store["GpuMemory_Performance"]);
        Assert.False(store.ContainsKey("GpuMem_Performance"));
        Assert.Equal(1, writes);
        Assert.Equal(1, deletes);

        // Second pass must be a no-op.
        writes = 0;
        deletes = 0;
        NvidiaGpuManager.MigrateLegacyMemoryKeyNames(GetInt, Save, Delete);

        Assert.Equal(0, writes);
        Assert.Equal(0, deletes);
        Assert.Equal(150, store["GpuMemory_Performance"]);
    }

    [Fact]
    public void NvidiaGpuManager_MigrateLegacyMemoryKeyNames_KeepsNonZeroCanonicalAndDeletesLegacy()
    {
        var store = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["GpuMemory_Turbo"] = 200,
            ["GpuMem_Turbo"] = 100
        };

        NvidiaGpuManager.MigrateLegacyMemoryKeyNames(
            (key, def) => store.TryGetValue(key, out var val) ? val : def,
            (key, val) => store[key] = Convert.ToInt32(val),
            key => store.Remove(key));

        Assert.Equal(200, store["GpuMemory_Turbo"]);
        Assert.False(store.ContainsKey("GpuMem_Turbo"));
    }

    [Fact]
    public void NvidiaGpuManager_MigrateLegacyMemoryKeyNames_NoLegacyKeys_PerformsZeroWritesOrDeletes()
    {
        var store = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["GpuMemory_Balanced"] = 75
        };
        var writes = 0;
        var deletes = 0;

        NvidiaGpuManager.MigrateLegacyMemoryKeyNames(
            (key, def) => store.TryGetValue(key, out var val) ? val : def,
            (key, val) =>
            {
                writes++;
                store[key] = Convert.ToInt32(val);
            },
            key =>
            {
                deletes++;
                store.Remove(key);
            });

        Assert.Equal(0, writes);
        Assert.Equal(0, deletes);
        Assert.Equal(75, store["GpuMemory_Balanced"]);
    }

    [Theory]
    [InlineData("""
        {
          "Product": "N-Helper",
          "SchemaVersion": 1,
          "Settings": {
            "GpuMem_Performance": { "Type": "int", "Value": "150" }
          }
        }
        """)]
    [InlineData("""
        {
          "Product": "N-Helper",
          "SchemaVersion": 1,
          "Settings": {
            "GpuMemory_Performance": { "Type": "int", "Value": "0" },
            "GpuMem_Performance": { "Type": "int", "Value": "150" }
          }
        }
        """)]
    public void SettingsBackup_DeserializeBackup_NormalizesLegacyGpuMemToCanonicalOnly(string json)
    {
        var restored = SettingsBackupManager.DeserializeBackup(json);

        Assert.Single(restored);
        Assert.False(restored.ContainsKey("GpuMem_Performance"));
        Assert.Equal(150, Assert.IsType<int>(restored["GpuMemory_Performance"]));
    }

    [Fact]
    public void SettingsBackup_DeserializeBackup_PreservesNonZeroCanonicalOverLegacyGpuMem()
    {
        const string json = """
            {
              "Product": "N-Helper",
              "SchemaVersion": 1,
              "Settings": {
                "GpuMemory_Turbo": { "Type": "int", "Value": "200" },
                "GpuMem_Turbo": { "Type": "int", "Value": "100" }
              }
            }
            """;

        var restored = SettingsBackupManager.DeserializeBackup(json);

        Assert.Single(restored);
        Assert.False(restored.ContainsKey("GpuMem_Turbo"));
        Assert.Equal(200, Assert.IsType<int>(restored["GpuMemory_Turbo"]));
    }

    [Theory]
    [InlineData("""{"Product":"N-Helper","SchemaVersion":1,"Settings":{"GpuMem_Turbo":{"Type":"int","Value":"abc"}}}""")]
    [InlineData("""{"Product":"N-Helper","SchemaVersion":1,"Settings":{"GpuMem_Turbo":{"Type":"string","Value":"abc"}}}""")]
    public void SettingsBackup_DeserializeBackup_MalformedLegacyGpuMem_ThrowsInvalidDataException(string json)
    {
        Assert.Throws<InvalidDataException>(() => SettingsBackupManager.DeserializeBackup(json));
    }

    [Fact]
    public void SettingsBackup_SerializeAndExportToFile_NormalizesLegacyGpuMemAndCountsExactEntries()
    {
        var input = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["GpuMem_Turbo"] = 150,
            ["GpuMemory_Turbo"] = 0,
            ["UiLanguage"] = "en",
            ["ManageGpuClocks"] = 1
        };

        var json = SettingsBackupManager.SerializeBackup(input);
        Assert.DoesNotContain("GpuMem_Turbo", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ManageGpuClocks", json, StringComparison.OrdinalIgnoreCase);

        using (var doc = JsonDocument.Parse(json))
        {
            var settingsEl = doc.RootElement.GetProperty("Settings");
            Assert.True(settingsEl.TryGetProperty("GpuMemory_Turbo", out var memEl));
            Assert.Equal("150", memEl.GetProperty("Value").GetString());
            Assert.Equal("int", memEl.GetProperty("Type").GetString());
            Assert.False(settingsEl.TryGetProperty("GpuMem_Turbo", out _));
            Assert.False(settingsEl.TryGetProperty("ManageGpuClocks", out _));
        }

        var tempPath = Path.Combine(Path.GetTempPath(), $"nhelper-v131-export-{Guid.NewGuid():N}.json");
        try
        {
            var res = SettingsBackupManager.ExportToFile(tempPath, () => input);
            Assert.True(res.Ok);
            Assert.Equal(2, res.Count);

            var exportedJson = File.ReadAllText(tempPath);
            Assert.DoesNotContain("GpuMem_Turbo", exportedJson, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("ManageGpuClocks", exportedJson, StringComparison.OrdinalIgnoreCase);

            using var exportedDoc = JsonDocument.Parse(exportedJson);
            var settingsCount = 0;
            foreach (var _ in exportedDoc.RootElement.GetProperty("Settings").EnumerateObject())
                settingsCount++;
            Assert.Equal(res.Count, settingsCount);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    [Fact]
    public void SettingsBackup_ImportFromFile_DeletesShadowLegacyKeyAndRollsBackOnFailure()
    {
        var store = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["GpuMem_Turbo"] = 150,
            ["UiLanguage"] = "en"
        };

        var deletedKeys = new List<string>();
        var backupJson = """
            {
              "Product": "N-Helper",
              "SchemaVersion": 1,
              "Settings": {
                "GpuMemory_Turbo": { "Type": "int", "Value": "0" },
                "UiLanguage": { "Type": "string", "Value": "ru" }
              }
            }
            """;

        var tempPath = Path.Combine(Path.GetTempPath(), $"nhelper-v131-import-rollback-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(tempPath, backupJson);
            var eventsRaised = false;

            var result = SettingsBackupManager.ImportFromFile(
                tempPath,
                readAll: () => new Dictionary<string, object?>(store, StringComparer.OrdinalIgnoreCase),
                trySave: (key, value) =>
                {
                    if (string.Equals(key, "UiLanguage", StringComparison.OrdinalIgnoreCase))
                        return false;

                    store[key] = value;
                    return true;
                },
                deleteKey: key =>
                {
                    deletedKeys.Add(key);
                    store.Remove(key);
                },
                raiseEvents: () => eventsRaised = true);

            Assert.False(result.Ok);
            Assert.Equal(0, result.Count);
            Assert.False(eventsRaised);
            Assert.Contains("GpuMem_Turbo", deletedKeys, StringComparer.OrdinalIgnoreCase);
            Assert.Equal(150, Assert.IsType<int>(store["GpuMem_Turbo"]));
            Assert.Equal("en", Assert.IsType<string>(store["UiLanguage"]));
            Assert.False(store.ContainsKey("GpuMemory_Turbo"));
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    [Fact]
    public void SettingsBackup_ImportFromFile_DeletesShadowLegacyKeyOnSuccess()
    {
        var store = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["GpuMem_Turbo"] = 150,
            ["UiLanguage"] = "en"
        };

        var backupJson = """
            {
              "Product": "N-Helper",
              "SchemaVersion": 1,
              "Settings": {
                "GpuMemory_Turbo": { "Type": "int", "Value": "0" },
                "UiLanguage": { "Type": "string", "Value": "ru" }
              }
            }
            """;

        var tempPath = Path.Combine(Path.GetTempPath(), $"nhelper-v131-import-ok-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(tempPath, backupJson);
            var eventsRaised = false;

            var result = SettingsBackupManager.ImportFromFile(
                tempPath,
                readAll: () => new Dictionary<string, object?>(store, StringComparer.OrdinalIgnoreCase),
                trySave: (key, value) =>
                {
                    store[key] = value;
                    return true;
                },
                deleteKey: key => store.Remove(key),
                raiseEvents: () => eventsRaised = true);

            Assert.True(result.Ok);
            Assert.Equal(2, result.Count);
            Assert.True(eventsRaised);
            Assert.Equal(0, Assert.IsType<int>(store["GpuMemory_Turbo"]));
            Assert.Equal("ru", Assert.IsType<string>(store["UiLanguage"]));
            Assert.False(store.ContainsKey("GpuMem_Turbo"));
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    [Theory]
    [InlineData(0, false, false)]
    [InlineData(80, false, true)]
    [InlineData(0, true, true)]
    [InlineData(80, true, true)]
    public void GpuThermalTarget_ShouldReassert_TracksSavedOrOwnedState(
        int savedCelsius,
        bool hasOwnedTarget,
        bool expected)
    {
        Assert.Equal(expected, GpuThermalTarget.ShouldReassert(savedCelsius, hasOwnedTarget));
    }

    [Theory]
    [InlineData(0, false, false)]
    [InlineData(1800, false, true)]
    [InlineData(0, true, true)]
    [InlineData(1800, true, true)]
    public void GpuClockLimit_ShouldReassert_TracksSavedOrOwnedState(
        int savedMhz,
        bool hasOwnedCap,
        bool expected)
    {
        Assert.Equal(expected, GpuClockLimit.ShouldReassert(savedMhz, hasOwnedCap));
    }

    [Theory]
    [InlineData(0, 0, false, true, false)]
    [InlineData(0, 0, true, true, true)]
    [InlineData(50, 0, false, true, true)]
    [InlineData(0, 50, false, false, true)]
    [InlineData(0, 0, true, false, false)]
    public void FansPowerForm_ComputeDesiredClockManagementEnabled_RespectsCrashGuardAndSavedOffsets(
        int core,
        int mem,
        bool wasClockManagementEnabled,
        bool hasAnySavedOffsets,
        bool expected)
    {
        var actual = FansPowerForm.ComputeDesiredClockManagementEnabled(
            core,
            mem,
            wasClockManagementEnabled,
            hasAnySavedOffsets);

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void FansPowerForm_ExecuteGpuApply_ZeroOffsetsWithThermalAndCap_AppliesWithoutClockCallsOrCrashGuard()
    {
        Loc.SetCaptureOverride(Loc.English);
        try
        {
            var beforeDirty = CrashGuard.ActiveDirty;
            var trace = new List<string>();
            int setClocksCalls = 0;
            int clearCalls = 0;
            int? appliedThermal = null;
            (int? Cap, int Core)? appliedCap = null;

            var outcome = FansPowerForm.ExecuteGpuApply(
                core: 0,
                mem: 0,
                savedTemp: 80,
                cap: 1800,
                hadOwnedOffsets: false,
                hadPrevThermal: false,
                hadPrevCap: false,
                wantClockMgmtEnabled: false,
                saveClockManagement: enabled => trace.Add($"save:{enabled}"),
                trySetClocks: (_, _) =>
                {
                    setClocksCalls++;
                    return (true, null);
                },
                tryClearAppliedOffsets: () =>
                {
                    clearCalls++;
                    return (true, "cleared");
                },
                applyThermal: t =>
                {
                    appliedThermal = t;
                    trace.Add($"thermal:{t}");
                    return new GpuThermalTarget.Result(true, "Target set to 80 C.");
                },
                applyCap: (c, coreArg) =>
                {
                    appliedCap = (c, coreArg);
                    trace.Add($"cap:{c}");
                    return new GpuClockLimit.Result(true, "Capped at 1800 MHz.");
                });

            Assert.True(outcome.AllOk);
            Assert.Equal(0, setClocksCalls);
            Assert.Equal(0, clearCalls);
            Assert.Equal(80, appliedThermal);
            Assert.Equal((1800, 0), appliedCap);
            Assert.Contains("save:False", trace);
            Assert.Contains("Target set to 80 C.", outcome.Message);
            Assert.Contains("Capped at 1800 MHz.", outcome.Message);
            Assert.DoesNotContain("N-Helper manages GPU clocks", outcome.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(beforeDirty, CrashGuard.ActiveDirty);
            Assert.False((CrashGuard.ActiveDirty & ~beforeDirty).HasFlag(TuningDomains.GpuOc));
        }
        finally
        {
            Loc.SetCaptureOverride(null);
        }
    }

    [Fact]
    public void FansPowerForm_ExecuteGpuApply_PureStockWithoutOwnership_PerformsZeroHardwareCalls()
    {
        Loc.SetCaptureOverride(Loc.English);
        try
        {
            int hwCalls = 0;
            bool? savedMgmt = null;

            var outcome = FansPowerForm.ExecuteGpuApply(
                core: 0,
                mem: 0,
                savedTemp: 0,
                cap: 0,
                hadOwnedOffsets: false,
                hadPrevThermal: false,
                hadPrevCap: false,
                wantClockMgmtEnabled: false,
                saveClockManagement: enabled => savedMgmt = enabled,
                trySetClocks: (_, _) => { hwCalls++; return (true, null); },
                tryClearAppliedOffsets: () => { hwCalls++; return (true, ""); },
                applyThermal: _ => { hwCalls++; return new GpuThermalTarget.Result(true, ""); },
                applyCap: (_, _) => { hwCalls++; return new GpuClockLimit.Result(true, ""); });

            Assert.True(outcome.AllOk);
            Assert.Equal(0, hwCalls);
            Assert.False(savedMgmt);
            Assert.Equal(Loc.Get("NH_GpuStockSaved"), outcome.Message);
            Assert.NotEqual("NH_GpuStockSaved", outcome.Message);
        }
        finally
        {
            Loc.SetCaptureOverride(null);
        }
    }

    [Fact]
    public void FansPowerForm_ExecuteGpuApply_PartialFailure_PreservesSuccessAndAllErrors()
    {
        Loc.SetCaptureOverride(Loc.English);
        try
        {
            var outcome = FansPowerForm.ExecuteGpuApply(
                core: 0,
                mem: 0,
                savedTemp: 80,
                cap: 1800,
                hadOwnedOffsets: false,
                hadPrevThermal: false,
                hadPrevCap: false,
                wantClockMgmtEnabled: false,
                saveClockManagement: _ => { },
                trySetClocks: (_, _) => (true, null),
                tryClearAppliedOffsets: () => (true, ""),
                applyThermal: _ => new GpuThermalTarget.Result(true, "Thermal 80 OK."),
                applyCap: (_, _) => new GpuClockLimit.Result(false, "NVML refused cap."));

            Assert.False(outcome.AllOk);
            Assert.Contains("Thermal 80 OK.", outcome.Message);
            Assert.Contains("NVML refused cap.", outcome.Message);
        }
        finally
        {
            Loc.SetCaptureOverride(null);
        }
    }

    [Fact]
    public void FansPowerForm_ExecuteGpuApply_ZeroOffsetsWithOwnedOffsets_DefersManageGpuClocksFalseUntilAfterClearSucceeds()
    {
        Loc.SetCaptureOverride(Loc.English);
        try
        {
            var trace = new List<string>();

            var outcome = FansPowerForm.ExecuteGpuApply(
                core: 0,
                mem: 0,
                savedTemp: 0,
                cap: 0,
                hadOwnedOffsets: true,
                hadPrevThermal: false,
                hadPrevCap: false,
                wantClockMgmtEnabled: false,
                saveClockManagement: enabled => trace.Add($"save:{enabled}"),
                trySetClocks: (_, _) => (true, null),
                tryClearAppliedOffsets: () =>
                {
                    trace.Add("clear");
                    return (true, "Cleared 0/0.");
                },
                applyThermal: _ => new GpuThermalTarget.Result(true, ""),
                applyCap: (_, _) => new GpuClockLimit.Result(true, ""));

            Assert.True(outcome.AllOk);
            var clearIndex = trace.IndexOf("clear");
            var saveFalseIndex = trace.IndexOf("save:False");
            Assert.True(clearIndex >= 0, "Expected tryClearAppliedOffsets to be called.");
            Assert.True(saveFalseIndex > clearIndex, "Expected saveClockManagement(false) strictly AFTER tryClearAppliedOffsets.");
            Assert.DoesNotContain("save:True", trace);
        }
        finally
        {
            Loc.SetCaptureOverride(null);
        }
    }

    [Fact]
    public void FansPowerForm_ExecuteGpuApply_ZeroOffsetsClearFails_DoesNotClearManageGpuClocks()
    {
        Loc.SetCaptureOverride(Loc.English);
        try
        {
            var trace = new List<string>();

            var outcome = FansPowerForm.ExecuteGpuApply(
                core: 0,
                mem: 0,
                savedTemp: 0,
                cap: 0,
                hadOwnedOffsets: true,
                hadPrevThermal: false,
                hadPrevCap: false,
                wantClockMgmtEnabled: false,
                saveClockManagement: enabled => trace.Add($"save:{enabled}"),
                trySetClocks: (_, _) => (true, null),
                tryClearAppliedOffsets: () =>
                {
                    trace.Add("clear");
                    return (false, "GPU asleep.");
                },
                applyThermal: _ => new GpuThermalTarget.Result(true, ""),
                applyCap: (_, _) => new GpuClockLimit.Result(true, ""));

            Assert.False(outcome.AllOk);
            Assert.Contains("clear", trace);
            Assert.DoesNotContain("save:False", trace);
            Assert.Contains("GPU asleep.", outcome.Message);
        }
        finally
        {
            Loc.SetCaptureOverride(null);
        }
    }

    [Fact]
    public void FansPowerForm_ExecuteGpuReset_WithOwnedOffsets_DefersManageGpuClocksFalseUntilAfterClearSucceeds()
    {
        Loc.SetCaptureOverride(Loc.English);
        try
        {
            var trace = new List<string>();

            var outcome = FansPowerForm.ExecuteGpuReset(
                hadOwnedOffsets: true,
                hadPrevThermal: false,
                hadPrevCap: false,
                keepClockMgmtEnabled: false,
                saveClockManagement: enabled => trace.Add($"save:{enabled}"),
                tryClearAppliedOffsets: () =>
                {
                    trace.Add("clear");
                    return (true, "Offsets cleared.");
                },
                applyThermal: _ => new GpuThermalTarget.Result(true, ""),
                applyCap: (_, _) => new GpuClockLimit.Result(true, ""));

            Assert.True(outcome.AllOk);
            var clearIndex = trace.IndexOf("clear");
            var saveFalseIndex = trace.IndexOf("save:False");
            Assert.True(clearIndex >= 0);
            Assert.True(saveFalseIndex > clearIndex);
        }
        finally
        {
            Loc.SetCaptureOverride(null);
        }
    }

    [Fact]
    public void FansPowerForm_ExecuteGpuReset_WithOwnedOffsetsClearFails_DoesNotClearManageGpuClocks()
    {
        Loc.SetCaptureOverride(Loc.English);
        try
        {
            var trace = new List<string>();

            var outcome = FansPowerForm.ExecuteGpuReset(
                hadOwnedOffsets: true,
                hadPrevThermal: false,
                hadPrevCap: false,
                keepClockMgmtEnabled: false,
                saveClockManagement: enabled => trace.Add($"save:{enabled}"),
                tryClearAppliedOffsets: () =>
                {
                    trace.Add("clear");
                    return (false, "GPU asleep.");
                },
                applyThermal: _ => new GpuThermalTarget.Result(true, ""),
                applyCap: (_, _) => new GpuClockLimit.Result(true, ""));

            Assert.False(outcome.AllOk);
            Assert.Contains("clear", trace);
            Assert.DoesNotContain("save:False", trace);
            Assert.Contains("GPU asleep.", outcome.Message);
        }
        finally
        {
            Loc.SetCaptureOverride(null);
        }
    }

    [Fact]
    public void FansPowerForm_ExecuteGpuReset_WithoutOwnedOffsets_ResetsThermalAndCapCleanly()
    {
        Loc.SetCaptureOverride(Loc.English);
        try
        {
            int clearCalls = 0;
            int? thermalArg = -1;
            (int? Cap, int Core)? capArg = null;
            bool? savedMgmt = null;

            var outcome = FansPowerForm.ExecuteGpuReset(
                hadOwnedOffsets: false,
                hadPrevThermal: true,
                hadPrevCap: true,
                keepClockMgmtEnabled: false,
                saveClockManagement: enabled => savedMgmt = enabled,
                tryClearAppliedOffsets: () => { clearCalls++; return (false, "no record"); },
                applyThermal: t => { thermalArg = t; return new GpuThermalTarget.Result(true, "Default 87 C."); },
                applyCap: (c, core) => { capArg = (c, core); return new GpuClockLimit.Result(true, "No cap."); });

            Assert.True(outcome.AllOk);
            Assert.Equal(0, clearCalls);
            Assert.Null(thermalArg);
            Assert.Equal((null, 0), capArg);
            Assert.False(savedMgmt);
            Assert.Contains("Default 87 C.", outcome.Message);
            Assert.Contains("No cap.", outcome.Message);
        }
        finally
        {
            Loc.SetCaptureOverride(null);
        }
    }

    [Fact]
    public void FansPowerForm_ExecuteGpuReset_NoPriorOwnershipAtAll_PerformsZeroHardwareCalls()
    {
        Loc.SetCaptureOverride(Loc.English);
        try
        {
            int hwCalls = 0;
            bool? savedMgmt = null;

            var outcome = FansPowerForm.ExecuteGpuReset(
                hadOwnedOffsets: false,
                hadPrevThermal: false,
                hadPrevCap: false,
                keepClockMgmtEnabled: false,
                saveClockManagement: enabled => savedMgmt = enabled,
                tryClearAppliedOffsets: () => { hwCalls++; return (true, ""); },
                applyThermal: _ => { hwCalls++; return new GpuThermalTarget.Result(true, ""); },
                applyCap: (_, _) => { hwCalls++; return new GpuClockLimit.Result(true, ""); });

            Assert.True(outcome.AllOk);
            Assert.Equal(0, hwCalls);
            Assert.False(savedMgmt);
            Assert.Equal(Loc.Get("NH_GpuResetOk"), outcome.Message);
            Assert.NotEqual("NH_GpuResetOk", outcome.Message);
        }
        finally
        {
            Loc.SetCaptureOverride(null);
        }
    }

    [Theory]
    [InlineData("en")]
    [InlineData("ru")]
    public void GpuLocalizationAndClearNoRecord_AreLocalizedInBothLanguages(string lang)
    {
        Loc.SetCaptureOverride(lang);
        try
        {
            string[] keys =
            {
                "NH_GpuErrClockMgmtOff",
                "NH_GpuClearNoRecord",
                "NH_SmuCoUnsupportedFamily",
                "NH_SmuCoRejected",
                "NH_GpuStockSaved",
                "NH_GpuResetOk",
                "NH_GpuThermalSetOk",
                "NH_GpuCapSetOk",
                "NH_GpuCapNoCapValue"
            };

            foreach (var key in keys)
            {
                var value = Loc.Get(key);
                Assert.False(string.IsNullOrWhiteSpace(value), $"Empty localization for '{key}' in '{lang}'");
                Assert.NotEqual(key, value);
                Assert.DoesNotContain("N-Helper manages GPU clocks", value, StringComparison.OrdinalIgnoreCase);
            }

            var mismatch = Loc.Format("NH_GpuCapMismatch", Loc.Get("NH_GpuCapNoCapValue"));
            Assert.DoesNotContain("..", mismatch);

            bool cleared = NvidiaGpuManager.TryClearAppliedOffsetsCore(
                out var msg,
                getApplied: () => (false, 0, 0),
                getClocks: () => (true, 0, 0, null),
                clearClocks: () => (true, null),
                markClean: () => { });

            Assert.False(cleared);
            Assert.Equal(Loc.Get("NH_GpuClearNoRecord"), msg);
        }
        finally
        {
            Loc.SetCaptureOverride(null);
        }
    }

    [Fact]
    public async Task NvidiaGpuManager_EnsureClocksAppliedAsync_AppliesDeferredResetAfterD3Wake()
    {
        bool managingClocks = true;
        bool hasOwnedOffsets = true;
        bool gpuSleeping = true;
        int currentCore = 100;
        int currentMem = 200;
        int readCalls = 0;
        var writes = new List<(int Core, int Mem, string Source)>();
        int clearOwnedCalls = 0;

        var savedOffsets = new Dictionary<PowerProfile, (int Core, int Mem)>
        {
            [PowerProfile.Balanced] = (0, 0),
            [PowerProfile.Turbo] = (100, 200)
        };

        Task<GpuClockEnsureResult> RunWatchdog(PowerProfile profile) =>
            NvidiaGpuManager.EnsureClocksAppliedCoreAsync(
                profile,
                isClockManagementEnabled: () => managingClocks,
                hasOwnedOffsets: () => hasOwnedOffsets,
                savedCoreOffset: p => savedOffsets.TryGetValue(p, out var pair) ? pair.Core : 0,
                savedMemoryOffset: p => savedOffsets.TryGetValue(p, out var pair) ? pair.Mem : 0,
                clampOffsets: (c, m) => (Math.Clamp(c, 0, 300), Math.Clamp(m, 0, 1000)),
                isGpuSleeping: () => gpuSleeping,
                tryGetClocks: () =>
                {
                    readCalls++;
                    return (true, currentCore, currentMem, null);
                },
                trySetClocks: (c, m, src) =>
                {
                    writes.Add((c, m, src));
                    currentCore = c;
                    currentMem = m;
                    hasOwnedOffsets = c != 0 || m != 0;
                    return (true, null);
                },
                clearOwnedRecord: () =>
                {
                    clearOwnedCalls++;
                    hasOwnedOffsets = false;
                });

        // 1. User switched to Balanced / battery (target 0/0) while dGPU sleeps in D3 -> must NOT touch or wake GPU
        Assert.Equal(GpuClockEnsureResult.Skipped, await RunWatchdog(PowerProfile.Balanced));
        Assert.Equal(0, readCalls);
        Assert.Empty(writes);
        Assert.True(hasOwnedOffsets);

        // 2. dGPU wakes from D3 -> watchdog reads clocks and applies deferred stock 0/0 reset
        gpuSleeping = false;
        Assert.Equal(GpuClockEnsureResult.Applied, await RunWatchdog(PowerProfile.Balanced));
        Assert.Equal(1, readCalls);
        Assert.Equal(new[] { (0, 0, "watchdog") }, writes);
        Assert.False(hasOwnedOffsets);
        Assert.Equal(0, currentCore);
        Assert.Equal(0, currentMem);

        // 3. Subsequent tick while stock & no owned offsets -> skips GPU read/write completely
        Assert.Equal(GpuClockEnsureResult.NotNeeded, await RunWatchdog(PowerProfile.Balanced));
        Assert.Equal(1, readCalls);
        Assert.Single(writes);

        // 4. ManageGpuClocks disabled (0) while owned offsets remain from earlier AC session -> deferred 0/0 reset after D3 wake
        managingClocks = false;
        hasOwnedOffsets = true;
        currentCore = 100;
        currentMem = 200;
        gpuSleeping = true;

        Assert.Equal(GpuClockEnsureResult.Skipped, await RunWatchdog(PowerProfile.Turbo));
        Assert.Equal(1, readCalls);
        Assert.Single(writes);

        gpuSleeping = false;
        Assert.Equal(GpuClockEnsureResult.Applied, await RunWatchdog(PowerProfile.Turbo));
        Assert.Equal(2, readCalls);
        Assert.Equal((0, 0, "watchdog-reset"), writes[^1]);
        Assert.False(hasOwnedOffsets);

        // 5. If GPU already reset itself to 0/0 during D3, clear owned record without a redundant write
        hasOwnedOffsets = true;
        currentCore = 0;
        currentMem = 0;
        int writesBefore = writes.Count;
        Assert.Equal(GpuClockEnsureResult.Applied, await RunWatchdog(PowerProfile.Balanced));
        Assert.Equal(writesBefore, writes.Count);
        Assert.Equal(1, clearOwnedCalls);
        Assert.False(hasOwnedOffsets);

        // 6. TelemetryPoller 30-second D3-safe watchdog integration
        long nowMs = 10_000;
        bool pollerGpuSleeping = true;
        var pollerCalls = new List<PowerProfile>();
        var pollerHost = new FakeWatchdogTelemetryHost(PowerProfile.Balanced);
        using var cts = new CancellationTokenSource();
        using var poller = new TelemetryPoller(pollerHost, cts.Token)
        {
            SkipExternalProbesForTest = true,
            TickCountMsProviderForTest = () => nowMs,
            IsGpuSleepingOverrideForTest = () => pollerGpuSleeping,
            IsGpuClockWatchdogNeededOverrideForTest = () => true,
            EnsureGpuClocksOverrideForTest = p =>
            {
                pollerCalls.Add(p);
                return Task.FromResult(GpuClockEnsureResult.Applied);
            }
        };

        // While sleeping in D3 -> never invokes watchdog
        await poller.PollHardwareOnceAsync();
        Assert.Empty(pollerCalls);

        // Wakes from D3 -> invokes watchdog promptly
        pollerGpuSleeping = false;
        nowMs += 1_500;
        await poller.PollHardwareOnceAsync();
        Assert.Equal(new[] { PowerProfile.Balanced }, pollerCalls);

        // Within 30s interval -> throttled
        nowMs += TelemetryPoller.GpuClockWatchdogIntervalMs - 1;
        await poller.PollHardwareOnceAsync();
        Assert.Single(pollerCalls);

        // At >= 30s interval -> invokes watchdog again
        nowMs += 1;
        pollerHost.CurrentProfile = PowerProfile.Turbo;
        await poller.PollHardwareOnceAsync();
        Assert.Equal(new[] { PowerProfile.Balanced, PowerProfile.Turbo }, pollerCalls);
    }

    [Fact]
    public async Task TelemetryPoller_GpuClockWatchdog_SkipsWhenPowerGateBusy_AndReadsAuthoritativeProfile()
    {
        var switchEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSwitch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool blockBalancedSwitch = false;
        var watchdogCalls = new List<PowerProfile>();
        var watchdogResult = GpuClockEnsureResult.Applied;

        using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange)
        {
            SkipHostSideEffectsForTest = true,
            SetFansWithSettleOverrideForTest = (_, _, _) => Task.FromResult(true),
            SetPowerModeOverrideForTest = async profile =>
            {
                if (blockBalancedSwitch && profile == PowerProfile.Balanced)
                {
                    switchEntered.TrySetResult();
                    await releaseSwitch.Task.ConfigureAwait(false);
                }
            },
            EnsureGpuClocksOverrideForTest = profile =>
            {
                watchdogCalls.Add(profile);
                return Task.FromResult(watchdogResult);
            }
        };

        await engine.SetPowerModeAsync(PowerProfile.Turbo, showOsd: false, trigger: "test");
        Assert.Equal(PowerProfile.Turbo, engine.CurrentProfile);

        long nowMs = 10_000;
        using var cts = new CancellationTokenSource();
        using var poller = new TelemetryPoller(engine, cts.Token)
        {
            SkipExternalProbesForTest = true,
            UseHostGpuWatchdogForTest = true,
            TickCountMsProviderForTest = () => nowMs,
            IsGpuSleepingOverrideForTest = () => false,
            IsGpuClockWatchdogNeededOverrideForTest = () => true
        };

        // Hold _powerGate via an in-progress SetPowerModeAsync(Balanced) while switching from Turbo
        blockBalancedSwitch = true;
        var switchTask = engine.SetPowerModeAsync(PowerProfile.Balanced, showOsd: false, trigger: "test");
        await switchEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        try
        {
            // Direct TryRunGpuClockWatchdogAsync returns Skipped immediately without blocking or deadlocking
            var directTask = engine.TryRunGpuClockWatchdogAsync(cts.Token);
            Assert.Same(directTask, await Task.WhenAny(directTask, Task.Delay(250)));
            Assert.Equal(GpuClockEnsureResult.Skipped, await directTask);
            Assert.Empty(watchdogCalls);

            // TelemetryPoller tick skips while _powerGate is held and must NOT advance the 30s throttle timestamp
            await poller.PollHardwareOnceAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Empty(watchdogCalls);
        }
        finally
        {
            releaseSwitch.TrySetResult();
        }

        await switchTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(PowerProfile.Balanced, engine.CurrentProfile);

        // Next tick only 1.5s later runs IMMEDIATELY with authoritative Balanced (never stale Turbo)
        nowMs += 1_500;
        await poller.PollHardwareOnceAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new[] { PowerProfile.Balanced }, watchdogCalls);

        // Respects the 30s throttle once a watchdog run succeeded
        nowMs += TelemetryPoller.GpuClockWatchdogIntervalMs - 1;
        await poller.PollHardwareOnceAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(watchdogCalls);

        // If a due watchdog run returns Skipped (e.g. dGPU dipped back into D3), do not advance the 30s timestamp
        watchdogResult = GpuClockEnsureResult.Skipped;
        nowMs += 1;
        await poller.PollHardwareOnceAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new[] { PowerProfile.Balanced, PowerProfile.Balanced }, watchdogCalls);

        // Retries immediately on the next tick (+1.5s) and resumes throttling after returning Applied
        watchdogResult = GpuClockEnsureResult.Applied;
        nowMs += 1_500;
        await poller.PollHardwareOnceAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new[] { PowerProfile.Balanced, PowerProfile.Balanced, PowerProfile.Balanced }, watchdogCalls);

        nowMs += TelemetryPoller.GpuClockWatchdogIntervalMs - 1;
        await poller.PollHardwareOnceAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(3, watchdogCalls.Count);
    }

    [Fact]
    public async Task SetBatteryLimit80Async_RevertsStateAndRegistry_WhenEcRejectsWrite()
    {
        using var settingsScope = SettingsManager.UseInMemoryStoreForTest();
        using var engine = NHelperEngine.CreateUninitializedForTest(hasNvidiaGpu: false);
        engine.SetBatteryLimit80StateForTest(supported: true, enabled: false, hasSaved: false);

        int stateChangedCount = 0;
        engine.StateChanged += () => stateChangedCount++;

        // 1. EC rejects enabling 80% limit -> state reverts to false, registry untouched, StateChanged fired
        engine.SetChargeLimitOverrideForTest = _ => Task.FromResult(false);
        bool enableRejected = await engine.SetBatteryLimit80Async(true);

        Assert.False(enableRejected);
        Assert.False(engine.BatteryLimit80Enabled);
        Assert.False(engine.HasSavedBatteryLimit80ForTest);
        Assert.Equal(-1, SettingsManager.Get(NHelperEngine.BatteryLimit80Key, -1));
        Assert.Equal(1, stateChangedCount);

        // 2. EC accepts enabling 80% limit -> state and registry commit to 1
        engine.SetChargeLimitOverrideForTest = _ => Task.FromResult(true);
        bool enableAccepted = await engine.SetBatteryLimit80Async(true);

        Assert.True(enableAccepted);
        Assert.True(engine.BatteryLimit80Enabled);
        Assert.True(engine.HasSavedBatteryLimit80ForTest);
        Assert.Equal(1, SettingsManager.Get(NHelperEngine.BatteryLimit80Key, -1));
        Assert.Equal(2, stateChangedCount);

        // 3. EC rejects disabling 80% limit -> state stays true, registry stays 1, StateChanged fired
        engine.SetChargeLimitOverrideForTest = _ => Task.FromResult(false);
        bool disableRejected = await engine.SetBatteryLimit80Async(false);

        Assert.False(disableRejected);
        Assert.True(engine.BatteryLimit80Enabled);
        Assert.Equal(1, SettingsManager.Get(NHelperEngine.BatteryLimit80Key, -1));
        Assert.Equal(3, stateChangedCount);

        // 4. Initial probe syncs live EC Limit80Active when user has no saved preference yet,
        //    but preserves saved preference once saved.
        using var freshEngine = NHelperEngine.CreateUninitializedForTest(hasNvidiaGpu: false);
        SettingsManager.Delete(NHelperEngine.BatteryLimit80Key);
        freshEngine.LoadSavedPreferencesForTest();
        Assert.False(freshEngine.HasSavedBatteryLimit80ForTest);
        Assert.False(freshEngine.BatteryLimit80Enabled);

        await freshEngine.ProbeSecondaryInitialHardwareStateForTestAsync(
            new NHelperEngine.SecondaryHardwareProbeDeps(
                GetBatteryHealthControlStatus: () => new BatteryHealthStatus(
                    Limit80Supported: true,
                    Limit80Active: true,
                    CalibrationSupported: true,
                    CalibrationRunning: false,
                    Detail: "Ready",
                    ProbeSucceeded: true)));

        Assert.True(freshEngine.BatteryLimit80Supported);
        Assert.True(freshEngine.BatteryLimit80Enabled);
    }

    [Fact]
    public async Task CoolBoost_ResumeAndStartup_ReappliesSavedPreference()
    {
        using var settingsScope = SettingsManager.UseInMemoryStoreForTest();
        var applied = new List<bool>();
        bool coolBoostSupported = true;

        using var engine = NHelperEngine.CreateUninitializedForTest(hasNvidiaGpu: false);
        engine.SetPowerModeOverrideForTest = _ => Task.CompletedTask;
        engine.SetFansWithSettleOverrideForTest = (_, _, _) => Task.FromResult(true);
        engine.ClampModeOverrideForTest = (p, _) => p;
        engine.CoolBoostSupportedOverrideForTest = () => coolBoostSupported;
        engine.SetCoolBoostOverrideForTest = on =>
        {
            applied.Add(on);
            return true;
        };

        // 1. Saved preference = true -> Startup and Resume both apply true
        SettingsManager.Save(NHelperEngine.CoolBoostKey, 1);
        engine.LoadSavedPreferencesForTest();
        Assert.True(engine.HasSavedCoolBoostForTest);
        Assert.True(engine.CoolBoostEnabled);

        await engine.ApplyStartupHardwareForTestAsync();
        await engine.HandleResumeForTestAsync();
        Assert.Equal(new[] { true, true }, applied);

        // 2. Saved preference = false (_hasSavedCoolBoost == true) -> Startup and Resume both apply false
        applied.Clear();
        SettingsManager.Save(NHelperEngine.CoolBoostKey, 0);
        engine.LoadSavedPreferencesForTest();
        Assert.True(engine.HasSavedCoolBoostForTest);
        Assert.False(engine.CoolBoostEnabled);

        await engine.ApplyStartupHardwareForTestAsync();
        await engine.HandleResumeForTestAsync();
        Assert.Equal(new[] { false, false }, applied);

        // 3. When CoolBoostSupported becomes false dynamically on resume -> refreshes false and skips hardware write
        applied.Clear();
        coolBoostSupported = false;
        await engine.HandleResumeForTestAsync();
        Assert.False(engine.CoolBoostSupported);
        Assert.Empty(applied);
    }

    private sealed class FakeWatchdogTelemetryHost : ITelemetryHost
    {
        public FakeWatchdogTelemetryHost(PowerProfile initialProfile)
        {
            CurrentProfile = initialProfile;
            Telemetry = new NTelemetrySnapshot(
                CpuTempC: 50, CpuWatts: null, CpuClockMhz: null, CpuRpm: 2000,
                GpuTempC: 0, GpuRpm: 0, GpuSleepingD3: true, GpuWatts: null, GpuLoadPct: null, GpuClockMhz: null,
                IgpuLoadPct: null, BatteryPct: 80, IsAcPower: false, IsCharging: false, BatteryRateW: null,
                PawnState: PawnIoDriverState.NotInstalled, ActiveAppProfileName: null,
                CalibrationRunning: false, CalibrationStatusText: null);
        }

        public bool IsPreviewMode => false;
        public bool IsAmdCpu => false;
        public bool IsIntelCpu => false;
        public bool HasNvidiaGpu => true;
        public NvidiaGpuManager? GpuManager => null;
        public PowerProfile CurrentProfile { get; set; }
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
