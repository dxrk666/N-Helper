using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Management;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using NHelper.Diagnostics;
using NHelper.Localization;
using NHelper.Simulation;

namespace NHelper.Managers;

public enum BiosSettingKind
{
    Choice,
    Password
}

public enum BiosRisk
{
    Normal,
    Dangerous
}

public enum BiosChangeResult
{
    Done,
    RestartNeeded,
    NotAllowed,
    Unavailable,
    Unsupported,
    WrongPassword,
    Rejected,
    TooManyAttempts,
    Failed
}

public sealed record BiosSetting(
    string Name,
    BiosSettingKind Kind,
    string Current,
    IReadOnlyList<string> Options,
    BiosRisk Risk);

public sealed record BiosReadSnapshot(
    bool Available,
    IReadOnlyList<BiosSetting> Settings,
    string StatusMessage);

public sealed record BiosWriteOutcome(
    BiosChangeResult Result,
    string Message)
{
    public bool Succeeded => Result is BiosChangeResult.Done or BiosChangeResult.RestartNeeded;
}

/// <summary>
/// Driverless Acer BIOS settings interface over root\WMI (ListBIOSSettings + MethodForPowerShell),
/// enforcing server-side Safe/Dangerous guardrails and supervisor password support.
/// </summary>
public static partial class AcerBiosManager
{
    public const string ListClass = "ListBIOSSettings";
    public const string ListProperty = "CurrentSetting";
    public const string MethodClass = "MethodForPowerShell";
    public const string SetMethod = "SetBiosSetting";
    public const string LoadDefaultsMethod = "LoadBIOSDefault";
    public const string SupervisorPasswordName = "Set Supervisor Password";
    public const string UserPasswordName = "Set User Password";
    public const int MaxPlainTextLength = 128;

    public const string AccessEnabledKey = "BiosAccessEnabled";
    public const string DangerousEnabledKey = "BiosDangerousEnabled";

    private static readonly object Gate = new();
    private static bool? _accessOverrideForTest;
    private static bool? _dangerousOverrideForTest;

    internal static void SetAccessOverrideForTest(bool? accessEnabled, bool? dangerousEnabled)
    {
        _accessOverrideForTest = accessEnabled;
        _dangerousOverrideForTest = dangerousEnabled;
    }

    private static readonly HashSet<string> SafeSettings = new(StringComparer.OrdinalIgnoreCase)
    {
        "Intel VTX", "Intel VTD", "Trusted Execution Technology", "AMD-IOMMU", "AMD-SVM",
        "Above 4G decoding", "Re-Size BAR Support", "Active Efficient Cores", "GNA Device",
        "Dash Support", "KVM Feature", "AIMT-Support", "Wi-Fi", "WiGig", "Bluetooth", "WWAN",
        "Card Reader", "Wired LAN", "Audio", "Camera", "Fingerprint", "TBT Detection Gain",
        "Optical Drive", "Speader & Headphone", "Speaker & Headphone", "Microphone",
        "CNVi WLAN/BT", "Privacy Screen", "Network Boot", "Wake on LAN", "Lid Open Resume",
        "Wake on WLAN", "Power-off USB Charge", "Battery Threshold", "USB Boot", "TBT Wake",
        "Wake on USB while lid closed", "TBT Wake from S4 Support", "USB Wake from S4 Support",
        "Wake on LAN from Dock", SupervisorPasswordName, UserPasswordName, "Password on Boot",
        "F12 Boot Menu", "Function Key behavior", "D2D Recovery", "Keyboard backlight timeout",
        "Internal KB Numpad", "Fast Boot", "POST Animation & Sound", "Sound"
    };

    public static bool AccessEnabled
    {
        get => _accessOverrideForTest ?? (SettingsManager.Get(AccessEnabledKey, 0) == 1);
        set
        {
            if (_accessOverrideForTest.HasValue)
            {
                _accessOverrideForTest = value;
                if (!value) _dangerousOverrideForTest = false;
                return;
            }

            SettingsManager.Save(AccessEnabledKey, value ? 1 : 0);
            if (!value) SettingsManager.Save(DangerousEnabledKey, 0);
        }
    }

