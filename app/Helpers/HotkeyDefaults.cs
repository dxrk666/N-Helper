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

    private const string DashboardKey = "Hotkey_Dashboard";
    private const string NvidiaKey = "Hotkey_NvidiaApp";
    private const string OverlayKey = "Hotkey_Overlay";
    private const string MuteMicKey = "Hotkey_MuteMic";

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
