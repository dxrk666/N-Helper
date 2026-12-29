using System;
using System.Collections.Generic;
using System.Linq;
using System.Management;
using NHelper.Diagnostics;
using NHelper.Enums;
using NHelper.Managers.Acer;

namespace NHelper.Managers;

/// <summary>Where the operating mode is read and set on this machine.</summary>
internal enum PowerModeChannel
{
    /// <summary>The firmware offers no channel N-Helper can use.</summary>
    None,

    /// <summary>The embedded controller's HID interface (2024+ models).</summary>
    EcHid,

    /// <summary>The Acer gaming WMI register, misc setting 0x0B.</summary>
    Wmi,

    /// <summary>
    /// <c>APGeAction</c> function 7, where it is the mode (NL16-71G, PHN16-73). Detected and
    /// reported, but not written: no such machine has been measured, and an unverified firmware
    /// write is worse than a clear "not supported".
    /// </summary>
    ActionFunction7,

    /// <summary>
    /// Standard Windows Power Plans (Power Saver / Balanced / High Performance, with Windows 11
    /// Modern Standby Power Overlay fallback) for legacy Nitro 5/7 models (2018-2021, NitroSense 3.1)
    /// whose BIOS does not implement WMI operating mode 0x0A/0x0B.
    /// </summary>
    WindowsPowerPlan
}

/// <summary>What <c>APGeAction</c> function 7 is on this firmware, from its own answer.</summary>
internal enum AcerActionFunction
{
    Unknown,
    CoolBoost,
    OperatingMode
}

/// <summary>The Acer gaming WMI surface as this firmware presents it.</summary>
internal sealed record AcerWmiSurface(
    bool GamingClassPresent,
    bool ActionClassPresent,
    IReadOnlyList<string> GamingMethods,
    IReadOnlyList<PowerProfile> SupportedProfiles,
    AcerActionFunction ActionFunction,
    bool ProbeInconclusive = false)
{
    public static AcerWmiSurface Empty { get; } = new(
        false, false, Array.Empty<string>(), Array.Empty<PowerProfile>(), AcerActionFunction.Unknown, ProbeInconclusive: false);
}

/// <summary>Dynamic AC / Battery Boost status probed over WMI (<c>APGeAction(0x0A)</c> &amp; <c>GetGamingSysInfo(0x02)</c>).</summary>
internal sealed record AcerWmiPowerLimits(
    byte? AcStatusByte,
    bool? AcSufficient,
    bool? BatteryBoostReady,
    bool TwoAcSupport,
    bool PdSupport)
{
    public static AcerWmiPowerLimits Empty { get; } = new(null, null, null, false, false);
}

/// <summary>Result of a lightweight dynamic power-limit refresh without re-running full hardware discovery.</summary>
internal readonly record struct DynamicPowerLimitsRefreshResult(
    AcerCapabilities Previous,
    AcerCapabilities Current,
    bool PowerLimitChanged);