    public static bool DangerousEnabled
    {
        get => AccessEnabled && (_dangerousOverrideForTest ?? (SettingsManager.Get(DangerousEnabledKey, 0) == 1));
        set
        {
            if (_dangerousOverrideForTest.HasValue)
            {
                _dangerousOverrideForTest = value && AccessEnabled;
                return;
            }

            SettingsManager.Save(DangerousEnabledKey, value && AccessEnabled ? 1 : 0);
        }
    }

    public static bool Allows(BiosRisk risk) =>
        AccessEnabled && (risk == BiosRisk.Normal || DangerousEnabled);

    public static BiosRisk RiskOf(string name) =>
        SafeSettings.Contains(name) ? BiosRisk.Normal : BiosRisk.Dangerous;

    public static bool IsPassword(string name) =>
        name.Equals(SupervisorPasswordName, StringComparison.OrdinalIgnoreCase) ||
        name.Equals(UserPasswordName, StringComparison.OrdinalIgnoreCase);

    internal static bool IsSecretSettingName(string? name) =>
        !string.IsNullOrWhiteSpace(name) &&
        (IsPassword(name) ||
         (name.Contains("password", StringComparison.OrdinalIgnoreCase) &&
          !name.Equals("Password on Boot", StringComparison.OrdinalIgnoreCase)) ||
         name.Contains("passphrase", StringComparison.OrdinalIgnoreCase));

    internal static string SanitizeSecretText(string? text, params string?[] secrets)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        if (secrets is null || secrets.Length == 0) return text;

        var sanitized = text;
        foreach (var secret in secrets
                     .Where(s => !string.IsNullOrEmpty(s))
                     .Distinct(StringComparer.OrdinalIgnoreCase)
                     .OrderByDescending(s => s!.Length))
        {
            sanitized = sanitized.Replace(secret!, "<redacted>", StringComparison.OrdinalIgnoreCase);
        }

