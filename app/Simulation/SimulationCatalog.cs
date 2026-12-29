using System;
using System.Collections.Generic;
using System.Linq;
using NHelper.Enums;
using NHelper.Managers;

namespace NHelper.Simulation;

/// <summary>
/// Built-in deduplicated archetype catalog covering Acer Nitro &amp; Predator firmware generations
/// (Legacy NitroSense 3.0/3.1 WindowsPowerPlan, Transitional 2022 WMI 0x0B, Modern WMI 0x0A,
/// Predator LightingHID 0xFF5A &amp; triple-fan topologies, and 2024+ EC HID).
/// </summary>
internal static class SimulationCatalog
{
    private static readonly AcerHotkeyRecord[] StandardHotkeys =
    [
        new(0x83, 0x00, 0x0002), // Touchpad toggle
        new(0x84, 0x00, 0x0008)  // Backlight auto-off hotkey
    ];

    private static readonly AcerHotkeyRecord[] BacklightOnlyHotkey =
    [
        new(0x84, 0x00, 0x0008)
    ];

    public static SimulationProfile Anv16_41 { get; } = new()
    {
        Id = "anv16-41",
        ModelName = "Nitro ANV16-41",
        SystemFamily = "Nitro",
        BiosVersion = "V1.10",
        Generation = NitroSenseGeneration.NitroSense4Or5,
        GamingInterfaceMajor = 2,
        GamingInterfaceMinor = 0x60, // 2.96
        OperatingModesListedInSmbios = true,
        AcSupportFlags = 0x06,
        HotkeyFunctions = StandardHotkeys,
        ApgeAction = AcerActionFunction.OperatingMode,
        SupportedProfiles = SupportedProfilesSpec.FromProfiles(
            PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Performance, PowerProfile.Turbo, PowerProfile.Eco),
        HasGamingClass = true,
        GamingMethods = SimulationProfile.DefaultModernGamingMethods,
        HasBatteryClass = true,
        BatteryMethods = SimulationProfile.DefaultBatteryMethods,
        HasActionClass = true,
        KeyboardBacklightType = SimulatedKeyboardBacklightType.SingleColorWmi,
        GetGamingKBBacklightReadable = true,
        SetGamingKBBacklightIsArray = false,
        InitialKeyboardBrightnessByte = 100,
        KeyboardBrightnessSteps = [0, 25, 50, 75, 100],
        KeyboardTimeoutSupported = true,
        InitialKeyboardTimeoutSeconds = 30,
        BootLogoSmbios0D = 1,
        BootLogoWmi08Supported = true,
        SupportsChargeLimit80 = true,
        SupportsBatteryCalibration = true,
        SupportsUsbCharging = true,
        SupportsWinLock = true,
        WinLockInvertedByte3 = true,
        SupportsLcdOverdrive = true,
        SupportsBootSound = true,
        SupportsGpuMux = true,
        GpuMuxMask = 0x07,
        InitialGpuMuxMode = 1,
        SupportsDds = true,
        FanTopologyMask = 0x0022, // CPU + GPU1
        SupportsCustomFans = true,
        CpuVendor = "AMD",
        CpuName = "AMD Ryzen 7 8845HS w/ Radeon 780M Graphics",
        GpuName = "NVIDIA GeForce RTX 4060 Laptop GPU",
        HasDiscreteNvidiaGpu = true,
        ModernStandbyPowerPlans = true,
        InitialTelemetry = new SimulatedTelemetrySpec
        {
            CpuTempC = 49, CpuFanRpm = 2200, GpuTempC = 43, GpuFanRpm = 2050,
            IsAcOnline = true, BatteryPercent = 88, RefreshRateHz = 165, SupportedRefreshRatesHz = [60, 165]
        },
        SourceDescription = "Built-in archetype: Nitro V 16 (2024 AMD NS4/5, WMI 0x0A 5-mode, single-color WMI backlight, MUX/DDS, BootLogo)."
    };

