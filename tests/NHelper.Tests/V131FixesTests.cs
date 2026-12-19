using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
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
}
