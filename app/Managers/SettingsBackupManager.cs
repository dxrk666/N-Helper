using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using NHelper.Diagnostics;
using NHelper.Enums;
using NHelper.Helpers;
using NHelper.Localization;

namespace NHelper.Managers;

public readonly record struct SettingsBackupResult(bool Ok, int Count, string Message);

/// <summary>
/// Exports and imports all user-configured N-Helper settings (fan curves, app profiles,
/// AMD SMU limits, hotkeys, appearance, and toggles) as a single portable JSON file while
/// excluding transient runtime/crash-guard/window-position keys.
/// </summary>
public static class SettingsBackupManager
{
    public const int SchemaVersion = 1;

    private static readonly HashSet<string> ExcludedTransientKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        AppProfileStore.ActiveKey,
        AppProfileStore.RestoreKey,
        AppProfileStore.FanRestoreKey,
        AppProfileStore.AudioRestoreKey,
        "AppBoostRestoreMode",
        "AppCoolBoostRestore",
        CrashGuard.DirtyKey,
        CrashGuard.DirtyGpuOcKey,
        CrashGuard.DirtyAmdSmuKey,
        CrashGuard.DirtyAmdCoKey,
        CrashGuard.BootUtcKey,
        CrashGuard.TrippedKey,
        BatteryCalibrationManager.PrevChargeLimitKey,
        PawnIo.AntiCheatPausedKey,
        AutoAntiCheatManager.PausedByAutoKey,
        "SceneRequest",
        "ActiveScene",
        "SceneSavedAt",
        "GpuLastAppliedCore",
        "GpuLastAppliedMemory",
        "WhisperActive",
        "KbSyncPauseUntil",
        "KbSyncDiagnostic",
        "LastBlinkedMode",
        "KbAcSavedBrightness",
        "KbBrightnessLevels",
        "KbBrightnessReadBlind",
        "KbLogoAvailable",
        "KbTimeoutRefused",
        "LcdOverdriveRefused",
        "DtsAvailable",
        "DtsLastState",
        "WindowTop",
        "WindowLeft",
        "WindowHeight",
        "DesktopTop",
        "DesktopLeft",
        "DesktopWidth",
        "DesktopHeight",
        "DesktopMaximized",
        AcerBiosManager.AccessEnabledKey,
        AcerBiosManager.DangerousEnabledKey,
        NvidiaGpuManager.ManageGpuClocksKey,
        "ManageAmdSmu",
        AmdRyzenSmuManager.CoOffsetKey,
        AutoAntiCheatManager.ProcessesKey,
        "KbBootLogo",
        "KbBootLogoFile",
        "KbBootLogoSwitch",
        "CpuPowerCapConfigured",
        "CpuPowerCapWatts",
        "CpuPowerCapBurstWatts",
        "CpuPowerCapCeiling",
        "CpuPowerCapBurstCeiling"
    };

    private static readonly string[] ExcludedKeyPrefixes =
    {
        "CpuPowerBackup_",
        "CpuBoostBackup_",
        "CpuEppBackup_",
        "CpuPowerCap_",
        "CpuPowerCapMax_",
        "CrashGuard_",
        BatteryCalibrationManager.PowerBackupPrefix
    };

    private sealed class BackupDocument
    {
        public string? Product { get; set; }
        public int SchemaVersion { get; set; }
        public string ExportedUtc { get; set; } = "";
        public Dictionary<string, BackupEntry>? Settings { get; set; }
    }

    private sealed class BackupEntry
    {
        public string Type { get; set; } = "string";
        public string Value { get; set; } = "";
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public static bool IsExcludedKey(string key) =>
        string.IsNullOrWhiteSpace(key) ||
        ExcludedTransientKeys.Contains(key) ||
        ExcludedKeyPrefixes.Any(prefix => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    internal static bool TryMapLegacyGpuMemKey(string key, out string canonicalKey)
    {
        const string prefix = "GpuMem_";
        if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
            TryParseNamedPowerProfile(key.AsSpan(prefix.Length), out var profile))
        {
            canonicalKey = NvidiaGpuManager.MemoryOffsetKey(profile);
            return true;
        }

        canonicalKey = string.Empty;
        return false;
    }

    internal static bool TryMapCanonicalGpuMemoryKey(string key, out string legacyKey)
    {
        const string prefix = "GpuMemory_";
        if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
            TryParseNamedPowerProfile(key.AsSpan(prefix.Length), out var profile))
        {
            legacyKey = NvidiaGpuManager.LegacyMemoryOffsetKey(profile);
            return true;
        }

        legacyKey = string.Empty;
        return false;
    }

    private static bool TryParseNamedPowerProfile(ReadOnlySpan<char> suffix, out PowerProfile profile)
    {
        if (!suffix.IsEmpty &&
            Enum.TryParse(suffix, ignoreCase: true, out profile) &&
            Enum.IsDefined(profile) &&
            suffix.Equals(profile.ToString(), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        profile = default;
        return false;
    }

    private static bool TryConvertToInt(object? value, out int result)
    {
        switch (value)
        {
            case int i:
                result = i;
                return true;
            case long l when l is >= int.MinValue and <= int.MaxValue:
                result = (int)l;
                return true;
            default:
                result = 0;
                return false;
        }
    }

    internal static Dictionary<string, object> BuildNormalizedBackupEntries(IDictionary<string, object?> allValues)
    {
        var normalized = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        var legacyGpuMem = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);

        foreach (var kv in allValues.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (IsExcludedKey(kv.Key) || kv.Value is null) continue;

            if (TryMapLegacyGpuMemKey(kv.Key, out var canonicalKey))
            {
                legacyGpuMem[canonicalKey] = kv.Value;
                continue;
            }

            normalized[kv.Key] = kv.Value;
        }

        foreach (var kv in legacyGpuMem)
        {
            var canonicalKey = kv.Key;
            var legacyVal = kv.Value;

            if (TryConvertToInt(legacyVal, out var legacyInt))
            {
                int? canonicalInt = normalized.TryGetValue(canonicalKey, out var existingVal) &&
                                    TryConvertToInt(existingVal, out var parsedCanonical)
                    ? parsedCanonical
                    : null;

                if (canonicalInt is not null || !normalized.ContainsKey(canonicalKey))
                {
                    normalized[canonicalKey] = NvidiaGpuManager.ResolveMemoryOffsetValue(canonicalInt, legacyInt);
                }
            }
            else if (!normalized.ContainsKey(canonicalKey))
            {
                normalized[canonicalKey] = legacyVal;
            }
        }

        return normalized;
    }

    public static string SerializeBackup(IDictionary<string, object?> allValues) =>
        SerializeNormalizedBackup(BuildNormalizedBackupEntries(allValues));

    private static string SerializeNormalizedBackup(IDictionary<string, object> normalizedValues)
    {
        var doc = new BackupDocument
        {
            Product = AppIdentity.ProductName,
            SchemaVersion = SchemaVersion,
            ExportedUtc = DateTime.UtcNow.ToString("O"),
            Settings = new Dictionary<string, BackupEntry>(StringComparer.OrdinalIgnoreCase)
        };

        foreach (var kv in normalizedValues.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (kv.Value is int i)
                doc.Settings[kv.Key] = new BackupEntry { Type = "int", Value = i.ToString(CultureInfo.InvariantCulture) };
            else if (kv.Value is long l && l is >= int.MinValue and <= int.MaxValue)
                doc.Settings[kv.Key] = new BackupEntry { Type = "int", Value = ((int)l).ToString(CultureInfo.InvariantCulture) };
            else if (kv.Value is string s)
                doc.Settings[kv.Key] = new BackupEntry { Type = "string", Value = s };
            else
                doc.Settings[kv.Key] = new BackupEntry { Type = "string", Value = Convert.ToString(kv.Value, CultureInfo.InvariantCulture) ?? "" };
        }

        return JsonSerializer.Serialize(doc, JsonOptions);
    }

    public static Dictionary<string, object> DeserializeBackup(string json)
    {
        var doc = JsonSerializer.Deserialize<BackupDocument>(json, JsonOptions);
        if (doc is null ||
            !string.Equals(doc.Product, AppIdentity.ProductName, StringComparison.Ordinal) ||
            doc.Settings is null ||
            doc.SchemaVersion <= 0)
        {
            throw new InvalidDataException("Invalid N-Helper settings backup file.");
        }

        var result = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in doc.Settings)
        {
            if (IsExcludedKey(kv.Key)) continue;
            if (kv.Value is null)
                throw new InvalidDataException($"Invalid backup entry for '{kv.Key}'.");

            if (string.Equals(kv.Value.Type, "int", StringComparison.OrdinalIgnoreCase))
            {
                if (!int.TryParse(kv.Value.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var intVal))
                    throw new InvalidDataException($"Invalid integer value for '{kv.Key}'.");

                result[kv.Key] = intVal;
            }
            else if (string.Equals(kv.Value.Type, "string", StringComparison.OrdinalIgnoreCase))
            {
                result[kv.Key] = kv.Value.Value ?? "";
            }
            else
            {
                throw new InvalidDataException($"Unsupported backup entry type '{kv.Value.Type}' for '{kv.Key}'.");
            }
        }

        var legacyKeys = result.Keys
            .Where(k => TryMapLegacyGpuMemKey(k, out _))
            .ToList();

        foreach (var legacyKey in legacyKeys)
        {
            if (!TryMapLegacyGpuMemKey(legacyKey, out var canonicalKey))
                continue;

            if (result[legacyKey] is not int legacyInt)
                throw new InvalidDataException($"Invalid integer value for '{legacyKey}'.");

            int? canonicalInt = null;
            if (result.TryGetValue(canonicalKey, out var existingCanonical))
            {
                if (existingCanonical is not int c)
                    throw new InvalidDataException($"Invalid integer value for '{canonicalKey}'.");
                canonicalInt = c;
            }

            result[canonicalKey] = NvidiaGpuManager.ResolveMemoryOffsetValue(canonicalInt, legacyInt);
            result.Remove(legacyKey);
        }

        return result;
    }

    public static SettingsBackupResult ExportToFile(string path) =>
        ExportToFile(path, SettingsManager.GetAllValues);

    internal static SettingsBackupResult ExportToFile(
        string path,
        Func<Dictionary<string, object?>> readAll)
    {
        try
        {
            var values = readAll();
            var normalized = BuildNormalizedBackupEntries(values);
            var json = SerializeNormalizedBackup(normalized);
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(path, json);

            var exportedCount = normalized.Count;
            Logger.Info($"Settings backup: exported {exportedCount} keys to '{path}'.");
            return new SettingsBackupResult(true, exportedCount,
                Loc.IsRussian
                    ? $"Экспортировано параметров: {exportedCount}."
                    : $"Exported {exportedCount} settings.");
        }
        catch (Exception ex)
        {
            Logger.Warn("Settings backup: export failed.", ex);
            return new SettingsBackupResult(false, 0, ex.Message);
        }
    }

    public static SettingsBackupResult ImportFromFile(string path) =>
        ImportFromFile(
            path,
            SettingsManager.GetAllValues,
            SettingsManager.TrySave,
            SettingsManager.Delete,
            RaiseImportEvents);

    internal static SettingsBackupResult ImportFromFile(
        string path,
        Func<Dictionary<string, object?>> readAll,
        Func<string, object, bool> trySave,
        Action<string> deleteKey,
        Action raiseEvents)
    {
        try
        {
            var json = File.ReadAllText(path);
            var parsed = DeserializeBackup(json);
            if (parsed.Count == 0)
            {
                return new SettingsBackupResult(false, 0,
                    Loc.IsRussian ? "В файле нет настроек для импорта." : "Backup file contains no settings.");
            }

            var existingLookup = new Dictionary<string, object?>(readAll(), StringComparer.OrdinalIgnoreCase);
            var snapshot = new Dictionary<string, (bool Existed, object? Value)>(StringComparer.OrdinalIgnoreCase);
            var shadowDeletes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (var key in parsed.Keys)
            {
                if (existingLookup.TryGetValue(key, out var priorValue) && priorValue is not null)
                    snapshot[key] = (true, priorValue);
                else
                    snapshot[key] = (false, null);

                if (TryMapCanonicalGpuMemoryKey(key, out var legacyShadowKey) &&
                    existingLookup.TryGetValue(legacyShadowKey, out var legacyPriorValue) &&
                    legacyPriorValue is not null)
                {
                    snapshot[legacyShadowKey] = (true, legacyPriorValue);
                    shadowDeletes[key] = legacyShadowKey;
                }
            }

            var writtenKeys = new List<string>(parsed.Count);
            var rollbackKeys = new List<string>(parsed.Count + shadowDeletes.Count);
            try
            {
                foreach (var kv in parsed)
                {
                    if (!trySave(kv.Key, kv.Value))
                    {
                        RollbackBatch(rollbackKeys, snapshot, trySave, deleteKey);
                        Logger.Warn($"Settings backup: failed to save '{kv.Key}'; rolled back {writtenKeys.Count} keys.");
                        return new SettingsBackupResult(false, 0,
                            Loc.IsRussian
                                ? $"Ошибка импорта: не удалось сохранить '{kv.Key}'."
                                : $"Import failed: could not save '{kv.Key}'.");
                    }

                    writtenKeys.Add(kv.Key);
                    rollbackKeys.Add(kv.Key);

                    if (shadowDeletes.TryGetValue(kv.Key, out var legacyShadowKey))
                    {
                        deleteKey(legacyShadowKey);
                        rollbackKeys.Add(legacyShadowKey);
                    }
                }
            }
            catch
            {
                RollbackBatch(rollbackKeys, snapshot, trySave, deleteKey);
                throw;
            }

            if (writtenKeys.Count == 0)
            {
                return new SettingsBackupResult(false, 0,
                    Loc.IsRussian ? "В файле нет настроек для импорта." : "Backup file contains no settings.");
            }

            raiseEvents();

            Logger.Info($"Settings backup: imported {writtenKeys.Count} keys from '{path}'.");
            return new SettingsBackupResult(true, writtenKeys.Count,
                Loc.IsRussian
                    ? $"Импортировано параметров: {writtenKeys.Count}. Настройки применены."
                    : $"Imported {writtenKeys.Count} settings. Preferences updated.");
        }
        catch (Exception ex)
        {
            Logger.Warn("Settings backup: import failed.", ex);
            return new SettingsBackupResult(false, 0,
                Loc.IsRussian ? $"Ошибка импорта: {ex.Message}" : $"Import failed: {ex.Message}");
        }
    }

    private static void RollbackBatch(
        IReadOnlyList<string> writtenKeys,
        IReadOnlyDictionary<string, (bool Existed, object? Value)> snapshot,
        Func<string, object, bool> trySave,
        Action<string> deleteKey)
    {
        for (var i = writtenKeys.Count - 1; i >= 0; i--)
        {
            var key = writtenKeys[i];
            try
            {
                if (snapshot.TryGetValue(key, out var prior) && prior.Existed && prior.Value is not null)
                    trySave(key, prior.Value);
                else
                    deleteKey(key);
            }
            catch (Exception ex)
            {
                Logger.Warn($"Settings backup: rollback failed for '{key}'.", ex);
            }
        }
    }

    private static void RaiseImportEvents()
    {
        AppEvents.RaiseHotkeysChanged();
        AppEvents.RaiseAppProfilesChanged();
        AppEvents.RaiseAppearanceChanged();
        AppEvents.RaiseLanguageChanged();
        AppEvents.RaiseSettingsImported();
    }
}