    public static SimulationProfile An515_45 { get; } = new()
    {
        Id = "an515-45",
        ModelName = "Nitro AN515-45",
        SystemFamily = "Nitro",
        BiosVersion = "V1.08",
        Generation = NitroSenseGeneration.NitroSense3,
        GamingInterfaceMajor = 2,
        GamingInterfaceMinor = 0x53, // 2.83
        OperatingModesListedInSmbios = false,
        LegacyRgbSmbiosFlag = true,
        HotkeyFunctions = BacklightOnlyHotkey,
        ApgeAction = AcerActionFunction.CoolBoost,
        SupportedProfiles = SupportedProfilesSpec.Unsupported(),
        HasGamingClass = true,
        GamingMethods = SimulationProfile.DefaultLegacy31RgbGamingMethods,
        HasBatteryClass = true,
        BatteryMethods = SimulationProfile.DefaultBatteryMethods,
        HasActionClass = true,
        KeyboardBacklightType = SimulatedKeyboardBacklightType.FourZoneWmiRgb,
        GetGamingKBBacklightReadable = false,
        SetGamingKBBacklightIsArray = true,
        LegacyWmiRgbProtocol = true,
        InitialKeyboardBrightnessByte = 100,
        KeyboardBrightnessSteps = [0, 25, 50, 75, 100],
        KeyboardTimeoutSupported = true,
        InitialKeyboardTimeoutSeconds = 30,
        BootLogoSmbios0D = null,
        BootLogoWmi08Supported = false,
        SupportsChargeLimit80 = true,
        SupportsBatteryCalibration = true,
        SupportsUsbCharging = true,
        SupportsWinLock = true,
        WinLockInvertedByte3 = true,
        SupportsLcdOverdrive = true,
        SupportsBootSound = true,
        SupportsGpuMux = false,
        SupportsDds = false,
        FanTopologyMask = 0x0022,
        SupportsCustomFans = true,
        CpuVendor = "AMD",
        CpuName = "AMD Ryzen 7 5800H with Radeon Graphics",
        GpuName = "NVIDIA GeForce RTX 3060 Laptop GPU",
        HasDiscreteNvidiaGpu = true,
        ModernStandbyPowerPlans = true,
        InitialTelemetry = new SimulatedTelemetrySpec
        {
            CpuTempC = 54, CpuFanRpm = 2400, GpuTempC = 46, GpuFanRpm = 2150,
            IsAcOnline = true, BatteryPercent = 91, RefreshRateHz = 144, SupportedRefreshRatesHz = [60, 144]
        },
        SourceDescription = "Built-in archetype: Nitro 5 AN515-45 (NS3.1 AMD 2.83, CoolBoost + WindowsPowerPlan zero WMI 0x0B, 4-zone legacy WMI RGB writable, no MUX/BootLogo)."
    };

