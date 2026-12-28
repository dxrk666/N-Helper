using System;
using System.Threading.Tasks;
using NHelper.Diagnostics;

namespace NHelper.Managers.Acer;

internal sealed class AcerDisplayMuxWmiService
{
    private readonly IAcerWmiTransport _transport;

    public AcerDisplayMuxWmiService(IAcerWmiTransport transport)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
    }

    /// <summary>
    /// Reads the hardware Windows-key lock state from <c>GetGamingProfile(0)</c> byte 3.
    /// Returns <see langword="null"/> when WMI fails, status byte is non-zero, or the BIOS reports
    /// an unsupported value (safe fallback on older BIOSes).
    /// </summary>
    public bool? GetHardwareWinLock()
    {
        var raw = _transport.ReadGamingMethod(
            AcerWmiProtocol.GetGamingProfile,
            AcerWmiProtocol.ProfileQuery,
            logFailure: false);
        if (raw is { } value && AcerWmiProtocol.TryDecodeHardwareWinLock(value, out var locked))
            return locked;

        return null;
    }

    /// <summary>
    /// Sets the hardware Windows-key lock state via <c>SetGamingProfile</c>, verifying a zero status
    /// byte in <c>gmOutput</c>.
    /// </summary>
    public bool SetHardwareWinLock(bool locked)
    {
        var raw = _transport.InvokeGamingRaw(
            AcerWmiProtocol.SetGamingProfile,
            AcerWmiProtocol.WinLockPayload(locked));

        if (raw is not { } result)
        {
            Logger.Warn($"WMI: SetHardwareWinLock({locked}) returned no gmOutput.");
            return false;
        }

        var status = (byte)(result & AcerWmiProtocol.ByteMask);
        if (status != 0)
        {
            Logger.Warn($"WMI: SetHardwareWinLock({locked}) refused by firmware (status=0x{status:X2}, raw=0x{result:X}).");
            return false;
        }

        return true;
    }

    /// <summary>
    /// LCD overdrive: whether the panel has it, and whether it is on. Null when the firmware does
    /// not answer. Overdrive is a panel property, so 0xFF means this panel does not have it.
    /// </summary>
    public (bool Supported, bool On)? GetLcdOverdrive()
    {
        if (_transport.ReadGamingMethod(AcerWmiProtocol.GetGamingProfile, AcerWmiProtocol.ProfileQuery)
            is not { } raw)
        {
            return null;
        }

        if ((raw & AcerWmiProtocol.ByteMask) != 0)
            return null;

        var supported = AcerWmiProtocol.LcdOverdriveSupported(raw);
        return (supported, supported && AcerWmiProtocol.LcdOverdriveOn(raw));
    }

    /// <summary>Turns LCD overdrive on or off, verifying the firmware status byte in gmOutput.</summary>
    public bool SetLcdOverdrive(bool on)
    {
        var raw = _transport.InvokeGamingRaw(
            AcerWmiProtocol.SetGamingProfile,
            AcerWmiProtocol.LcdOverdrivePayload(on));

        if (raw is not { } result)
        {
            Logger.Warn($"WMI: SetLcdOverdrive({on}) returned no gmOutput.");
            return false;
        }

        var status = (byte)(result & AcerWmiProtocol.ByteMask);
        if (status != 0)
        {
            Logger.Warn($"WMI: SetLcdOverdrive({on}) refused by firmware (status=0x{status:X2}, raw=0x{result:X}).");
            return false;
        }

        return true;
    }

    /// <summary>
    /// Reads the POST animation / boot sound state (<c>GetGamingMiscSetting(0x06)</c>).
    /// Returns <see langword="null"/> when WMI fails, status byte is non-zero, or value &gt;= 4.
    /// </summary>
    public (bool AnimationEnabled, bool SoundMuted)? GetBootSound(bool supportsMute)
    {
        var raw = ReadMisc(AcerWmiProtocol.BootSoundSetting);
        if (raw is not { } result)
            return null;

        return AcerWmiProtocol.TryDecodeBootSound(result, supportsMute, out var animationEnabled, out var soundMuted)
            ? (animationEnabled, soundMuted)
            : null;
    }

    /// <summary>
    /// Writes the POST animation / boot sound state (<c>SetGamingMiscSetting(0x06)</c>),
    /// requiring a zero status byte in <c>gmOutput</c>.
    /// </summary>
    public bool SetBootSound(bool animationEnabled, bool soundMuted, bool supportsMute)
    {
        var payload = AcerWmiProtocol.BootSoundPayload(animationEnabled, soundMuted, supportsMute);
        var raw = _transport.InvokeGamingRaw(AcerWmiProtocol.SetGamingMiscSetting, payload);

        if (raw is not { } result)
        {
            Logger.Warn(
                $"WMI: SetBootSound(anim={animationEnabled}, muted={soundMuted}, supportsMute={supportsMute}) returned no gmOutput.");
            return false;
        }

        var status = (byte)(result & AcerWmiProtocol.ByteMask);
        if (status != 0)
        {
            Logger.Warn(
                $"WMI: SetBootSound(anim={animationEnabled}, muted={soundMuted}, supportsMute={supportsMute}) " +
                $"refused by firmware (status=0x{status:X2}, raw=0x{result:X}).");
            return false;
        }

        return true;
    }

    /// <summary>
    /// Reads the GPU MUX support mask (misc 0x09) and the stored mode (misc 0x02). Read-only: the
    /// switch is a BIOS setting, written only from an explicit user action.
    /// </summary>
    public Task<(byte Mask, byte Mode)?> ReadGpuMuxAsync() => Task.Run(() =>
        _transport.ExecuteLocked<(byte Mask, byte Mode)?>(() =>
        {
            var mask = ReadMisc(AcerWmiProtocol.GpuMuxSupportSetting);
            var mode = ReadMisc(AcerWmiProtocol.GpuMuxSetting);
            if (mask is not { } m || mode is not { } c) return null;
            if ((m & 0xFF) != 0 || (c & 0xFF) != 0) return null;

            return ((byte)((m >> 8) & 0xFF), (byte)((c >> 8) & 0xFF));
        }));

    /// <summary>
    /// Stores a GPU mode for the next boot. Status 0 and 8 both mean stored (the ANV16 BIOSes answer 8
    /// for "stored, applies at the next start"); the mode is read back and returned.
    /// </summary>
    public Task<(bool Ok, byte Status, byte Stored)> SetGpuMuxAsync(byte mode) => Task.Run(() =>
        _transport.ExecuteLocked(() =>
        {
            var raw = _transport.InvokeGamingRaw(
                AcerWmiProtocol.SetGamingMiscSetting,
                AcerWmiProtocol.GpuMuxPayload(mode));
            if (raw is not { } result) return (false, (byte)0xFF, (byte)0);

            var status = (byte)(result & 0xFF);
            var readBack = ReadMisc(AcerWmiProtocol.GpuMuxSetting);
            var stored = readBack is { } c ? (byte)((c >> 8) & 0xFF) : (byte)0;
            return (status is 0 or 8, status, stored);
        }));

    private ulong? ReadMisc(uint setting) =>
        _transport.InvokeGamingRaw(AcerWmiProtocol.GetGamingMiscSetting, setting);
}
