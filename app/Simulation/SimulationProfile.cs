using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using NHelper.Enums;
using NHelper.Managers;

namespace NHelper.Simulation;

/// <summary>Acer NitroSense / PredatorSense firmware generation.</summary>
internal enum NitroSenseGeneration
{
    NitroSense3,
    NitroSense4Or5
}

/// <summary>Virtual keyboard lighting/backlight controller architecture.</summary>
internal enum SimulatedKeyboardBacklightType
{
    None,
    SingleColorWmi,
    SingleColorWriteOnly,
    SingleColorEcHid,
    FourZoneWmiRgb,
    LightingHidRgb
}

/// <summary>
/// Emulated response for <c>GetGamingMiscSetting(0x0A)</c> (supported power profiles bitmap).
/// </summary>
internal sealed record SupportedProfilesSpec(ulong Raw, bool StatusOk, byte Bitmap)
{
    public static SupportedProfilesSpec FromBitmap(byte bitmap) =>
        new((ulong)bitmap << 8, StatusOk: true, Bitmap: bitmap);

    public static SupportedProfilesSpec FromProfiles(params PowerProfile[] profiles)
    {
        byte mask = 0;
        foreach (var profile in profiles)
            mask |= (byte)(1 << (int)profile);
        return FromBitmap(mask);
    }

    public static SupportedProfilesSpec Unsupported(ulong raw = 1UL) =>
        new(raw == 0 ? 1UL : raw, StatusOk: false, Bitmap: 0);

    public ulong EffectiveRaw =>
        StatusOk
            ? (Raw != 0 ? Raw : ((ulong)Bitmap << 8))
            : (Raw != 0 && (Raw & AcerWmiProtocol.ByteMask) != 0 ? Raw : 1UL);
}

/// <summary>Initial sensor/power/display readings for a simulated machine.</summary>
internal sealed record SimulatedTelemetrySpec
{
    public int CpuTempC { get; init; } = 48;
    public int CpuFanRpm { get; init; } = 2200;
    public int GpuTempC { get; init; } = 42;
    public int GpuFanRpm { get; init; } = 2000;
    public int Gpu2FanRpm { get; init; } = 0;
    public bool IsAcOnline { get; init; } = true;
    public int BatteryPercent { get; init; } = 88;
    public int RefreshRateHz { get; init; } = 165;
    public IReadOnlyList<int> SupportedRefreshRatesHz { get; init; } = [60, 165];
}

/// <summary>
/// Immutable virtual hardware/firmware profile driving N-Helper's real capability discovery,
/// power mode routing, fan/MUX/battery/backlight/BootLogo paths without touching host hardware.
/// </summary>
internal sealed record SimulationProfile
{
    public string Id { get; init; } = "generic";
    public string ModelName { get; init; } = "Nitro ANV16-41";
    public string SystemFamily { get; init; } = "Nitro";
    public string BiosVersion { get; init; } = "V1.10";
    public NitroSenseGeneration Generation { get; init; } = NitroSenseGeneration.NitroSense4Or5;

    // SMBIOS Type 0xAC / 0xAB / 0xAA
    public byte? GamingInterfaceMajor { get; init; } = 2;
    public byte? GamingInterfaceMinor { get; init; } = 0x60; // 2.96
    public bool OperatingModesListedInSmbios { get; init; } = true;
    public bool LegacyRgbSmbiosFlag { get; init; }
    public bool HasEcLightBars { get; init; }
    public byte? AcSupportFlags { get; init; }
    public IReadOnlyList<AcerHotkeyRecord> HotkeyFunctions { get; init; } = Array.Empty<AcerHotkeyRecord>();