    public static SimulationProfile An515_42 { get; } = new()
    {
        Id = "an515-42",
        ModelName = "Nitro AN515-42",
        SystemFamily = "Nitro",
        BiosVersion = "V1.18",
        Generation = NitroSenseGeneration.NitroSense3,
        GamingInterfaceMajor = 2,
        GamingInterfaceMinor = 0x50, // 2.80
        OperatingModesListedInSmbios = false,
        HotkeyFunctions = BacklightOnlyHotkey,
        ApgeAction = AcerActionFunction.CoolBoost,
        SupportedProfiles = SupportedProfilesSpec.Unsupported(),
        HasGamingClass = true,
        GamingMethods = SimulationProfile.DefaultModernGamingMethods,
        HasBatteryClass = false,
        BatteryMethods = Array.Empty<string>(),
        HasActionClass = true,
        KeyboardBacklightType = SimulatedKeyboardBacklightType.SingleColorWriteOnly,
        GetGamingKBBacklightReadable = false,
        SetGamingKBBacklightIsArray = false,
        InitialKeyboardBrightnessByte = 100,
        KeyboardBrightnessSteps = [0, 100],
        KeyboardTimeoutSupported = true,
        InitialKeyboardTimeoutSeconds = 30,
        BootLogoSmbios0D = null,
        BootLogoWmi08Supported = false,
        SupportsChargeLimit80 = false,
        SupportsBatteryCalibration = false,
        SupportsUsbCharging = false,
        SupportsWinLock = false,
        SupportsLcdOverdrive = false,
        SupportsBootSound = false,
        SupportsGpuMux = false,
        SupportsDds = false,
        FanTopologyMask = 0x0022,
        SupportsCustomFans = true,
        CpuVendor = "AMD",
        CpuName = "AMD Ryzen 5 2500U with Radeon Vega Mobile Gfx",
        GpuName = "AMD Radeon RX 560X",
        HasDiscreteNvidiaGpu = false,
        ModernStandbyPowerPlans = false,
        InitialTelemetry = new SimulatedTelemetrySpec
        {
            CpuTempC = 52, CpuFanRpm = 2300, GpuTempC = 47, GpuFanRpm = 2100,
            IsAcOnline = true, BatteryPercent = 82, RefreshRateHz = 60, SupportedRefreshRatesHz = [60]
        },
        SourceDescription = "Built-in archetype: Legacy 2018 Nitro 5 AN515-42 (NS3 Type=0 AMD 2.80, CoolBoost + classic WindowsPowerPlan, write-only single-color backlight, no BootLogo/WinLock/MUX)."
    };

    public static SimulationProfile An515_58 { get; } = new()
    {
        Id = "an515-58",
        ModelName = "Nitro AN515-58",
        SystemFamily = "Nitro",
        BiosVersion = "V2.10",
        Generation = NitroSenseGeneration.NitroSense3,
        GamingInterfaceMajor = 2,
        GamingInterfaceMinor = 0x56, // 2.86
        OperatingModesListedInSmbios = true,
        HotkeyFunctions = StandardHotkeys,
        ApgeAction = AcerActionFunction.OperatingMode,
        // Real AN515-58 NS3 Type=2 profile reports Quiet / Balanced / Performance via 0x0A/0x0B
        SupportedProfiles = SupportedProfilesSpec.FromProfiles(
            PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Performance),
        HasGamingClass = true,
        GamingMethods = SimulationProfile.DefaultModernRgbGamingMethods,
        HasBatteryClass = true,
        BatteryMethods = SimulationProfile.DefaultBatteryMethods,
        HasActionClass = true,
        KeyboardBacklightType = SimulatedKeyboardBacklightType.FourZoneWmiRgb,
        GetGamingKBBacklightReadable = true,
        SetGamingKBBacklightIsArray = true,
        LegacyWmiRgbProtocol = false,
        InitialKeyboardBrightnessByte = 100,
        KeyboardBrightnessSteps = [0, 25, 50, 75, 100],
        KeyboardTimeoutSupported = true,
        InitialKeyboardTimeoutSeconds = 30,
        BootLogoSmbios0D = null,
        BootLogoWmi08Supported = false,
        SupportsChargeLimit80 = true,
        SupportsBatteryCalibration = true,
        SupportsUsbCharging = true,
        SupportsWinLock = true,
        WinLockInvertedByte3 = true,
        SupportsLcdOverdrive = true,
        SupportsBootSound = true,
        SupportsGpuMux = true,
        GpuMuxMask = 0x03,
        InitialGpuMuxMode = 1,
        SupportsDds = false,
        FanTopologyMask = 0x0022,
        SupportsCustomFans = true,
        CpuVendor = "Intel",
        CpuName = "12th Gen Intel(R) Core(TM) i7-12700H",
        GpuName = "NVIDIA GeForce RTX 3070 Ti Laptop GPU",
        HasDiscreteNvidiaGpu = true,
        ModernStandbyPowerPlans = true,
        InitialTelemetry = new SimulatedTelemetrySpec
        {
            CpuTempC = 55, CpuFanRpm = 2450, GpuTempC = 45, GpuFanRpm = 2200,
            IsAcOnline = true, BatteryPercent = 90, RefreshRateHz = 165, SupportedRefreshRatesHz = [60, 165]
        },
        SourceDescription = "Built-in archetype: Transitional 2022 Nitro 5 AN515-58 (Intel 2.86, WMI 0x0B Quiet/Balanced/Performance no Turbo, 4-zone modern WMI RGB, MUX, no BootLogo)."
    };

