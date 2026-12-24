using System;
using System.Threading.Tasks;

namespace NHelper.Managers.Acer;

internal sealed class AcerDisplayMuxWmiService
{
    private readonly IAcerWmiTransport _transport;

    public AcerDisplayMuxWmiService(IAcerWmiTransport transport)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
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

    /// <summary>Turns LCD overdrive on or off.</summary>
    public bool SetLcdOverdrive(bool on) =>
        _transport.InvokeGaming(
            AcerWmiProtocol.SetGamingProfile,
            AcerWmiProtocol.LcdOverdrivePayload(on));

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
