using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;

namespace NHelper.Managers;

/// <summary>A 3-byte record in Acer's gaming SMBIOS structure (type 0xAC).</summary>
public readonly record struct AcerSmbiosRecord(byte Id, ushort Value);

/// <summary>A 4-byte record in Acer's hotkey structure (type 0xAA).</summary>
public readonly record struct AcerHotkeyRecord(byte Function, byte Flag, ushort Value);

/// <summary>Records of the gaming structure that describe hardware.</summary>
public enum AcerGamingRecord : byte
{
    /// <summary>1, 3 or 4: a keyboard driven by the embedded controller.</summary>
    KeyboardType = 0x08,

    /// <summary>1 single colour, 2 RGB.</summary>
    KeyboardColor = 0x0A,

    /// <summary>1: the firmware shows a custom boot logo from the EFI system partition.</summary>
    CustomBootLogo = 0x0D,

    /// <summary>AC adapter / USB-C PD support flags (low nibble: bit 1 = Two_AC_Support, bits 2-3 = PD_Support).</summary>
    AcSupport = 0x0E,

    /// <summary>1: operating-mode controls are supported.</summary>
    OperatingModes = 0x0F,

    /// <summary>1: light bars on the embedded controller, 2: on USB.</summary>
    LightBar = 0x17
}

