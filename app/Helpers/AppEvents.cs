using System;
using NHelper.Diagnostics;

namespace NHelper.Helpers;

/// <summary>
/// Single-process event bus replacing legacy multi-process Win32 named events.
/// Listeners in the main popup, secondary windows, and background engine react
/// immediately in-memory without OS handle leaks or polling races.
/// </summary>
public static class AppEvents
{
    public static event Action? HotkeysChanged;
    public static event Action? AppProfilesChanged;
    public static event Action? AppearanceChanged;
    public static event Action? LanguageChanged;
    public static event Action? PawnIoStateChanged;
    public static event Action? SettingsImported;
    public static event Action? AutoAntiCheatChanged;
    public static event Action? AcerServicesChanged;

    public static void RaiseHotkeysChanged() => SafeInvoke(HotkeysChanged, nameof(HotkeysChanged));
    public static void RaiseAppProfilesChanged() => SafeInvoke(AppProfilesChanged, nameof(AppProfilesChanged));
    public static void RaiseAppearanceChanged() => SafeInvoke(AppearanceChanged, nameof(AppearanceChanged));
    public static void RaiseLanguageChanged() => SafeInvoke(LanguageChanged, nameof(LanguageChanged));
    public static void RaisePawnIoStateChanged() => SafeInvoke(PawnIoStateChanged, nameof(PawnIoStateChanged));
    public static void RaiseSettingsImported() => SafeInvoke(SettingsImported, nameof(SettingsImported));
    public static void RaiseAutoAntiCheatChanged() => SafeInvoke(AutoAntiCheatChanged, nameof(AutoAntiCheatChanged));
    public static void RaiseAcerServicesChanged() => SafeInvoke(AcerServicesChanged, nameof(AcerServicesChanged));

    private static void SafeInvoke(Action? handler, string name)
    {
        if (handler is null) return;
        foreach (var single in handler.GetInvocationList())
        {
            try
            {
                ((Action)single).Invoke();
            }
            catch (Exception ex)
            {
                Logger.Warn($"AppEvents: subscriber failed for {name}.", ex);
            }
        }
    }
}