    public static SimulationProfile Anv15_41 { get; } = new()
    {
        Id = "anv15-41",
        ModelName = "Nitro ANV15-41",
        SystemFamily = "Nitro",
        BiosVersion = "V1.14",
        Generation = NitroSenseGeneration.NitroSense4Or5,
        GamingInterfaceMajor = 2,
        GamingInterfaceMinor = 0x60, // 2.96
        OperatingModesListedInSmbios = true,
        HotkeyFunctions = StandardHotkeys,
        ApgeAction = AcerActionFunction.OperatingMode,
        SupportedProfiles = SupportedProfilesSpec.FromProfiles(
            PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Performance),
        HasGamingClass = true,
        GamingMethods = SimulationProfile.DefaultModernGamingMethods,
        HasBatteryClass = true,
        BatteryMethods = SimulationProfile.DefaultBatteryMethods,
        HasActionClass = true,
        KeyboardBacklightType = SimulatedKeyboardBacklightType.SingleColorWmi,
        GetGamingKBBacklightReadable = true,
        SetGamingKBBacklightIsArray = false,
        InitialKeyboardBrightnessByte = 100,
        KeyboardBrightnessSteps = [0, 50, 100],
        KeyboardTimeoutSupported = true,
        InitialKeyboardTimeoutSeconds = 30,
        BootLogoSmbios0D = null,
        BootLogoWmi08Supported = false,
        SupportsChargeLimit80 = true,
        SupportsBatteryCalibration = true,
        SupportsUsbCharging = true,
        SupportsWinLock = true,
        WinLockInvertedByte3 = true,
        SupportsLcdOverdrive = false,
        SupportsBootSound = true,
        SupportsGpuMux = false,
        SupportsDds = false,
        FanTopologyMask = 0x0022,
        SupportsCustomFans = true,
        CpuVendor = "AMD",
        CpuName = "AMD Ryzen 5 7535HS with Radeon Graphics",
        GpuName = "NVIDIA GeForce RTX 4050 Laptop GPU",
        HasDiscreteNvidiaGpu = true,
        ModernStandbyPowerPlans = true,
        InitialTelemetry = new SimulatedTelemetrySpec
        {
            CpuTempC = 47, CpuFanRpm = 2100, GpuTempC = 41, GpuFanRpm = 1950,
            IsAcOnline = true, BatteryPercent = 85, RefreshRateHz = 144, SupportedRefreshRatesHz = [60, 144]
        },
        SourceDescription = "Built-in archetype: Budget Nitro V 15 ANV15-41 (AMD 2.96, WMI 0x0A Quiet/Balanced/Performance no Turbo, reduced [0,50,100] WMI backlight, no MUX/BootLogo)."
    };