    // APGeAction + Gaming/Battery WMI surface
    public AcerActionFunction ApgeAction { get; init; } = AcerActionFunction.OperatingMode;
    public SupportedProfilesSpec SupportedProfiles { get; init; } = SupportedProfilesSpec.FromBitmap(0x73);
    public bool HasGamingClass { get; init; } = true;
    public string[] GamingMethods { get; init; } = DefaultModernGamingMethods;
    public bool HasBatteryClass { get; init; } = true;
    public string[] BatteryMethods { get; init; } = DefaultBatteryMethods;
    public bool HasActionClass { get; init; } = true;

    // 2024+ EC HID surface
    public bool HasEcHid { get; init; }
    public string? EcHidVersion { get; init; }
    public PowerProfile[] EcHidModes { get; init; } = Array.Empty<PowerProfile>();
    public bool EcHidSupportsBacklight { get; init; }
    public ushort? EcHidBatteryBoost { get; init; }
    public ushort? EcHidAdapter { get; init; }
    public ushort? EcHidModeLimit { get; init; }

    // Keyboard lighting / backlight
    public SimulatedKeyboardBacklightType KeyboardBacklightType { get; init; } = SimulatedKeyboardBacklightType.SingleColorWmi;
    public bool GetGamingKBBacklightReadable { get; init; } = true;
    public bool SetGamingKBBacklightIsArray { get; init; } = true;
    public bool LegacyWmiRgbProtocol { get; init; }
    public byte InitialKeyboardBrightnessByte { get; init; } = 100;
    public int[] KeyboardBrightnessSteps { get; init; } = [0, 25, 50, 75, 100];
    public bool KeyboardTimeoutSupported { get; init; } = true;
    public int InitialKeyboardTimeoutSeconds { get; init; } = 30;
    public int LightingHidZones { get; init; } = 4;
    public bool LightingHidHasLid { get; init; }

    // Custom Boot Logo (SMBIOS 0x0D & WMI misc 0x08)
    public ushort? BootLogoSmbios0D { get; init; }
    public bool BootLogoWmi08Supported { get; init; }
    public bool InitialBootLogoEnabled { get; init; }

    // Battery & USB charging
    public bool SupportsChargeLimit80 { get; init; } = true;
    public bool SupportsBatteryCalibration { get; init; } = true;
    public bool InitialChargeLimit80 { get; init; }
    public bool SupportsUsbCharging { get; init; } = true;

    // Gaming Profile / Misc features
    public bool SupportsWinLock { get; init; } = true;
    public bool WinLockInvertedByte3 { get; init; } = true;
    public bool InitialWinLock { get; init; }
    public bool SupportsLcdOverdrive { get; init; } = true;
    public bool InitialLcdOverdrive { get; init; }
    public bool SupportsBootSound { get; init; } = true;

    // GPU MUX & DDS
    public bool SupportsGpuMux { get; init; }
    public byte GpuMuxMask { get; init; }
    public byte InitialGpuMuxMode { get; init; } = 1;
    public bool SupportsDds { get; init; }

    // Fans
    public ushort FanTopologyMask { get; init; } = 0x0022; // CPU (0x02) + GPU1 (0x20)
    public bool SupportsCustomFans { get; init; } = true;

    // Platform CPU/GPU & Power Plans
    public string CpuVendor { get; init; } = "AMD";
    public string CpuName { get; init; } = "AMD Ryzen 7 8845HS w/ Radeon 780M Graphics";
    public string GpuName { get; init; } = "NVIDIA GeForce RTX 4060 Laptop GPU";
    public bool HasDiscreteNvidiaGpu { get; init; } = true;
    public bool ModernStandbyPowerPlans { get; init; } = true;

    // Initial telemetry, optional seeded settings, provenance note
    public SimulatedTelemetrySpec InitialTelemetry { get; init; } = new();
    public IReadOnlyDictionary<string, object>? SeedSettings { get; init; }
    public string? SourceDescription { get; init; }

