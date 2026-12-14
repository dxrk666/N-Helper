using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using NHelper.Diagnostics;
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
        "DesktopMaximized"
    };

    private static readonly string[] ExcludedKeyPrefixes =
    {
        "CpuPowerBackup_",
        "CpuBoostBackup_",
        "CpuEppBackup_",
        "CpuPowerCapMax_",
        "CrashGuard_"
    };

    private sealed class BackupDocument
    {
        public string Product { get; set; } = AppIdentity.ProductName;
        public int SchemaVersion { get; set; } = SettingsBackupManager.SchemaVersion;
        public string ExportedUtc { get; set; } = DateTime.UtcNow.ToString("O");
        public Dictionary<string, BackupEntry> Settings { get; set; } = new(StringComparer.OrdinalIgnoreCase);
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

    public static string SerializeBackup(IDictionary<string, object?> allValues)
    {
        var doc = new BackupDocument
        {
            Product = AppIdentity.ProductName,
            SchemaVersion = SchemaVersion,
            ExportedUtc = DateTime.UtcNow.ToString("O")
        };

        foreach (var kv in allValues.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (IsExcludedKey(kv.Key) || kv.Value is null) continue;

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
        if (doc is null || doc.Settings is null || doc.SchemaVersion <= 0)
            throw new InvalidDataException("Invalid N-Helper settings backup file.");

        var result = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in doc.Settings)
        {
            if (IsExcludedKey(kv.Key) || kv.Value is null) continue;

            if (string.Equals(kv.Value.Type, "int", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(kv.Value.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var intVal))
            {
                result[kv.Key] = intVal;
            }
            else
            {
                result[kv.Key] = kv.Value.Value ?? "";
            }
        }

        return result;
    }

    public static SettingsBackupResult ExportToFile(string path)
    {
        try
        {
            var values = SettingsManager.GetAllValues();
            var json = SerializeBackup(values);
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(path, json);

            var exportedCount = values.Keys.Count(k => !IsExcludedKey(k));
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

    public static SettingsBackupResult ImportFromFile(string path)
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

            var applied = 0;
            foreach (var kv in parsed)
            {
                if (SettingsManager.TrySave(kv.Key, kv.Value))
                    applied++;
            }

            AppEvents.RaiseHotkeysChanged();
            AppEvents.RaiseAppProfilesChanged();
            AppEvents.RaiseAppearanceChanged();
            AppEvents.RaiseLanguageChanged();
            AppEvents.RaiseSettingsImported();

            Logger.Info($"Settings backup: imported {applied} keys from '{path}'.");
            return new SettingsBackupResult(true, applied,
                Loc.IsRussian
                    ? $"Импортировано параметров: {applied}. Настройки применены."
                    : $"Imported {applied} settings. Preferences updated.");
        }
        catch (Exception ex)
        {
            Logger.Warn("Settings backup: import failed.", ex);
            return new SettingsBackupResult(false, 0,
                Loc.IsRussian ? $"Ошибка импорта: {ex.Message}" : $"Import failed: {ex.Message}");
        }
    }
}