    public static SimulationProfile An16_41 { get; } = new()
    {
        Id = "an16-41",
        ModelName = "Nitro AN16-41",
        SystemFamily = "Nitro",
        BiosVersion = "V1.22",
        Generation = NitroSenseGeneration.NitroSense4Or5,
        GamingInterfaceMajor = 2,
        GamingInterfaceMinor = 0x60, // 2.96
        OperatingModesListedInSmbios = true,
        AcSupportFlags = 0x06,
        HotkeyFunctions = StandardHotkeys,
        ApgeAction = AcerActionFunction.OperatingMode,
        SupportedProfiles = SupportedProfilesSpec.FromProfiles(
            PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Performance, PowerProfile.Turbo),
        HasGamingClass = true,
        GamingMethods = SimulationProfile.DefaultModernRgbGamingMethods,
        HasBatteryClass = true,
        BatteryMethods = SimulationProfile.DefaultBatteryMethods,
        HasActionClass = true,
        KeyboardBacklightType = SimulatedKeyboardBacklightType.FourZoneWmiRgb,
        GetGamingKBBacklightReadable = true,
        SetGamingKBBacklightIsArray = true,
        LegacyWmiRgbProtocol = false,
        InitialKeyboardBrightnessByte = 100,
        KeyboardBrightnessSteps = [0, 25, 50, 75, 100],
        KeyboardTimeoutSupported = true,
        InitialKeyboardTimeoutSeconds = 30,
        BootLogoSmbios0D = 1,
        BootLogoWmi08Supported = true,
        SupportsChargeLimit80 = true,
        SupportsBatteryCalibration = true,
        SupportsUsbCharging = true,
        SupportsWinLock = true,
        WinLockInvertedByte3 = true,
        SupportsLcdOverdrive = true,
        SupportsBootSound = true,
        SupportsGpuMux = true,
        GpuMuxMask = 0x07,
        InitialGpuMuxMode = 1,
        SupportsDds = true,
        FanTopologyMask = 0x0022,
        SupportsCustomFans = true,
        CpuVendor = "AMD",
        CpuName = "AMD Ryzen 7 7840HS w/ Radeon 780M Graphics",
        GpuName = "NVIDIA GeForce RTX 4070 Laptop GPU",
        HasDiscreteNvidiaGpu = true,
        ModernStandbyPowerPlans = true,
        InitialTelemetry = new SimulatedTelemetrySpec
        {
            CpuTempC = 50, CpuFanRpm = 2250, GpuTempC = 44, GpuFanRpm = 2100,
            IsAcOnline = true, BatteryPercent = 87, RefreshRateHz = 165, SupportedRefreshRatesHz = [60, 165]
        },
        SourceDescription = "Built-in archetype: Nitro 16 AN16-41 (AMD 2.96, WMI 0x0A 4-mode with Turbo, 4-zone modern WMI RGB, MUX/DDS, BootLogo)."
    };

    public static SimulationProfile Ph16_71 { get; } = new()
    {
        Id = "ph16-71",
        ModelName = "Predator PH16-71",
        SystemFamily = "Predator",
        BiosVersion = "V1.16",
        Generation = NitroSenseGeneration.NitroSense4Or5,
        GamingInterfaceMajor = 2,
        GamingInterfaceMinor = 0x60, // 2.96
        OperatingModesListedInSmbios = true,
        HasEcLightBars = true,
        AcSupportFlags = 0x06,
        HotkeyFunctions = StandardHotkeys,
        ApgeAction = AcerActionFunction.OperatingMode,
        SupportedProfiles = SupportedProfilesSpec.FromProfiles(
            PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Performance, PowerProfile.Turbo),
        HasGamingClass = true,
        GamingMethods = SimulationProfile.DefaultModernGamingMethods,
        HasBatteryClass = true,
        BatteryMethods = SimulationProfile.DefaultBatteryMethods,
        HasActionClass = true,
        KeyboardBacklightType = SimulatedKeyboardBacklightType.LightingHidRgb,
        GetGamingKBBacklightReadable = false,
        SetGamingKBBacklightIsArray = false,
        InitialKeyboardBrightnessByte = 100,
        KeyboardBrightnessSteps = [0, 25, 50, 75, 100],
        KeyboardTimeoutSupported = true,
        InitialKeyboardTimeoutSeconds = 30,
        LightingHidZones = 4,
        LightingHidHasLid = true,
        BootLogoSmbios0D = 1,
        BootLogoWmi08Supported = true,
        SupportsChargeLimit80 = true,
        SupportsBatteryCalibration = true,
        SupportsUsbCharging = true,
        SupportsWinLock = true,
        WinLockInvertedByte3 = true,
        SupportsLcdOverdrive = true,
        SupportsBootSound = true,
        SupportsGpuMux = true,
        GpuMuxMask = 0x07,
        InitialGpuMuxMode = 1,
        SupportsDds = true,
        FanTopologyMask = 0x0022,
        SupportsCustomFans = true,
        CpuVendor = "Intel",
        CpuName = "13th Gen Intel(R) Core(TM) i9-13900HX",
        GpuName = "NVIDIA GeForce RTX 4080 Laptop GPU",
        HasDiscreteNvidiaGpu = true,
        ModernStandbyPowerPlans = true,
        InitialTelemetry = new SimulatedTelemetrySpec
        {
            CpuTempC = 56, CpuFanRpm = 2500, GpuTempC = 45, GpuFanRpm = 2300,
            IsAcOnline = true, BatteryPercent = 94, RefreshRateHz = 240, SupportedRefreshRatesHz = [60, 240]
        },
        SourceDescription = "Built-in archetype: Predator Helios 16 PH16-71 (Intel 2.96, WMI 0x0A + Turbo, LightingHID 0xFF5A RGB + lid logo, MUX/DDS, BootLogo)."
    };