/// <summary>
/// Acer's OEM SMBIOS structures, readable without elevation.
///
/// Type 0xAC carries the gaming interface version, and that version selects payload encodings
/// (the LED array length changes at 2.86 and 2.91). Type 0xAA lists the hotkey functions the
/// firmware implements, which is how a keyboard feature is detected instead of assumed.
///
/// This is the first thing N-Helper asks a new model, because it answers before any device is
/// opened and it cannot lie about hardware it does not have.
/// </summary>
public sealed record AcerSmbios(
    byte? GamingMajor,
    byte? GamingMinor,
    IReadOnlyList<AcerSmbiosRecord> GamingRecords,
    IReadOnlyList<AcerHotkeyRecord> HotkeyFunctions,
    bool LegacyRgbKeyboard = false)
{
    private const uint RawSmbios = 0x52534D42; // 'RSMB'

    public static AcerSmbios Empty { get; } = new(null, null, Array.Empty<AcerSmbiosRecord>(), Array.Empty<AcerHotkeyRecord>(), LegacyRgbKeyboard: false);

    /// <summary>Major version byte from SMBIOS Type 0xAC[4], if present.</summary>
    public byte? GamingVersionMajor => GamingMajor;

    /// <summary>Minor version byte from SMBIOS Type 0xAC[5], if present.</summary>
    public byte? GamingVersionMinor => GamingMinor;

    /// <summary>
    /// True when SMBIOS Type 0xAC reports a gaming interface version &gt;= <paramref name="major"/>.<paramref name="minor"/>
    /// (the minor byte is decimal, e.g. 86 / 0x56 for 2.86).
    /// </summary>
    public bool IsGamingVersionAtLeast(byte major, byte minor) =>
        GamingVersionMajor > major || (GamingVersionMajor == major && GamingVersionMinor >= minor);

    /// <summary>
    /// True on legacy NitroSense 3.1 firmware whose SMBIOS gaming version is absent or below 2.86
    /// (e.g. 2.83 / bytes 02 53 on AN515-57).
    /// </summary>
    public bool IsLegacyGamingVersion => !IsGamingVersionAtLeast(2, 0x56);

    /// <summary>
    /// True on SMBIOS gaming interface &gt;= 2.96 (bytes 02 60 or major &gt; 2), where
    /// <c>Get/SetGamingMiscSetting(0x06)</c> uses the 2-bit POST Animation + Boot Sound Mute table.
    /// </summary>
    public bool SupportsBootSoundMute => IsGamingVersionAtLeast(2, 0x60);

    /// <summary>E.g. 2.83 on an AN515-57 (bytes 02 53).</summary>
    public double? GamingVersion =>
        GamingMajor is { } major && GamingMinor is { } minor ? major + minor / 100.0 : null;

    /// <summary>
    /// The array <c>SetGamingLED</c> takes: 8 bytes before interface 2.86, 12 up to 2.90,
    /// 16 from 2.91 (the minor byte is decimal, so 2.86 is 0x56).
    /// </summary>
    public int LedArrayLength => (GamingMajor, GamingMinor) switch
    {
        (> 2, not null) or (2, >= 0x5B) => 16,
        (2, >= 0x56) => 12,
        _ => 8
    };

    /// <summary>1: light bars on the embedded controller (2 would be USB ones).</summary>
    public bool HasEcLightBars => Gaming(AcerGamingRecord.LightBar) == 1;

    /// <summary>True when the firmware says it has operating-mode controls at all.</summary>
    public bool OperatingModesListed => Gaming(AcerGamingRecord.OperatingModes) == 1;

    /// <summary>1 single colour, 2 RGB; null when the record is absent.</summary>
    public ushort? KeyboardColor => Gaming(AcerGamingRecord.KeyboardColor);

    /// <summary>1, 3 or 4: a keyboard driven by the embedded controller; null when absent.</summary>
    public ushort? KeyboardType => Gaming(AcerGamingRecord.KeyboardType);

    /// <summary>Low nibble of Type 0xAC record 0x0E (AC/PD support flags); null when the record is absent.</summary>
    public byte? AcSupport =>
        Gaming(AcerGamingRecord.AcSupport) is { } value ? (byte)(value & 0x0F) : null;

    /// <summary>Bit 1 of record 0x0E: dual-adapter support (full-wattage barrel AC vs secondary/USB-C PD).</summary>
    public bool TwoAcSupport => AcSupport is { } value && (value & 0x02) != 0;

    /// <summary>Bits 2..3 of record 0x0E: USB-C Power Delivery support.</summary>
    public bool PdSupport => AcSupport is { } value && (value & 0x0C) != 0;

    /// <summary>A record's value; null when it is missing or reads 0xFF ("not present").</summary>
    public ushort? Gaming(AcerGamingRecord record) =>
        GamingRecords.Where(r => r.Id == (byte)record)
            .Select(r => (ushort?)r.Value)
            .FirstOrDefault() is { } value and not 0xFF
            ? value
            : null;

    /// <summary>
    /// The backlight auto-off hotkey: the last function in 0x81..0x9F whose value is 8, which is
    /// the firmware's slot 3. Null when the firmware has no such function.
    /// </summary>
    public byte? BacklightHotkey => HotkeyFunctions
        .Where(r => r.Function is >= 0x81 and <= 0x9F && r.Value == 0x0008)
        .Select(r => (byte?)r.Function)
        .LastOrDefault();

    /// <summary>
    /// The touchpad toggle hotkey: the last function in 0x81..0x9F whose value is 2 (e.g. 0x83 on
    /// Nitro ANV16-41). Null when the firmware has no such function.
    /// </summary>
    public byte? TouchpadHotkey => HotkeyFunctions
        .Where(r => r.Function is >= 0x81 and <= 0x9F && r.Value == 0x0002)
        .Select(r => (byte?)r.Function)
        .LastOrDefault();

    public bool HasHotkeyFunction(byte function) =>
        HotkeyFunctions.Any(r => r.Function == function);

    public string Describe()
    {
        var version = GamingVersion is { } v ? v.ToString("0.00") : "unknown";
        var acInfo = AcSupport is { } ac
            ? $"; ac support 0x{ac:X} (twoAc={(TwoAcSupport ? "yes" : "no")}, pd={(PdSupport ? "yes" : "no")})"
            : "";
        return $"gaming interface {version}; " +
               $"operating modes {(OperatingModesListed ? "listed" : "not listed")}; " +
               $"keyboard colour {KeyboardColor?.ToString() ?? "unknown"}; " +
               $"legacy rgb {(LegacyRgbKeyboard ? "yes" : "no")}; " +
               $"ec light bars {(HasEcLightBars ? "yes" : "no")}; " +
               $"hotkey functions {HotkeyFunctions.Count}{acInfo}";
    }

    internal static Func<AcerSmbios>? ReadOverrideForSimulation { get; set; }

    /// <summary>Reads the tables Windows was given at boot; empty when they are unavailable.</summary>
    public static AcerSmbios Read()
    {
        if (ReadOverrideForSimulation is { } simulationReader)
            return simulationReader();

        try
        {
            var size = GetSystemFirmwareTable(RawSmbios, 0, null, 0);
            if (size == 0 || size > 1024 * 1024) return Empty;

            var buffer = new byte[size];
            if (GetSystemFirmwareTable(RawSmbios, 0, buffer, size) != size) return Empty;

            // RawSMBIOSData: 4 bytes of version, then the table length, then the table.
            if (buffer.Length < 8) return Empty;
            var length = (int)Math.Min(BitConverter.ToUInt32(buffer, 4), (uint)(buffer.Length - 8));
            return Parse(buffer.AsSpan(8, length));
        }
        catch
        {
            return Empty;
        }
    }

    internal static AcerSmbios Parse(ReadOnlySpan<byte> table)
    {
        byte? major = null, minor = null;
        var gaming = new List<AcerSmbiosRecord>();
        var hotkeys = new List<AcerHotkeyRecord>();
        var legacyRgbKeyboard = false;

        var offset = 0;
        while (offset + 4 <= table.Length)
        {
            var type = table[offset];
            var formattedLength = table[offset + 1];
            if (formattedLength < 4 || offset + formattedLength > table.Length) break;

            var formatted = table.Slice(offset, formattedLength);

            if (type == 0xAC && formatted.Length >= 6)
            {
                major = formatted[4];
                minor = formatted[5];
                for (var i = 6; i + 3 <= formatted.Length; i += 3)
                    gaming.Add(new AcerSmbiosRecord(formatted[i], (ushort)(formatted[i + 1] | (formatted[i + 2] << 8))));
            }
            else if (type == 0xAB && formatted.Length >= 9)
            {
                // Type 0xAB (171): 5-byte entries starting at offset 4 within the formatted length.
                // Entry byte 0 == 0x13 (19) marks a legacy 4-zone RGB keyboard.
                for (var i = 4; i + 5 <= formatted.Length; i += 5)
                {
                    if (formatted[i] == 0x13)
                    {
                        legacyRgbKeyboard = true;
                        break;
                    }
                }
            }
            else if (type == 0xAA && formatted.Length >= 18)
            {
                // After a 14-byte header come 4-byte records: function, flag, u16 value.
                for (var i = 14; i + 4 <= formatted.Length; i += 4)
                    hotkeys.Add(new AcerHotkeyRecord(
                        formatted[i], formatted[i + 1], (ushort)(formatted[i + 2] | (formatted[i + 3] << 8))));
            }

            if (type == 0x7F) break; // end-of-table

            // Skip the formatted area, then the double-NUL terminated string set.
            var next = offset + formattedLength;
            while (next + 1 < table.Length && !(table[next] == 0 && table[next + 1] == 0)) next++;
            offset = next + 2;
        }

        return new AcerSmbios(major, minor, gaming, hotkeys, legacyRgbKeyboard);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetSystemFirmwareTable(uint provider, uint tableId, byte[]? buffer, uint size);
}