        return sanitized;
    }

    public static string GetDangerousSettingWarningTitle() => Loc.Get("NH_BiosDangerousWarningTitle");

    public static string FormatDangerousSettingWarning(string settingName, string newValue) =>
        string.Format(CultureInfo.CurrentCulture, Loc.Get("NH_BiosDangerousWarningBody"), settingName, newValue);

    public static string GetEnableDangerousWarning() => Loc.Get("NH_BiosEnableDangerousWarningBody");

    public static string GetLoadDefaultsWarningTitle() => Loc.Get("NH_BiosLoadDefaultsWarningTitle");

    public static string GetLoadDefaultsWarning() => Loc.Get("NH_BiosLoadDefaultsWarningBody");

    public static bool TryEnableDangerousWithConfirmation(Func<string, string, bool> confirmPrompt)
    {
        ArgumentNullException.ThrowIfNull(confirmPrompt);
        if (!AccessEnabled) return false;
        if (!confirmPrompt(GetDangerousSettingWarningTitle(), GetEnableDangerousWarning()))
            return false;

        DangerousEnabled = true;
        return DangerousEnabled;
    }

    public static bool IsPlainAscii(string text, bool allowEmpty = false) =>
        (allowEmpty || text.Length > 0) &&
        text.Length <= MaxPlainTextLength &&
        text.All(c => c is >= ' ' and <= '~');

    public static IReadOnlyList<BiosSetting> ParseList(IEnumerable<string> lines) =>
        lines.Select(ParseSetting).OfType<BiosSetting>().ToList();

    public static BiosSetting? ParseSetting(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        var match = SettingLineRegex().Match(line);
        if (!match.Success) return null;

        var name = match.Groups["name"].Value.Trim();
        var current = match.Groups["current"].Value.Trim();
        if (name.Length == 0) return null;

        if (IsPassword(name))
            return new BiosSetting(name, BiosSettingKind.Password, string.Empty, Array.Empty<string>(), RiskOf(name));

        var options = match.Groups["options"].Success
            ? match.Groups["options"].Value
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : Array.Empty<string>();

        return options.Length == 0
            ? null
            : new BiosSetting(name, BiosSettingKind.Choice, current, options, RiskOf(name));
    }

    public static BiosChangeResult ParseResultCode(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return BiosChangeResult.Failed;
        var match = StatusCodeRegex().Match(text);
        if (!match.Success) return BiosChangeResult.Failed;

        if (!int.TryParse(match.Groups["code"].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var code))
            return BiosChangeResult.Failed;

        return code switch
        {
            0 => BiosChangeResult.Done,
            8 => BiosChangeResult.RestartNeeded,
            1 => BiosChangeResult.Unsupported,
            2 => BiosChangeResult.WrongPassword,
            3 => BiosChangeResult.Rejected,
            7 => BiosChangeResult.TooManyAttempts,
            _ => BiosChangeResult.Failed
        };
    }

    public static Task<BiosReadSnapshot> ReadSettingsAsync() => Task.Run(ReadSettings);

    public static BiosReadSnapshot ReadSettings()
    {
        if (SimulationRuntime.IsActive)
            return new BiosReadSnapshot(false, Array.Empty<BiosSetting>(), "BIOS WMI access is disabled in simulation mode.");

        lock (Gate)
        {
            try
            {
                using var searcher = new ManagementObjectSearcher(@"root\wmi", $"SELECT {ListProperty} FROM {ListClass}");
                using var collection = searcher.Get();
                var rawLines = new List<string>();
                foreach (var obj in collection)
                {
                    using (obj)
                    {
                        var val = obj[ListProperty]?.ToString();
                        if (!string.IsNullOrWhiteSpace(val)) rawLines.Add(val);
                    }
                }

                var parsed = ParseList(rawLines);
                Logger.Info($"BIOS: read {parsed.Count} settings from {ListClass} ({rawLines.Count} raw rows).");

                if (parsed.Count == 0)
                {
                    return new BiosReadSnapshot(
                        Available: true,
                        Settings: Array.Empty<BiosSetting>(),
                        StatusMessage: Loc.IsRussian
                            ? "WMI-класс ListBIOSSettings присутствует, но прошивка вернула 0 редактируемых параметров."
                            : "WMI class ListBIOSSettings exists on this BIOS, but firmware returned 0 editable entries.");
                }

                return new BiosReadSnapshot(true, parsed,
                    Loc.IsRussian ? $"Доступно параметров BIOS: {parsed.Count}." : $"{parsed.Count} BIOS settings available.");
            }
            catch (ManagementException ex) when (ex.ErrorCode == ManagementStatus.InvalidClass)
            {
                Logger.Info("BIOS: ListBIOSSettings WMI class is not present on this laptop.");
                return new BiosReadSnapshot(false, Array.Empty<BiosSetting>(),
                    Loc.IsRussian
                        ? "Этот BIOS не предоставляет WMI-интерфейс ListBIOSSettings."
                        : "This BIOS does not expose ListBIOSSettings WMI interface.");
            }
            catch (Exception ex)
            {
                Logger.Warn("BIOS: failed reading ListBIOSSettings.", ex);
                return new BiosReadSnapshot(false, Array.Empty<BiosSetting>(), ex.Message);
            }
        }
    }

    public static Task<BiosWriteOutcome> SetSettingAsync(string name, string value, string password = "") =>
        Task.Run(() => SetSetting(name, value, password));

    public static BiosWriteOutcome SetSetting(string name, string value, string password = "")
    {
        if (SimulationRuntime.IsActive)
            return new BiosWriteOutcome(BiosChangeResult.NotAllowed, "BIOS WMI writes are disabled in simulation mode.");

        var risk = RiskOf(name);
        if (!Allows(risk))
            return new BiosWriteOutcome(BiosChangeResult.NotAllowed,
                risk == BiosRisk.Dangerous
                    ? (Loc.IsRussian
                        ? "Заблокировано: сначала включите редактирование BIOS и опасные параметры."
                        : "Blocked: enable both BIOS editing and Dangerous settings first.")
                    : (Loc.IsRussian
                        ? "Заблокировано: сначала включите редактирование BIOS."
                        : "Blocked: enable BIOS editing first."));

        if (!IsPlainAscii(name) || !IsPlainAscii(value) || !IsPlainAscii(password, allowEmpty: true))
            return new BiosWriteOutcome(BiosChangeResult.Rejected,
                Loc.IsRussian
                    ? "BIOS принимает только печатные символы ASCII."
                    : "Only printable ASCII characters are accepted by BIOS.");

        bool isSecret = IsSecretSettingName(name);
        lock (Gate)
        {
            try
            {
                using var instance = GetMethodInstance();
                if (instance is null)
                    return new BiosWriteOutcome(BiosChangeResult.Unavailable,
                        Loc.IsRussian
                            ? "WMI-объект MethodForPowerShell недоступен."
                            : "MethodForPowerShell WMI instance unavailable.");

                using var inParams = instance.GetMethodParameters(SetMethod);
                var payload = string.IsNullOrEmpty(password)
                    ? $"{name},{value}"
                    : $"{name},{value},{password}";

                // Acer MethodForPowerShell expects parameter "Data" (or first string parameter).
                var paramName = inParams.Properties.Cast<PropertyData>().FirstOrDefault()?.Name ?? "Data";
                inParams[paramName] = payload;

                using var outParams = instance.InvokeMethod(SetMethod, inParams, null);
                var rawOut = outParams?.Properties.Cast<PropertyData>()
                    .FirstOrDefault(p => p.Name.Equals("Return", StringComparison.OrdinalIgnoreCase))?.Value?.ToString()
                    ?? outParams?.Properties.Cast<PropertyData>().FirstOrDefault()?.Value?.ToString();

                var result = ParseResultCode(rawOut);
                var loggedValue = isSecret ? "<redacted>" : SanitizeSecretText(value, password);
                var safeRawOut = rawOut is null ? null : SanitizeSecretText(rawOut, password, isSecret ? value : null);
                Logger.Info($"BIOS: SetBiosSetting('{name}', '{loggedValue}') -> {result} (raw='{safeRawOut ?? "null"}').");
                return new BiosWriteOutcome(result, FormatResultMessage(result, safeRawOut));
            }
            catch (Exception ex)
            {
                var safeErr = SanitizeSecretText(ex.Message, password, isSecret ? value : null);
                Logger.Warn($"BIOS: SetBiosSetting('{name}') failed ({ex.GetType().Name}): {safeErr}");
                return new BiosWriteOutcome(BiosChangeResult.Failed, safeErr);
            }
        }
    }

    public static Task<BiosWriteOutcome> LoadDefaultsAsync(string password = "", bool bitlockerWarningConfirmed = false) =>
        Task.Run(() => LoadDefaults(password, bitlockerWarningConfirmed));

    public static Task<BiosWriteOutcome> LoadDefaultsWithConfirmationAsync(
        Func<string, string, bool> confirmPrompt,
        string password = "")
    {
        if (SimulationRuntime.IsActive)
            return Task.FromResult(new BiosWriteOutcome(BiosChangeResult.NotAllowed, "BIOS WMI writes are disabled in simulation mode."));

        ArgumentNullException.ThrowIfNull(confirmPrompt);
        if (!Allows(BiosRisk.Dangerous))
            return Task.FromResult(new BiosWriteOutcome(BiosChangeResult.NotAllowed,
                Loc.IsRussian
                    ? "Заблокировано: сброс BIOS требует включённых опасных параметров."
                    : "Blocked: loading BIOS defaults requires Dangerous BIOS settings enabled."));

        if (!confirmPrompt(GetLoadDefaultsWarningTitle(), GetLoadDefaultsWarning()))
            return Task.FromResult(new BiosWriteOutcome(
                BiosChangeResult.NotAllowed,
                Loc.Get("NH_BiosLoadDefaultsConfirmRequired")));

        return LoadDefaultsAsync(password, bitlockerWarningConfirmed: true);
    }

    public static BiosWriteOutcome LoadDefaults(string password = "", bool bitlockerWarningConfirmed = false)
    {
        if (SimulationRuntime.IsActive)
            return new BiosWriteOutcome(BiosChangeResult.NotAllowed, "BIOS WMI writes are disabled in simulation mode.");

        if (!Allows(BiosRisk.Dangerous))
            return new BiosWriteOutcome(BiosChangeResult.NotAllowed,
                Loc.IsRussian
                    ? "Заблокировано: сброс BIOS требует включённых опасных параметров."
                    : "Blocked: loading BIOS defaults requires Dangerous BIOS settings enabled.");

        if (!bitlockerWarningConfirmed)
            return new BiosWriteOutcome(BiosChangeResult.NotAllowed, Loc.Get("NH_BiosLoadDefaultsConfirmRequired"));

        if (!IsPlainAscii(password, allowEmpty: true))
            return new BiosWriteOutcome(BiosChangeResult.Rejected,
                Loc.IsRussian ? "Пароль должен состоять из символов ASCII." : "Password must be plain ASCII.");

        lock (Gate)
        {
            try
            {
                using var instance = GetMethodInstance();
                if (instance is null)
                    return new BiosWriteOutcome(BiosChangeResult.Unavailable,
                        Loc.IsRussian
                            ? "WMI-объект MethodForPowerShell недоступен."
                            : "MethodForPowerShell WMI instance unavailable.");

                using var inParams = instance.GetMethodParameters(LoadDefaultsMethod);
                var paramName = inParams.Properties.Cast<PropertyData>().FirstOrDefault()?.Name;
                if (!string.IsNullOrEmpty(paramName))
                    inParams[paramName] = password;

                using var outParams = instance.InvokeMethod(LoadDefaultsMethod, inParams, null);
                var rawOut = outParams?.Properties.Cast<PropertyData>()
                    .FirstOrDefault(p => p.Name.Equals("Return", StringComparison.OrdinalIgnoreCase))?.Value?.ToString()
                    ?? outParams?.Properties.Cast<PropertyData>().FirstOrDefault()?.Value?.ToString();

                var result = ParseResultCode(rawOut);
                var safeRawOut = rawOut is null ? null : SanitizeSecretText(rawOut, password);
                Logger.Info($"BIOS: LoadBIOSDefault -> {result} (raw='{safeRawOut ?? "null"}').");
                return new BiosWriteOutcome(result, FormatResultMessage(result, safeRawOut));
            }
            catch (Exception ex)
            {
                var safeErr = SanitizeSecretText(ex.Message, password);
                Logger.Warn($"BIOS: LoadBIOSDefault failed ({ex.GetType().Name}): {safeErr}");
                return new BiosWriteOutcome(BiosChangeResult.Failed, safeErr);
            }
        }
    }

    private static ManagementObject? GetMethodInstance()
    {
        using var searcher = new ManagementObjectSearcher(@"root\wmi", $"SELECT * FROM {MethodClass}");
        using var results = searcher.Get();
        foreach (ManagementObject obj in results)
            return obj;
        return null;
    }

    private static string FormatResultMessage(BiosChangeResult result, string? raw) => result switch
    {
        BiosChangeResult.Done => Loc.IsRussian ? "Применено." : "Applied.",
        BiosChangeResult.RestartNeeded => Loc.IsRussian
            ? "Сохранено в BIOS. Требуется перезагрузка для вступления в силу."
            : "Stored in BIOS. Restart required to take effect.",
        BiosChangeResult.WrongPassword => Loc.IsRussian
            ? "Неверный пароль администратора BIOS."
            : "Wrong BIOS supervisor password.",
        BiosChangeResult.TooManyAttempts => Loc.IsRussian
            ? "Слишком много неверных попыток ввода пароля; перезагрузите ноутбук для разблокировки."
            : "Too many wrong password attempts; restart to unlock.",
        BiosChangeResult.Unsupported => Loc.IsRussian
            ? "Прошивка сообщила, что это действие не поддерживается."
            : "Firmware reported this action as unsupported.",
        BiosChangeResult.Rejected => Loc.IsRussian
            ? $"BIOS отклонил параметр ({raw ?? "0x03"})."
            : $"BIOS rejected the parameter ({raw ?? "0x03"}).",
        _ => Loc.IsRussian
            ? $"BIOS вернул ошибку ({raw ?? "unknown"})."
            : $"BIOS returned error ({raw ?? "unknown"})."
    };

    [GeneratedRegex(@"^(?<name>.+?),\s*(?<current>[^\[\]]*?)\s*(?:\[(?<options>[^\]]*)\])?\s*$")]
    private static partial Regex SettingLineRegex();

    [GeneratedRegex(@"^\s*0x(?<code>[0-9A-Fa-f]{1,2})(?![0-9A-Fa-f])")]
    private static partial Regex StatusCodeRegex();
}