    public static SimulationProfile Ptx17_71 { get; } = new()
    {
        Id = "ptx17-71",
        ModelName = "Predator PTX17-71",
        SystemFamily = "Predator",
        BiosVersion = "V1.09",
        Generation = NitroSenseGeneration.NitroSense4Or5,
        GamingInterfaceMajor = 2,
        GamingInterfaceMinor = 0x60, // 2.96
        OperatingModesListedInSmbios = true,
        HasEcLightBars = true,
        AcSupportFlags = 0x06,
        HotkeyFunctions = StandardHotkeys,
        ApgeAction = AcerActionFunction.OperatingMode,
        SupportedProfiles = SupportedProfilesSpec.FromProfiles(
            PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Performance, PowerProfile.Turbo),
        HasGamingClass = true,
        GamingMethods = SimulationProfile.DefaultModernGamingMethods,
        HasBatteryClass = true,
        BatteryMethods = SimulationProfile.DefaultBatteryMethods,
        HasActionClass = true,
        KeyboardBacklightType = SimulatedKeyboardBacklightType.LightingHidRgb,
        GetGamingKBBacklightReadable = false,
        SetGamingKBBacklightIsArray = false,
        InitialKeyboardBrightnessByte = 100,
        KeyboardBrightnessSteps = [0, 25, 50, 75, 100],
        KeyboardTimeoutSupported = true,
        InitialKeyboardTimeoutSeconds = 30,
        LightingHidZones = 4,
        LightingHidHasLid = true,
        BootLogoSmbios0D = 1,
        BootLogoWmi08Supported = true,
        SupportsChargeLimit80 = true,
        SupportsBatteryCalibration = true,
        SupportsUsbCharging = true,
        SupportsWinLock = true,
        WinLockInvertedByte3 = true,
        SupportsLcdOverdrive = true,
        SupportsBootSound = true,
        SupportsGpuMux = true,
        GpuMuxMask = 0x07,
        InitialGpuMuxMode = 1,
        SupportsDds = true,
        FanTopologyMask = 0x0122, // CPU (0x02) + GPU1 (0x20) + GPU2 (0x100)
        SupportsCustomFans = true,
        CpuVendor = "Intel",
        CpuName = "13th Gen Intel(R) Core(TM) i9-13900HX",
        GpuName = "NVIDIA GeForce RTX 4090 Laptop GPU",
        HasDiscreteNvidiaGpu = true,
        ModernStandbyPowerPlans = true,
        InitialTelemetry = new SimulatedTelemetrySpec
        {
            CpuTempC = 58, CpuFanRpm = 2600, GpuTempC = 47, GpuFanRpm = 2350, Gpu2FanRpm = 2250,
            IsAcOnline = true, BatteryPercent = 96, RefreshRateHz = 250, SupportedRefreshRatesHz = [60, 250]
        },
        SourceDescription = "Built-in archetype: Predator Triton X 17 PTX17-71 (Intel 2.96, triple-fan CPU+GPU1+GPU2 topology, LightingHID RGB, MUX/DDS, BootLogo)."
    };

