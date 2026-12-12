using System;
using System.Collections.Generic;
using System.Linq;

namespace NHelper.Managers;

/// <summary>
/// Configuration and matching logic for Automatic Anti-Cheat Mode:
/// watches for configured kernel anti-cheat / competitive game processes and tells the tray
/// to unload PawnIO.sys while any of them are running, then resume PawnIO once they exit.
/// </summary>
public static class AutoAntiCheatManager
{
    public const string EnabledKey = "AutoAntiCheatEnabled";
    public const string ProcessesKey = "AutoAntiCheatProcesses";
    public const string PausedByAutoKey = "AutoAntiCheatPausedByAuto";
    public const string DefaultProcesses = "faceitclient, faceitservice, vgc, vgtray, VALORANT-Win64-Shipping";

    public static bool IsEnabled
    {
        get => SettingsManager.Get(EnabledKey, 0) == 1;
        set => SettingsManager.Save(EnabledKey, value ? 1 : 0);
    }

    public static string ProcessList
    {
        get
        {
            var raw = SettingsManager.Get(ProcessesKey, "");
            return string.IsNullOrWhiteSpace(raw) ? DefaultProcesses : raw;
        }
        set => SettingsManager.Save(ProcessesKey, string.IsNullOrWhiteSpace(value) ? DefaultProcesses : value.Trim());
    }

    /// <summary>Parses a comma/semicolon/newline separated process list, stripping .exe extensions.</summary>
    public static IReadOnlyList<string> ParseProcessList(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return Array.Empty<string>();

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        foreach (var part in raw.Split(new[] { ',', ';', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var clean = part.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? part[..^4].Trim()
                : part.Trim();
            if (clean.Length > 0 && seen.Add(clean))
                result.Add(clean);
        }

        return result;
    }

    /// <summary>Returns the first matching process name currently running, or null if none match.</summary>
    public static string? FindActiveProcess(IEnumerable<string> runningProcessNames, string? configuredList)
    {
        var targets = ParseProcessList(configuredList);
        if (targets.Count == 0) return null;

        var running = runningProcessNames is HashSet<string> hs &&
                      ReferenceEquals(hs.Comparer, StringComparer.OrdinalIgnoreCase)
            ? hs
            : new HashSet<string>(runningProcessNames, StringComparer.OrdinalIgnoreCase);

        foreach (var target in targets)
        {
            if (running.Contains(target))
                return target;
        }

        return null;
    }
}