/// <summary>
/// Everything N-Helper knows about this machine's Acer interfaces, probed once and cached.
///
/// The point is that no model is special-cased in code: the channel is chosen from what the
/// hardware answers, and a model that is not in any table still works as long as it follows the
/// protocol. <see cref="AcerModelProfile"/> exists only for firmware that answers wrongly.
/// </summary>
internal sealed record AcerCapabilities(
    string? Manufacturer,
    string? Model,
    string? BiosVersion,
    AcerSmbios Smbios,
    AcerWmiSurface Wmi,
    EcHidInfo? EcHid,
    AcerModelProfile Profile,
    string? SystemFamily = null,
    AcerWmiPowerLimits? WmiPowerLimits = null)
{
    internal static readonly IReadOnlyList<PowerProfile> WindowsPowerPlanProfiles =
        new[] { PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Performance };

    public PowerModeChannel PowerModeChannel => ResolvePowerModeChannel(EcHid, Wmi);

    internal static PowerModeChannel ResolvePowerModeChannel(EcHidInfo? ecHid, AcerWmiSurface wmi) =>
        ecHid is { Modes.Count: > 0 } ? PowerModeChannel.EcHid
        : wmi.SupportedProfiles.Count > 0 ? PowerModeChannel.Wmi
        : wmi.ActionFunction == AcerActionFunction.OperatingMode ? PowerModeChannel.ActionFunction7
        : !wmi.ProbeInconclusive && (wmi.GamingClassPresent || (wmi.ActionClassPresent && wmi.ActionFunction == AcerActionFunction.CoolBoost))
            ? PowerModeChannel.WindowsPowerPlan
        : PowerModeChannel.None;

    /// <summary>True when N-Helper can actually change the operating mode here.</summary>
    public bool CanSetPowerMode =>
        PowerModeChannel is PowerModeChannel.EcHid or PowerModeChannel.Wmi or PowerModeChannel.WindowsPowerPlan;

    /// <summary>
    /// Whether the channel N-Helper would use can select Turbo. This is what the UI shows, so it
    /// has to agree with what <see cref="AcerWmiManager.SetPowerModeAsync"/> will do — the WMI
    /// mask alone disagreed on models whose controller lists the mode but whose register does not.
    /// </summary>
    public bool SupportsTurbo => PowerModeChannel switch
    {
        PowerModeChannel.EcHid => EcHid is { } hid && hid.Modes.Contains(PowerProfile.Turbo),
        PowerModeChannel.Wmi => Wmi.SupportedProfiles.Contains(PowerProfile.Turbo),
        _ => false
    };

    /// <summary>
    /// Whether the channel can select Eco. Eco is the fifth mode on Acer's five-mode controllers
    /// (capability 5) and bit 6 in the WMI supported-profiles mask.
    /// </summary>
    public bool SupportsEco => PowerModeChannel switch
    {
        PowerModeChannel.EcHid => EcHid is { } hid && hid.Modes.Contains(PowerProfile.Eco),
        PowerModeChannel.Wmi => Wmi.SupportedProfiles.Contains(PowerProfile.Eco),
        _ => false
    };

    /// <summary>
    /// A Predator with the EC HID interface and its per-mode GPU overclock profiles: Acer hands its
    /// modes to Quick Access, whose battery rule is Quiet/Balanced only. Nitro models keep the
    /// NitroSense rules even where the controller answers the same statuses.
    /// </summary>
    public bool IsPredator =>
        Model?.Contains("Predator", StringComparison.OrdinalIgnoreCase) == true ||
        SystemFamily?.Contains("Predator", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>
    /// 2024+ Predators whose EC HID sets the mode and carries per-mode GPU overclock profiles.
    /// Governs Predator battery rules (Quiet/Balanced only, without Eco).
    /// </summary>
    public bool EmbeddedControllerRules =>
        IsPredator && PowerModeChannel == PowerModeChannel.EcHid &&
        EcHid is { Modes.Count: > 0, OverclockProfiles: > 0 };

    /// <summary>
    /// Whether firmware currently restricts AC power modes to Quiet and Balanced (weak USB-C PD
    /// adapter, EC mode limit, or Battery Boost below threshold).
    /// </summary>
    public bool IsPowerLimitedOnAc
    {
        get
        {
            if (PowerModeChannel == PowerModeChannel.EcHid)
            {
                return EcHid is { Modes.Count: > 0, OverclockProfiles: > 0 } ec &&
                    (ec.ModeLimit is > 0 ||
                     ec.BatteryBoost is 0 ||
                     (ec.Adapter is { } adapter && (adapter & 1) == 0 && ec.UsbCAdapter is { } usbC && usbC != 1));
            }

            if (PowerModeChannel == PowerModeChannel.Wmi && WmiPowerLimits is { } wmiLimits)
            {
                // Soft-gate on APGeAction(0x0A) only when TwoAcSupport is confirmed and statusByte
                // explicitly reports secondary/weak AC (bit 0 = 1, primary full-wattage bit 1 = 0).
                bool weakSecondaryAc = wmiLimits.TwoAcSupport &&
                    wmiLimits.AcStatusByte is { } acByte &&
                    (acByte & 0x03) == 0x01;

                // BatteryBoostReady is only populated when the BIOS is confirmed to implement
                // GetGamingSysInfo(0x02), so legacy BIOSes returning 0/error never lock out modes.
                bool batteryBoostBlocked = wmiLimits.BatteryBoostReady == false;
                return weakSecondaryAc || batteryBoostBlocked;
            }

            return false;
        }
    }

    /// <summary>The supported modes the current power source allows, mirroring Acer's rules.</summary>
    public IReadOnlyList<PowerProfile> AllowedModes(bool isOnline)
    {
        IReadOnlyList<PowerProfile> supported = PowerModeChannel switch
        {
            PowerModeChannel.EcHid => EcHid?.Modes ?? Array.Empty<PowerProfile>(),
            PowerModeChannel.Wmi => Wmi.SupportedProfiles,
            PowerModeChannel.WindowsPowerPlan => WindowsPowerPlanProfiles,
            _ => Array.Empty<PowerProfile>()
        };

        if (!isOnline)
        {
            if (PowerModeChannel == PowerModeChannel.WindowsPowerPlan)
                return supported;

            return EmbeddedControllerRules
                ? supported.Where(p => p is PowerProfile.Quiet or PowerProfile.Balanced).ToArray()
                : supported.Where(p => p is PowerProfile.Eco or PowerProfile.Quiet or PowerProfile.Balanced).ToArray();
        }

        // NitroSense's own UI says Eco is battery-only ("Can be used when running on battery only"),
        // so it is not offered on AC even where the firmware lists it.
        var ac = supported.Where(p => p != PowerProfile.Eco).ToArray();
        return IsPowerLimitedOnAc
            ? ac.Where(p => p is PowerProfile.Quiet or PowerProfile.Balanced).ToArray()
            : ac;
    }

    public string Describe() =>
        $"model {Model ?? "unknown"}{(string.IsNullOrWhiteSpace(SystemFamily) ? "" : $" [{SystemFamily}]")} ({BiosVersion ?? "unknown BIOS"}); " +
        $"channel {PowerModeChannel}; " +
        $"ec hid {(EcHid is null ? "absent" : $"{EcHid.Version ?? "?"} modes [{string.Join(", ", EcHid.Modes)}]")}; " +
        (EcHid is { } ec
            ? $"ec power boost {ec.BatteryBoost?.ToString() ?? "?"} adapter {ec.Adapter?.ToString() ?? "?"} " +
              $"oc {ec.OverclockProfiles?.ToString() ?? "?"} limit {ec.ModeLimit?.ToString() ?? "?"} " +
              $"usbC {ec.UsbCAdapter?.ToString() ?? "?"}; "
            : "") +
        $"wmi modes [{string.Join(", ", Wmi.SupportedProfiles)}]; " +
        (WmiPowerLimits is { } wl && (wl.AcStatusByte.HasValue || wl.BatteryBoostReady.HasValue || wl.TwoAcSupport || wl.PdSupport)
            ? $"wmi power acByte {(wl.AcStatusByte is { } b ? $"0x{b:X2}" : "?")} " +
              $"acOk {(wl.AcSufficient is { } ok ? (ok ? "yes" : "no") : "?")} " +
              $"boost {(wl.BatteryBoostReady is { } bb ? (bb ? "yes" : "no") : "?")} " +
              $"twoAc {(wl.TwoAcSupport ? "yes" : "no")} pd {(wl.PdSupport ? "yes" : "no")}; "
            : "") +
        $"apge action {Wmi.ActionFunction}; " +
        Smbios.Describe();
}

/// <summary>
/// Probes <see cref="AcerCapabilities"/> once and hands out the cached copy. Call
/// <see cref="Invalidate"/> when a device operation fails, so the next use re-reads the machine
/// instead of trusting a snapshot that may have gone stale across a resume or a BIOS update.
/// </summary>
internal static class AcerCapabilitiesProvider
{
    private static readonly object Gate = new();
    private static readonly object DynamicRefreshGate = new();
    private static AcerCapabilities? _cached;

    public static AcerCapabilities Current
    {
        get
        {
            lock (Gate)
            {
                return _cached ??= Probe();
            }
        }
    }

    public static AcerCapabilities Refresh()
    {
        lock (Gate)
        {
            _cached = Probe();
            return _cached;
        }
    }

    internal static Func<(string? Manufacturer, string? Model, string? SystemFamily, string? Bios)>? IdentityReaderOverrideForSimulation { get; set; }

    public static void Invalidate()
    {
        lock (Gate) _cached = null;
    }

    internal static void InvalidateCacheForSimulation()
    {
        lock (Gate) _cached = null;
    }

    /// <summary>
    /// Re-reads only the live EC HID or WMI dynamic power-limit state without discarding static
    /// SMBIOS/WMI/mode discovery, and atomically updates the cached <see cref="AcerCapabilities"/>.
    /// </summary>
    public static DynamicPowerLimitsRefreshResult RefreshDynamicPowerLimits() =>
        RefreshDynamicPowerLimits(
            AcerWmiManager.Transport,
            AcerEcHid.ReadDynamicPowerStatuses);

    internal static DynamicPowerLimitsRefreshResult RefreshDynamicPowerLimits(
        IAcerWmiTransport transport,
        Func<EcHidInfo, EcHidDynamicPowerStatus?> readEcHidDynamicStatus)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(readEcHidDynamicStatus);

        lock (DynamicRefreshGate)
        {
            var previous = Current;
            var updated = ApplyDynamicPowerLimits(previous, transport, readEcHidDynamicStatus);

            lock (Gate)
            {
                if (ReferenceEquals(_cached, previous))
                    _cached = updated;
            }

            var changed = previous.IsPowerLimitedOnAc != updated.IsPowerLimitedOnAc;
            if (changed)
            {
                Logger.Info(
                    $"Capabilities: AC power-limit state changed ({previous.IsPowerLimitedOnAc} -> " +
                    $"{updated.IsPowerLimitedOnAc}); {updated.Describe()}");
            }

            return new DynamicPowerLimitsRefreshResult(previous, updated, changed);
        }
    }

    internal static AcerCapabilities ApplyDynamicPowerLimits(
        AcerCapabilities current,
        IAcerWmiTransport transport,
        Func<EcHidInfo, EcHidDynamicPowerStatus?> readEcHidDynamicStatus)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(readEcHidDynamicStatus);

        if (current.PowerModeChannel == PowerModeChannel.EcHid && current.EcHid is { } ec)
        {
            try
            {
                var status = readEcHidDynamicStatus(ec);
                if (status is not { } st)
                    return current;

                if (st.BatteryBoost is null &&
                    st.Adapter is null &&
                    st.OverclockProfiles is null &&
                    st.ModeLimit is null &&
                    st.UsbCAdapter is null)
                {
                    return current;
                }

                return current with
                {
                    EcHid = ec with
                    {
                        BatteryBoost = st.BatteryBoost,
                        Adapter = st.Adapter,
                        OverclockProfiles = st.OverclockProfiles ?? ec.OverclockProfiles,
                        ModeLimit = st.ModeLimit,
                        UsbCAdapter = st.UsbCAdapter
                    }
                };
            }
            catch (Exception ex)
            {
                Logger.Warn("Capabilities: dynamic EC HID power-limit refresh failed.", ex);
                return current;
            }
        }

        if (current.PowerModeChannel == PowerModeChannel.Wmi)
        {
            try
            {
                var limits = ReadWmiPowerLimits(
                    transport,
                    current.Smbios,
                    current.Wmi.ActionClassPresent,
                    current.Wmi.GamingClassPresent,
                    hasObservedBatteryBoostSupport: current.WmiPowerLimits?.BatteryBoostReady != null);
                return current with { WmiPowerLimits = limits };
            }
            catch (Exception ex)
            {
                Logger.Warn("Capabilities: dynamic WMI power-limit refresh failed.", ex);
                return current;
            }
        }

        return current;
    }

    internal static IDisposable OverrideCachedForTests(AcerCapabilities? capabilities)
    {
        AcerCapabilities? previous;
        lock (Gate)
        {
            previous = _cached;
            _cached = capabilities;
        }

        return new CachedCapabilitiesScope(previous);
    }

    private sealed class CachedCapabilitiesScope : IDisposable
    {
        private readonly AcerCapabilities? _previous;
        private int _disposed;

        public CachedCapabilitiesScope(AcerCapabilities? previous) => _previous = previous;

        public void Dispose()
        {
            if (System.Threading.Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            lock (Gate) _cached = _previous;
        }
    }

    private static AcerCapabilities Probe()
    {
        var (manufacturer, model, systemFamily, bios) = ReadIdentity();
        var smbios = AcerSmbios.Read();
        var wmi = ProbeWmi(smbios);
        var ecHid = ProbeEcHid();
        var wmiPowerLimits = (wmi.GamingClassPresent || wmi.ActionClassPresent) && ecHid is not { Modes.Count: > 0 }
            ? ReadWmiPowerLimits(AcerWmiManager.Transport, smbios, wmi.ActionClassPresent, wmi.GamingClassPresent)
            : new AcerWmiPowerLimits(null, null, null, smbios.TwoAcSupport, smbios.PdSupport);

        var capabilities = new AcerCapabilities(
            manufacturer, model, bios, smbios, wmi, ecHid, AcerModelProfile.For(model), systemFamily, wmiPowerLimits);

        Logger.Info($"Capabilities: {capabilities.Describe()}");

        if (capabilities.PowerModeChannel == PowerModeChannel.ActionFunction7)
        {
            Logger.Warn(
                "Capabilities: the operating mode is on APGeAction function 7 here. That path is " +
                "detected but not written yet, so power modes are read-only on this model.");
        }

        return capabilities;
    }

    private static (string? Manufacturer, string? Model, string? SystemFamily, string? Bios) ReadIdentity()
    {
        if (IdentityReaderOverrideForSimulation is { } simulationReader)
            return simulationReader();

        string? manufacturer = null, model = null, systemFamily = null, bios = null;

        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT Manufacturer, Model, SystemFamily FROM Win32_ComputerSystem");
            using var results = searcher.Get();
            foreach (ManagementObject row in results)
            {
                using (row)
                {
                    manufacturer = row["Manufacturer"]?.ToString();
                    model = row["Model"]?.ToString();
                    try { systemFamily = row["SystemFamily"]?.ToString(); } catch { }
                }

                break;
            }
        }
        catch (Exception ex)
        {
            Logger.Warn("Capabilities: could not read the machine model.", ex);
        }

        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT SMBIOSBIOSVersion FROM Win32_BIOS");
            using var results = searcher.Get();
            foreach (ManagementObject row in results)
            {
                using (row)
                {
                    bios = row["SMBIOSBIOSVersion"]?.ToString();
                }

                break;
            }
        }
        catch (Exception ex)
        {
            Logger.Warn("Capabilities: could not read the BIOS version.", ex);
        }

        return (manufacturer, model, systemFamily, bios);
    }

    internal static AcerWmiPowerLimits ReadWmiPowerLimits(
        IAcerWmiTransport transport,
        AcerSmbios smbios,
        bool actionClassPresent = true,
        bool gamingClassPresent = true,
        bool hasObservedBatteryBoostSupport = false)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(smbios);

        byte? acStatusByte = null;
        bool? acSufficient = null;
        bool? batteryBoostReady = null;

        if (actionClassPresent)
        {
            try
            {
                if (transport.TryReadActionFunction(AcerWmiProtocol.ActionFunctionAcStatus, out var acRaw) &&
                    AcerWmiProtocol.TryDecodeApGeAcStatus(acRaw, smbios.TwoAcSupport, out var sufficient, out var statusByte))
                {
                    acStatusByte = statusByte;
                    acSufficient = sufficient;
                }
            }
            catch (Exception ex)
            {
                Logger.Warn("Capabilities: could not read APGeAction(0x0A) AC status.", ex);
            }
        }

        if (gamingClassPresent)
        {
            try
            {
                var boostRaw = transport.ReadGamingMethod(
                    AcerWmiProtocol.GetGamingSysInfo,
                    AcerWmiProtocol.SysInfoBatteryBoost,
                    logFailure: false);
                if (boostRaw is { } raw &&
                    AcerWmiProtocol.TryDecodeBatteryBoost(raw, out var boostReady) &&
                    (raw != 0 || smbios.AcSupport.HasValue || hasObservedBatteryBoostSupport))
                {
                    batteryBoostReady = boostReady;
                }
            }
            catch (Exception ex)
            {
                Logger.Warn("Capabilities: could not read GetGamingSysInfo(0x02) Battery Boost.", ex);
            }
        }

        return new AcerWmiPowerLimits(
            acStatusByte,
            acSufficient,
            batteryBoostReady,
            smbios.TwoAcSupport,
            smbios.PdSupport);
    }

    private static AcerWmiSurface ProbeWmi(AcerSmbios smbios) => ProbeWmi(AcerWmiManager.Transport, smbios);

    internal static AcerWmiSurface ProbeWmi(IAcerWmiTransport transport, AcerSmbios? smbios = null)
    {
        var gamingPresent = transport.TryGetClassMethods(AcerWmiProtocol.GamingClass, out var gamingMethods);
        var methods = gamingMethods ?? Array.Empty<string>();
        IReadOnlyList<PowerProfile> profiles = Array.Empty<PowerProfile>();
        var action = AcerActionFunction.Unknown;
        var probeInconclusive = false;

        if (gamingPresent)
        {
            var read = ReadSupportedProfiles(transport, out var raw0A);

            // Priority 2: GetGamingMiscSetting(0x0A) returned status 0 and a non-empty profile mask
            // (all 2023+ WMI models including ANV16-41).
            if (read.Count > 0)
            {
                profiles = read;
            }
            // Priority 3 (tightened gate): 2022 Nitro 5 (e.g. AN515-58) where 0x0A is absent/zero,
            // SMBIOS confirms >= 2.86 or OperatingModesListed, AND GetGamingMiscSetting(0x0B) returns
            // status 0 with a valid mode code (0/1/4/5/6). Legacy 2018-2021 BIOS (< 2.86 and not
            // OperatingModesListed, e.g. AN515-57 2.83) intentionally fall through to WindowsPowerPlan
            // even if 0x0B returns a dummy 0x0000 response.
            else if (
                methods.Contains(AcerWmiProtocol.SetGamingMiscSetting) &&
                methods.Contains(AcerWmiProtocol.GetGamingMiscSetting) &&
                smbios is not null &&
                (smbios.IsGamingVersionAtLeast(2, 0x56) || smbios.OperatingModesListed))
            {
                if (TryReadCurrentPowerMode0B(transport, out var mode0B, out var raw0B))
                {
                    profiles = new[]
                    {
                        PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Performance
                    };
                    Logger.Info(
                        $"Capabilities: GetGamingMiscSetting(0x0A) unavailable, but SMBIOS " +
                        $"(v={smbios.GamingVersion?.ToString("0.00") ?? "unknown"}, operatingModesListed={smbios.OperatingModesListed}) " +
                        $"and GetGamingMiscSetting(0x0B)={mode0B} confirm WMI 0x0B; using baseline [Quiet, Balanced, Performance].");
                }
                else if (raw0A is null && raw0B is null)
                {
                    // Both WMI calls failed at transport/access level (e.g. transient WMI hiccup or
                    // unelevated probe) on >= 2.86 / OperatingModesListed firmware: defer channel
                    // selection instead of misclassifying as legacy WindowsPowerPlan.
                    probeInconclusive = true;
                    Logger.Warn(
                        $"Capabilities: GetGamingMiscSetting(0x0A) and (0x0B) both returned null on SMBIOS " +
                        $"(v={smbios.GamingVersion?.ToString("0.00") ?? "unknown"}, operatingModesListed={smbios.OperatingModesListed}); " +
                        "marking probe inconclusive instead of falling back to WindowsPowerPlan.");
                }
                else
                {
                    Logger.Info(
                        "Capabilities: WMI operating modes (0x0A/0x0B) returned explicit empty/error responses; " +
                        "falling through to APGeAction(7) / WindowsPowerPlan.");
                }
            }
            else
            {
                Logger.Info(
                    "Capabilities: WMI operating modes (0x0A/0x0B) not confirmed on this firmware; " +
                    "falling through to APGeAction(7) / WindowsPowerPlan.");
            }
        }

        var actionPresent = transport.IsActionClassPresent();
        if (actionPresent)
            action = ReadActionFunction(transport);

        return new AcerWmiSurface(gamingPresent, actionPresent, methods, profiles, action, probeInconclusive);
    }

    internal static bool TryDecodePowerMode0B(ulong raw, out PowerProfile mode)
    {
        mode = default;
        if ((raw & AcerWmiProtocol.ByteMask) != 0)
            return false;

        var code = (raw >> 8) & AcerWmiProtocol.ByteMask;
        if (!Enum.IsDefined(typeof(PowerProfile), code))
            return false;

        mode = (PowerProfile)code;
        return true;
    }

    internal static bool TryReadCurrentPowerMode0B(
        IAcerWmiTransport transport,
        out PowerProfile mode,
        out ulong? raw)
    {
        mode = default;
        raw = null;
        try
        {
            raw = transport.ReadGamingMethod(
                AcerWmiProtocol.GetGamingMiscSetting,
                (uint)AcerWmiProtocol.PowerModeOpcode,
                logFailure: false);
            if (raw is not { } value)
                return false;

            return TryDecodePowerMode0B(value, out mode);
        }
        catch (Exception ex)
        {
            Logger.Warn("Capabilities: could not read GetGamingMiscSetting(0x0B).", ex);
            return false;
        }
    }

    internal static IReadOnlyList<PowerProfile> ReadSupportedProfiles(IAcerWmiTransport transport) =>
        ReadSupportedProfiles(transport, out _);

    internal static IReadOnlyList<PowerProfile> ReadSupportedProfiles(IAcerWmiTransport transport, out ulong? raw0A)
    {
        raw0A = null;
        try
        {
            raw0A = transport.ReadGamingMethod(
                AcerWmiProtocol.GetGamingMiscSetting,
                AcerWmiProtocol.SupportedProfilesSetting,
                logFailure: false);
            if (raw0A is not { } value) return Array.Empty<PowerProfile>();
            if ((value & AcerWmiProtocol.ByteMask) != 0) return Array.Empty<PowerProfile>();

            var mask = (int)((value >> 8) & 0xFF);
            return Enum.GetValues<PowerProfile>()
                .Where(profile => (mask & (1 << (int)profile)) != 0)
                .ToArray();
        }
        catch (Exception ex)
        {
            Logger.Warn("Capabilities: could not read the supported power profiles.", ex);
            return Array.Empty<PowerProfile>();
        }
    }

    internal static AcerActionFunction ReadActionFunction(IAcerWmiTransport transport)
    {
        try
        {
            if (!transport.TryReadActionFunction(0x0007u, out var raw))
                return AcerActionFunction.Unknown;

            if ((raw & AcerWmiProtocol.ByteMask) != 0)
                return AcerActionFunction.Unknown;

            var mask = (byte)((raw >> 16) & 0x0F);
            if ((mask & 0x06) == 0x06)
                return AcerActionFunction.OperatingMode;
            if ((mask & 0x01) != 0)
                return AcerActionFunction.CoolBoost;

            return AcerActionFunction.Unknown;
        }
        catch (Exception ex)
        {
            Logger.Warn("Capabilities: could not read the APGeAction function.", ex);
            return AcerActionFunction.Unknown;
        }
    }

    private static EcHidInfo? ProbeEcHid()
    {
        try
        {
            return AcerEcHid.Probe();
        }
        catch (Exception ex)
        {
            Logger.Warn("Capabilities: could not probe the EC HID interface.", ex);
            return null;
        }
    }
}