    internal static readonly string[] DefaultModernGamingMethods =
    [
        AcerWmiProtocol.GetGamingMiscSetting,
        AcerWmiProtocol.SetGamingMiscSetting,
        AcerWmiProtocol.GetGamingFanBehavior,
        AcerWmiProtocol.SetGamingFanBehavior,
        AcerWmiProtocol.SetGamingFanSpeed,
        AcerWmiProtocol.GetGamingSysInfo,
        AcerWmiProtocol.GetGamingProfile,
        AcerWmiProtocol.SetGamingProfile
    ];

    internal static readonly string[] DefaultModernRgbGamingMethods =
    [
        .. DefaultModernGamingMethods,
        AcerWmiProtocol.GetGamingKBBacklight,
        AcerWmiProtocol.SetGamingKBBacklight,
        AcerWmiProtocol.GetGamingRgbKb,
        AcerWmiProtocol.SetGamingRgbKb,
        AcerWmiProtocol.SetGamingLED
    ];

    internal static readonly string[] DefaultLegacy31RgbGamingMethods =
    [
        AcerWmiProtocol.GetGamingMiscSetting,
        AcerWmiProtocol.SetGamingMiscSetting,
        AcerWmiProtocol.GetGamingFanBehavior,
        AcerWmiProtocol.SetGamingFanBehavior,
        AcerWmiProtocol.SetGamingFanSpeed,
        AcerWmiProtocol.GetGamingSysInfo,
        AcerWmiProtocol.GetGamingProfile,
        AcerWmiProtocol.SetGamingProfile,
        AcerWmiProtocol.SetGamingKBBacklight,
        AcerWmiProtocol.SetGamingRgbKb,
        AcerWmiProtocol.SetGamingLED
    ];

    internal static readonly string[] DefaultBatteryMethods =
    [
        AcerWmiProtocol.SetBatteryHealthControl,
        AcerWmiProtocol.GetBatteryHealthControlStatus
    ];

    /// <summary>
    /// Builds the virtual <see cref="AcerSmbios"/> payload matching this profile's firmware fields.
    /// </summary>
    public AcerSmbios BuildSmbios()
    {
        var records = new List<AcerSmbiosRecord>();

        // KeyboardType (0x08) and KeyboardColor (0x0A)
        switch (KeyboardBacklightType)
        {
            case SimulatedKeyboardBacklightType.SingleColorWmi:
            case SimulatedKeyboardBacklightType.SingleColorWriteOnly:
            case SimulatedKeyboardBacklightType.SingleColorEcHid:
                records.Add(new AcerSmbiosRecord((byte)AcerGamingRecord.KeyboardType, 1));
                records.Add(new AcerSmbiosRecord((byte)AcerGamingRecord.KeyboardColor, 1));
                break;

            case SimulatedKeyboardBacklightType.FourZoneWmiRgb:
                if (!LegacyWmiRgbProtocol)
                {
                    records.Add(new AcerSmbiosRecord((byte)AcerGamingRecord.KeyboardType, 4));
                    records.Add(new AcerSmbiosRecord((byte)AcerGamingRecord.KeyboardColor, 2));
                }
                else if (!LegacyRgbSmbiosFlag)
                {
                    records.Add(new AcerSmbiosRecord((byte)AcerGamingRecord.KeyboardColor, 2));
                }
                break;

            case SimulatedKeyboardBacklightType.LightingHidRgb:
                // KeyboardType == 0 tells WmiKeyboard this is a USB/LightingHID per-key or ENEK controller.
                records.Add(new AcerSmbiosRecord((byte)AcerGamingRecord.KeyboardType, 0));
                records.Add(new AcerSmbiosRecord((byte)AcerGamingRecord.KeyboardColor, 2));
                break;
        }

        if (BootLogoSmbios0D.HasValue)
            records.Add(new AcerSmbiosRecord((byte)AcerGamingRecord.CustomBootLogo, BootLogoSmbios0D.Value));

        if (AcSupportFlags.HasValue)
            records.Add(new AcerSmbiosRecord((byte)AcerGamingRecord.AcSupport, AcSupportFlags.Value));

        if (OperatingModesListedInSmbios)
            records.Add(new AcerSmbiosRecord((byte)AcerGamingRecord.OperatingModes, 1));

        if (HasEcLightBars)
            records.Add(new AcerSmbiosRecord((byte)AcerGamingRecord.LightBar, 1));

        return new AcerSmbios(
            GamingMajor: GamingInterfaceMajor,
            GamingMinor: GamingInterfaceMinor,
            GamingRecords: records,
            HotkeyFunctions: HotkeyFunctions,
            LegacyRgbKeyboard: LegacyRgbSmbiosFlag);
    }

