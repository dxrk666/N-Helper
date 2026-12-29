using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NHelper.Diagnostics;
using NHelper.Enums;
using NHelper.Simulation;

namespace NHelper.Managers.Acer;

internal sealed class AcerPowerModeService
{
    internal const int WmiWriteSettleMs = 30;
    internal const long InconclusiveRefreshCooldownMs = 5_000;

    private readonly IAcerWmiTransport _transport;
    private readonly Func<AcerCapabilities> _getCapabilities;
    private readonly Func<AcerCapabilities> _refreshCapabilities;
    private readonly Action _invalidateCapabilities;
    private readonly Action<int> _settleSleep;
    private readonly Func<PowerProfile, EcHidInfo, bool> _setPowerModeViaEcHid;
    private readonly Func<PowerProfile, bool> _setPowerModeViaWindowsPlan;
    private readonly Func<PowerProfile?> _getPowerModeViaWindowsPlan;
    private readonly Func<long> _clockMs;
    private long _lastInconclusiveRefreshMs = long.MinValue;

    public AcerPowerModeService(
        IAcerWmiTransport transport,
        Func<AcerCapabilities>? getCapabilities = null,
        Func<AcerCapabilities>? refreshCapabilities = null,
        Action? invalidateCapabilities = null,
        Action<int>? settleSleep = null,
        Func<PowerProfile, EcHidInfo, bool>? setPowerModeViaEcHid = null,
        Func<PowerProfile, bool>? setPowerModeViaWindowsPlan = null,
        Func<PowerProfile?>? getPowerModeViaWindowsPlan = null,
        Func<long>? clockMs = null)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _getCapabilities = getCapabilities ?? (() => AcerCapabilitiesProvider.Current);
        _refreshCapabilities = refreshCapabilities ?? AcerCapabilitiesProvider.Refresh;
        _invalidateCapabilities = invalidateCapabilities ?? AcerCapabilitiesProvider.Invalidate;
        _settleSleep = settleSleep ?? (static ms => { if (!SimulationRuntime.IsActive) Thread.Sleep(ms); });
        _setPowerModeViaEcHid = setPowerModeViaEcHid ?? TrySetPowerModeViaEcHid;
        _setPowerModeViaWindowsPlan = setPowerModeViaWindowsPlan ?? CpuPowerManager.SetWindowsPowerPlan;
        _getPowerModeViaWindowsPlan = getPowerModeViaWindowsPlan ?? CpuPowerManager.GetActiveWindowsPowerPlanProfile;
        _clockMs = clockMs ?? (() => Environment.TickCount64);
    }

    internal void ResetCacheForSimulation()
    {
        Volatile.Write(ref _lastInconclusiveRefreshMs, long.MinValue);
    }

    private AcerCapabilities GetCapabilitiesWithInconclusiveRefresh(bool forceRefresh = false)
    {
        var capabilities = _getCapabilities();
        if (capabilities.PowerModeChannel != PowerModeChannel.None || !capabilities.Wmi.ProbeInconclusive)
            return capabilities;

        long now = _clockMs();
        if (forceRefresh)
        {
            Interlocked.Exchange(ref _lastInconclusiveRefreshMs, now);
            return _refreshCapabilities();
        }

        while (true)
        {
            long last = Interlocked.Read(ref _lastInconclusiveRefreshMs);
            if (last != long.MinValue && now >= last && now - last < InconclusiveRefreshCooldownMs)
                return capabilities;

            if (Interlocked.CompareExchange(ref _lastInconclusiveRefreshMs, now, last) == last)
                return _refreshCapabilities();
        }
    }

    /// <summary>
    /// Whether Turbo can be selected here. Asked of the capability probe, so it agrees with the
    /// channel the mode write actually uses: the WMI mask alone hid Turbo on models whose
    /// controller lists the mode but whose register does not advertise it.
    /// </summary>
    public bool IsTurboModeSupported()
    {
        try
        {
            var capabilities = GetCapabilitiesWithInconclusiveRefresh(forceRefresh: false);

            var supported =
                (capabilities.PowerModeChannel is PowerModeChannel.EcHid or PowerModeChannel.Wmi) &&
                capabilities.SupportsTurbo;

            // An empty WMI mask is more often a read that failed once than a model with no modes,
            // so ask again rather than caching "no Turbo" for the session.
            if (!supported &&
                capabilities.PowerModeChannel == PowerModeChannel.Wmi &&
                capabilities.Wmi.SupportedProfiles.Count == 0)
            {
                supported = _refreshCapabilities().SupportsTurbo;
            }

            return supported;
        }
        catch (Exception ex)
        {
            Logger.Warn("Capabilities: could not determine whether Turbo is supported.", ex);
            _invalidateCapabilities();
            return false;
        }
    }

    /// <summary>
    /// Whether Eco can be selected here, asked of the same channel the write uses. Eco is the fifth
    /// mode on Acer's five-mode controller and bit 6 of the WMI supported-profiles mask.
    /// </summary>
    public bool IsEcoModeSupported()
    {
        try
        {
            var capabilities = GetCapabilitiesWithInconclusiveRefresh(forceRefresh: false);

            var supported =
                (capabilities.PowerModeChannel is PowerModeChannel.EcHid or PowerModeChannel.Wmi) &&
                capabilities.SupportsEco;

            if (!supported &&
                capabilities.PowerModeChannel == PowerModeChannel.Wmi &&
                capabilities.Wmi.SupportedProfiles.Count == 0)
            {
                supported = _refreshCapabilities().SupportsEco;
            }

            return supported;
        }
        catch (Exception ex)
        {
            Logger.Warn("Capabilities: could not determine whether Eco is supported.", ex);
            _invalidateCapabilities();
            return false;
        }
    }

    /// <summary>The power modes the UI offers, in Acer's order (Eco first, Turbo last where present).</summary>
    public IReadOnlyList<PowerProfile> SupportedProfileChoices()
    {
        var choices = new List<PowerProfile>(5);
        if (IsEcoModeSupported()) choices.Add(PowerProfile.Eco);
        choices.Add(PowerProfile.Quiet);
        choices.Add(PowerProfile.Balanced);
        choices.Add(PowerProfile.Performance);
        if (IsTurboModeSupported()) choices.Add(PowerProfile.Turbo);
        return choices;
    }

    /// <summary>
    /// The modes the current power source allows, in Acer's order. On battery that is Eco/Quiet/
    /// Balanced (Quiet/Balanced where the controller's rules apply); on a limited AC supply it is
    /// Quiet/Balanced; otherwise every mode the firmware lists.
    /// </summary>
    public IReadOnlyList<PowerProfile> AllowedProfileChoices(bool isOnline)
    {
        var allowed = GetCapabilitiesWithInconclusiveRefresh(forceRefresh: false).AllowedModes(isOnline);
        var order = new[]
        {
            PowerProfile.Eco, PowerProfile.Quiet, PowerProfile.Balanced,
            PowerProfile.Performance, PowerProfile.Turbo
        };
        return order.Where(allowed.Contains).ToArray();
    }

    public bool IsModeAllowed(PowerProfile profile, bool isOnline) =>
        AllowedProfileChoices(isOnline).Contains(profile);

    /// <summary>The profile to run on this source: an unlisted mode becomes Balanced (or Quiet).</summary>
    public PowerProfile ClampModeForSource(PowerProfile profile, bool isOnline)
    {
        var allowed = AllowedProfileChoices(isOnline);
        if (allowed.Count == 0 || allowed.Contains(profile))
            return profile;

        return allowed.Contains(PowerProfile.Balanced)
            ? PowerProfile.Balanced
            : allowed.Contains(PowerProfile.Quiet)
                ? PowerProfile.Quiet
                : allowed[0];
    }

    /// <summary>Quiet and Eco keep the fans on Auto, as Acer's software does.</summary>
    public bool FansLockedForMode(PowerProfile profile) =>
        profile is PowerProfile.Quiet or PowerProfile.Eco;

    public Task<bool> SetPowerModeAsync(PowerProfile profile)
    {
        return Task.Run(() =>
        {
            var capabilities = GetCapabilitiesWithInconclusiveRefresh(forceRefresh: true);

            switch (capabilities.PowerModeChannel)
            {
                case PowerModeChannel.EcHid:
                    if (capabilities.EcHid is { Modes.Count: > 0 } ecHid &&
                        _setPowerModeViaEcHid(profile, ecHid))
                    {
                        return true;
                    }

                    Logger.Warn($"EC HID: failed to set power mode {profile}; skipping WMI 0x0B fallback.");
                    return false;

                case PowerModeChannel.ActionFunction7:
                    Logger.Warn(
                        $"Power mode {profile} was not applied: this model keeps the mode on APGeAction " +
                        "function 7, which N-Helper does not write yet.");
                    return false;

                case PowerModeChannel.WindowsPowerPlan:
                    if (_setPowerModeViaWindowsPlan(profile))
                        return true;

                    Logger.Warn($"WindowsPowerPlan: failed to set power mode {profile}.");
                    return false;

                case PowerModeChannel.None:
                    Logger.Warn($"Power mode {profile} was not applied: no writable power mode channel was detected.");
                    return false;

                case PowerModeChannel.Wmi:
                default:
                    if (SetPowerModeViaWmi(profile, capabilities.Profile))
                        return true;

                    Logger.Warn($"WMI: failed to set power mode {profile}.");
                    return false;
            }
        });
    }

    /// <summary>
    /// The WMI fallback for models without the EC HID interface. Some firmware moves the mode
    /// relative to the one in force and only Balanced resets the Intel DTT profile index, so on
    /// those models the target has to go out from Balanced (see <see cref="AcerModelProfile"/>).
    /// </summary>
    internal bool SetPowerModeViaWmi(PowerProfile profile, AcerModelProfile model)
    {
        return _transport.ExecuteLocked(() =>
        {
            if (model.RequiresBalancedModeReset && profile != PowerProfile.Balanced &&
                !InvokePowerModeLocked(PowerProfile.Balanced))
            {
                return false;
            }

            return InvokePowerModeLocked(profile);
        });
    }

    private bool InvokePowerModeLocked(PowerProfile targetProfile)
    {
        var payload = AcerWmiProtocol.PowerModePayload(targetProfile);
        if (!_transport.TryInvokeGamingRaw(AcerWmiProtocol.SetGamingMiscSetting, payload, out var raw))
            return false;

        if (raw is { } value && (value & AcerWmiProtocol.ByteMask) != 0)
        {
            Logger.Warn(
                $"WMI: SetGamingMiscSetting({targetProfile}, 0x{payload:X}) rejected by firmware (gmOutput=0x{value:X}).");
            return false;
        }

        _settleSleep(WmiWriteSettleMs);
        return true;
    }

    /// <summary>
    /// The operating mode the EC's HID interface reports, or null when this model has none. Reading
    /// never changes anything and never touches the GPU.
    /// </summary>
    public PowerProfile? GetEcPowerMode()
    {
        if (_getCapabilities().EcHid is not { Modes.Count: > 0 } info) return null;

        try
        {
            using var hid = AcerEcHid.OpenWith(info.Modes);
            return hid?.ReadMode();
        }
        catch (Exception ex)
        {
            Logger.Warn("EC HID: could not read the power mode.", ex);
            _invalidateCapabilities();
            return null;
        }
    }

    /// <summary>
    /// Reads the active Windows Power Plan profile on legacy models using
    /// <see cref="PowerModeChannel.WindowsPowerPlan"/>; returns null on EC HID / WMI models.
    /// </summary>
    public PowerProfile? GetWindowsPowerPlanMode()
    {
        if (_getCapabilities().PowerModeChannel != PowerModeChannel.WindowsPowerPlan)
            return null;

        try
        {
            return _getPowerModeViaWindowsPlan();
        }
        catch (Exception ex)
        {
            Logger.Warn("WindowsPowerPlan: could not read the active power plan.", ex);
            return null;
        }
    }

    /// <summary>
    /// CoolBoost is offered only on non-EC-HID models where APGeAction function 7's own marker says
    /// that function is CoolBoost. On 2024+ EC HID models or firmware where function 7 is the
    /// operating mode instead, writing CoolBoost would conflict with power modes, so both the
    /// channel and capability are gated and an unknown answer means no.
    /// </summary>
    public bool CoolBoostSupported
    {
        get
        {
            var caps = GetCapabilitiesWithInconclusiveRefresh(forceRefresh: false);
            return caps.PowerModeChannel != PowerModeChannel.EcHid &&
                   caps.Wmi.ActionFunction == AcerActionFunction.CoolBoost;
        }
    }

    /// <summary>CoolBoost as the firmware holds it; null when this model does not have it.</summary>
    public bool? GetCoolBoost()
    {
        if (!CoolBoostSupported) return null;
        if (!_transport.TryReadActionFunction(AcerWmiProtocol.CoolBoostRead, out var raw)) return null;
        if ((raw & AcerWmiProtocol.ByteMask) != 0) return null;

        return ((raw >> 8) & 0xFF) == 1;
    }

    /// <summary>
    /// Turns CoolBoost on or off and confirms what the firmware kept. A write that reports success
    /// but leaves the state unchanged is treated as a refusal, so the UI can revert truthfully.
    /// </summary>
    public bool SetCoolBoost(bool on)
    {
        if (!CoolBoostSupported) return false;

        if (!_transport.TryWriteActionFunction(AcerWmiProtocol.CoolBoostWrite(on)))
        {
            Logger.Warn($"WMI: the CoolBoost write for {(on ? "on" : "off")} failed.");
            return false;
        }

        var now = GetCoolBoost();
        if (now is null) return true;
        if (now == on) return true;

        Logger.Warn($"WMI: CoolBoost accepted the write but still reads {(now == true ? "on" : "off")}.");
        return false;
    }

    private bool TrySetPowerModeViaEcHid(PowerProfile profile, EcHidInfo info)
    {
        try
        {
            // The mode list came from the capability probe, so opening costs no extra exchanges.
            using var hid = AcerEcHid.OpenWith(info.Modes);
            if (hid == null)
            {
                _invalidateCapabilities();
                return false;
            }

            if (!hid.WriteMode(profile))
            {
                Logger.Warn($"EC HID: the controller refused power mode {profile}.");
                return false;
            }

            // Deliberately no WMI mirror write here. AcerQAAgent, which NitroSense drives, sends only
            // the HID Mode report (captured 31 Oct): Mode Set, then Mode Get. The extra
            // SetGamingMiscSetting(0x0B) write makes the controller acknowledge a second time with
            // its own colour, which is why N-Helper flashed one colour for every profile while
            // NitroSense showed the firmware's per-mode colour. The WMI register is informational
            // and reads back stale, exactly as Acer's own software leaves it.

            var readBack = hid.ReadMode();
            Logger.Info($"EC HID: power mode set to {profile} (read back {readBack?.ToString() ?? "unknown"}).");
            return true;
        }
        catch (Exception ex)
        {
            Logger.Warn("EC HID: power mode write failed.", ex);
            return false;
        }
    }
}