    public static SimulationProfile Ph315_55 { get; } = new()
    {
        Id = "ph315-55",
        ModelName = "Predator PH315-55",
        SystemFamily = "Predator",
        BiosVersion = "V1.12",
        Generation = NitroSenseGeneration.NitroSense4Or5,
        GamingInterfaceMajor = 2,
        GamingInterfaceMinor = 0x5B, // 2.91
        OperatingModesListedInSmbios = true,
        HotkeyFunctions = StandardHotkeys,
        ApgeAction = AcerActionFunction.OperatingMode,
        SupportedProfiles = SupportedProfilesSpec.FromProfiles(
            PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Performance, PowerProfile.Turbo),
        HasGamingClass = true,
        GamingMethods = SimulationProfile.DefaultModernGamingMethods,
        HasBatteryClass = true,
        BatteryMethods = SimulationProfile.DefaultBatteryMethods,
        HasActionClass = true,
        KeyboardBacklightType = SimulatedKeyboardBacklightType.LightingHidRgb,
        GetGamingKBBacklightReadable = false,
        SetGamingKBBacklightIsArray = false,
        InitialKeyboardBrightnessByte = 100,
        KeyboardBrightnessSteps = [0, 25, 50, 75, 100],
        KeyboardTimeoutSupported = true,
        InitialKeyboardTimeoutSeconds = 30,
        LightingHidZones = 4,
        LightingHidHasLid = false,
        BootLogoSmbios0D = 1,
        BootLogoWmi08Supported = true,
        SupportsChargeLimit80 = true,
        SupportsBatteryCalibration = true,
        SupportsUsbCharging = true,
        SupportsWinLock = true,
        WinLockInvertedByte3 = true,
        SupportsLcdOverdrive = true,
        SupportsBootSound = true,
        SupportsGpuMux = true,
        GpuMuxMask = 0x03,
        InitialGpuMuxMode = 1,
        SupportsDds = false,
        FanTopologyMask = 0x0022,
        SupportsCustomFans = true,
        CpuVendor = "Intel",
        CpuName = "12th Gen Intel(R) Core(TM) i7-12700H",
        GpuName = "NVIDIA GeForce RTX 3070 Ti Laptop GPU",
        HasDiscreteNvidiaGpu = true,
        ModernStandbyPowerPlans = true,
        InitialTelemetry = new SimulatedTelemetrySpec
        {
            CpuTempC = 55, CpuFanRpm = 2400, GpuTempC = 45, GpuFanRpm = 2200,
            IsAcOnline = true, BatteryPercent = 92, RefreshRateHz = 165, SupportedRefreshRatesHz = [60, 165]
        },
        SourceDescription = "Built-in archetype: Predator Helios 300 PH315-55 (Intel 2.91, WMI 0x0A + Turbo, LightingHID RGB, CPU PL1/PL2, MUX, BootLogo)."
    };