    /// <summary>
    /// Whether WMI <c>GetGamingMiscSetting(0x0B)</c> should answer with a valid power mode code.
    /// </summary>
    public bool SupportsWmiPowerMode0B =>
        HasGamingClass &&
        !HasEcHid &&
        ((SupportedProfiles.StatusOk && SupportedProfiles.Bitmap != 0) ||
         (OperatingModesListedInSmbios &&
          (GamingInterfaceMajor > 2 ||
           (GamingInterfaceMajor == 2 && GamingInterfaceMinor >= 0x56))));

    /// <summary>
    /// Canonical capability signature for deduplicating equivalent firmware archetypes and Markdown reporting.
    /// </summary>
    public string BuildArchetypeKey()
    {
        var ver = GamingInterfaceMajor is { } maj && GamingInterfaceMinor is { } min
            ? string.Create(CultureInfo.InvariantCulture, $"{maj}.{min:D2}")
            : "none";
        var ecModes = HasEcHid
            ? string.Join(",", EcHidModes.Select(m => m.ToString()))
            : "none";
        var kbSteps = KeyboardBrightnessSteps.Length > 0
            ? string.Join("/", KeyboardBrightnessSteps)
            : "none";

        var sb = new StringBuilder(192);
        sb.Append("gen=").Append(Generation)
          .Append("|ver=").Append(ver)
          .Append("|opSmbios=").Append(OperatingModesListedInSmbios ? 1 : 0)
          .Append("|apge=").Append(ApgeAction)
          .Append("|0A=").Append(SupportedProfiles.StatusOk ? $"ok:0x{SupportedProfiles.Bitmap:X2}" : "err")
          .Append("|ecHid=").Append(HasEcHid ? $"{EcHidVersion ?? "?"}[{ecModes}]" : "no")
          .Append("|kb=").Append(KeyboardBacklightType)
          .Append("(arr=").Append(SetGamingKBBacklightIsArray ? 1 : 0)
          .Append(",rd=").Append(GetGamingKBBacklightReadable ? 1 : 0)
          .Append(",leg=").Append(LegacyWmiRgbProtocol ? 1 : 0)
          .Append(",st=").Append(kbSteps)
          .Append(",z=").Append(LightingHidZones)
          .Append(",lid=").Append(LightingHidHasLid ? 1 : 0).Append(')')
          .Append("|logo=").Append(BootLogoSmbios0D?.ToString(CultureInfo.InvariantCulture) ?? "-").Append('/').Append(BootLogoWmi08Supported ? 1 : 0)
          .Append("|bat=").Append(SupportsChargeLimit80 ? 1 : 0).Append(SupportsBatteryCalibration ? 1 : 0).Append(SupportsUsbCharging ? 1 : 0)
          .Append("|wl=").Append(SupportsWinLock ? (WinLockInvertedByte3 ? "inv" : "std") : "no")
          .Append("|od=").Append(SupportsLcdOverdrive ? 1 : 0)
          .Append("|mux=").Append(SupportsGpuMux ? $"0x{GpuMuxMask:X2}" : "no")
          .Append("|dds=").Append(SupportsDds ? 1 : 0)
          .Append("|fans=0x").Append(FanTopologyMask.ToString("X4", CultureInfo.InvariantCulture));
        return sb.ToString();
    }
}
