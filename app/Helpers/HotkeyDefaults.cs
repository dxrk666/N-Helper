using System;
using System.Linq;
using NHelper.Managers;

namespace NHelper.Helpers;

/// <summary>
/// Seeds the bindings N-Helper ships with, exactly once.
/// </summary>
public static class HotkeyDefaults
{
    private const string RevisionKey = "HotkeyDefaultsRevision";
    private const int CurrentRevision = 4;

    internal const string DashboardKey = "Hotkey_Dashboard";
    internal const string NvidiaKey = "Hotkey_NvidiaApp";
    internal const string OverlayKey = "Hotkey_Overlay";
    internal const string MuteMicKey = "Hotkey_MuteMic";
    internal const string WinLockKey = "Hotkey_WinLock";
    internal const string CycleModeKey = "Hotkey_CycleMode";

    private const uint VkHome = 0x24;
    private const uint VkN = 0x4E;
    private const uint VkO = 0x4F;
    private const uint VkM = 0x4D;

    /// <summary>The shipped dashboard binding: Ctrl + Home.</summary>
    public static string DashboardHotkey => HotkeyBinding.Create(HotkeyBinding.ModControl, VkHome);

    /// <summary>Opening the vendor GPU app: Ctrl + Alt + N.</summary>
    public static string NvidiaHotkey =>
        HotkeyBinding.Create(HotkeyBinding.ModControl | HotkeyBinding.ModAlt, VkN);

    /// <summary>Toggling the non-injected telemetry OSD overlay: Ctrl + Alt + O.</summary>
    public static string OverlayHotkey =>
        HotkeyBinding.Create(HotkeyBinding.ModControl | HotkeyBinding.ModAlt, VkO);

    /// <summary>Muting all microphones globally: Ctrl + Alt + Shift + M.</summary>
    public static string MuteMicHotkey =>
        HotkeyBinding.Create(HotkeyBinding.ModControl | HotkeyBinding.ModAlt | HotkeyBinding.ModShift, VkM);

    /// <summary>
    /// Looks up the shipped default binding for a global hotkey registry key.
    /// Returns <see langword="false"/> and an empty string for keys that default to unbound.
    /// </summary>
    public static bool TryGetDefault(string? regKey, out string binding)
    {
        if (string.Equals(regKey, DashboardKey, StringComparison.OrdinalIgnoreCase))
        {
            binding = DashboardHotkey;
            return true;
        }

        if (string.Equals(regKey, OverlayKey, StringComparison.OrdinalIgnoreCase))
        {
            binding = OverlayHotkey;
            return true;
        }

        if (string.Equals(regKey, MuteMicKey, StringComparison.OrdinalIgnoreCase))
        {
            binding = MuteMicHotkey;
            return true;
        }

        if (string.Equals(regKey, NvidiaKey, StringComparison.OrdinalIgnoreCase))
        {
            binding = NvidiaHotkey;
            return true;
        }

        binding = string.Empty;
        return false;
    }

    /// <summary>
    /// Returns the shipped default binding string for <paramref name="regKey"/>, or <see langword="null"/>
    /// if the shortcut defaults to unbound.
    /// </summary>
    public static string? GetDefault(string? regKey) =>
        TryGetDefault(regKey, out var binding) ? binding : null;

    /// <summary>
    /// Restores <paramref name="regKey"/> to its shipped default binding (or unbound empty string
    /// for keys without a default) and persists it in the registry.
    /// </summary>
    public static string ResetToDefault(string regKey)
    {
        if (string.IsNullOrWhiteSpace(regKey))
            return string.Empty;

        if (TryGetDefault(regKey, out var def))
        {
            SettingsManager.Save(regKey, def);
            return def;
        }

        SettingsManager.Save(regKey, string.Empty);
        return string.Empty;
    }

    /// <summary>
    /// Explicitly clears <paramref name="regKey"/> by persisting an empty string so the hotkey is
    /// unregistered and future <see cref="EnsureSeeded"/> revision bumps will not silently restore it.
    /// </summary>
    public static void ClearBinding(string regKey)
    {
        if (string.IsNullOrWhiteSpace(regKey))
            return;

        SettingsManager.Save(regKey, string.Empty);
    }

    public static void EnsureSeeded()
    {
        if (SettingsManager.Get(RevisionKey, 0) >= CurrentRevision)
            return;

        var set = SettingsManager.GetValueNames().ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (!set.Contains(DashboardKey))
            SettingsManager.Save(DashboardKey, DashboardHotkey);

        if (!set.Contains(NvidiaKey))
            SettingsManager.Save(NvidiaKey, NvidiaHotkey);

        if (!set.Contains(OverlayKey))
            SettingsManager.Save(OverlayKey, OverlayHotkey);

        if (!set.Contains(MuteMicKey))
            SettingsManager.Save(MuteMicKey, MuteMicHotkey);

        SettingsManager.Save(RevisionKey, CurrentRevision);
    }
}