    public static SimulationProfile An16s_61 { get; } = new()
    {
        Id = "an16s-61",
        ModelName = "Nitro AN16S-61",
        SystemFamily = "Nitro",
        BiosVersion = "V1.05",
        Generation = NitroSenseGeneration.NitroSense4Or5,
        GamingInterfaceMajor = 2,
        GamingInterfaceMinor = 0x60, // 2.96
        OperatingModesListedInSmbios = true,
        AcSupportFlags = 0x0E,
        HotkeyFunctions = StandardHotkeys,
        ApgeAction = AcerActionFunction.OperatingMode,
        SupportedProfiles = SupportedProfilesSpec.FromProfiles(
            PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Performance, PowerProfile.Turbo, PowerProfile.Eco),
        HasGamingClass = true,
        GamingMethods = SimulationProfile.DefaultModernGamingMethods,
        HasBatteryClass = true,
        BatteryMethods = SimulationProfile.DefaultBatteryMethods,
        HasActionClass = true,
        HasEcHid = true,
        EcHidVersion = "0.7",
        EcHidModes = [PowerProfile.Eco, PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Performance, PowerProfile.Turbo],
        EcHidSupportsBacklight = true,
        EcHidBatteryBoost = 1,
        EcHidAdapter = 1,
        EcHidModeLimit = 0,
        KeyboardBacklightType = SimulatedKeyboardBacklightType.SingleColorEcHid,
        GetGamingKBBacklightReadable = false,
        SetGamingKBBacklightIsArray = false,
        InitialKeyboardBrightnessByte = 100,
        KeyboardBrightnessSteps = [0, 25, 50, 75, 100],
        KeyboardTimeoutSupported = true,
        InitialKeyboardTimeoutSeconds = 30,
        BootLogoSmbios0D = 1,
        BootLogoWmi08Supported = true,
        SupportsChargeLimit80 = true,
        SupportsBatteryCalibration = true,
        SupportsUsbCharging = true,
        SupportsWinLock = true,
        WinLockInvertedByte3 = true,
        SupportsLcdOverdrive = true,
        SupportsBootSound = true,
        SupportsGpuMux = true,
        GpuMuxMask = 0x07,
        InitialGpuMuxMode = 1,
        SupportsDds = true,
        FanTopologyMask = 0x0022,
        SupportsCustomFans = true,
        CpuVendor = "AMD",
        CpuName = "AMD Ryzen AI 7 350 w/ Radeon 860M",
        GpuName = "NVIDIA GeForce RTX 5070 Laptop GPU",
        HasDiscreteNvidiaGpu = true,
        ModernStandbyPowerPlans = true,
        InitialTelemetry = new SimulatedTelemetrySpec
        {
            CpuTempC = 46, CpuFanRpm = 2050, GpuTempC = 40, GpuFanRpm = 1900,
            IsAcOnline = true, BatteryPercent = 89, RefreshRateHz = 180, SupportedRefreshRatesHz = [60, 180]
        },
        SourceDescription = "Built-in archetype: Nitro AN16S-61 (2024+ EC HID AMD, PowerModeChannel.EcHid 5-mode, SingleColorEcHid backlight, MUX/DDS, BootLogo)."
    };

    public static IReadOnlyList<SimulationProfile> All { get; } =
    [
        Anv16_41,
        An515_45,
        An515_42,
        An515_58,
        Anv15_41,
        An16_41,
        Ph16_71,
        Ptx17_71,
        Ph315_55,
        An16s_61
    ];

    public static IReadOnlyList<string> GetIds() =>
        All.Select(p => p.Id).ToArray();

    public static bool TryGet(string? idOrModel, out SimulationProfile? profile)
    {
        profile = null;
        if (string.IsNullOrWhiteSpace(idOrModel))
            return false;

        var query = idOrModel.Trim();
        foreach (var candidate in All)
        {
            if (string.Equals(candidate.Id, query, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(candidate.ModelName, query, StringComparison.OrdinalIgnoreCase))
            {
                profile = candidate;
                return true;
            }
        }

        // Fallback partial match on model code (e.g. "ANV16-41" -> "Nitro ANV16-41")
        foreach (var candidate in All)
        {
            if (candidate.ModelName.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                profile = candidate;
                return true;
            }
        }

        return false;
    }
}
