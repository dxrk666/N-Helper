using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using NHelper.Enums;
using NHelper.Managers;
using NHelper.Ui;

namespace NHelper.Engine;

public enum PreviewHardwareProfile
{
    AmdNitroOrange = 0,
    IntelNitroRgbRed = 1,
    PredatorBlue = 2,
    IgpuOnly = 3
}

public enum PreviewAcerServicesMode
{
    None = 0,
    Running = 1,
    Disabled = 2
}

internal sealed record PreviewHardwareState
{
    public required string ModelName { get; init; }
    public required string CpuName { get; init; }
    public required string GpuName { get; init; }
    public required string IgpuName { get; init; }
    public required bool HasNvidiaGpu { get; init; }
    public required bool IsAdvancedOptimus { get; init; }
    public required bool IsAmdCpu { get; init; }
    public required bool IsIntelCpu { get; init; }
    public required bool IsPredator { get; init; }
    public required IReadOnlyList<int> SupportedRefreshRates { get; init; }
    public required IReadOnlyList<int> KeyboardBrightnessSteps { get; init; }
    public required bool IsRgbKeyboard { get; init; }
    public bool IsWmiRgbKeyboard { get; init; }
    public bool RgbEffectsWritable { get; init; }
    public int RgbZoneCount { get; init; } = AcerKeyboard.DefaultZoneCount;
    public bool RgbPerZoneMode { get; init; }
    public KeyboardEffect CurrentRgbEffect { get; init; } = KeyboardEffect.Static;
    public Color CurrentRgbColor { get; init; } = NTheme.NitroOrangeAccent;
    public Color[]? CurrentRgbZoneColors { get; init; }
    public int RgbBrightness { get; init; } = 100;
    public required bool CoolBoostSupported { get; init; }
    public bool CoolBoostEnabled { get; init; }
    public required bool CalibrationSupported { get; init; }
    public required PowerProfile CurrentProfile { get; init; }
    public AppFanMode CurrentFanMode { get; init; } = AppFanMode.Auto;
    public bool IsAcPower { get; init; } = true;
    public required bool GpuMuxSupported { get; init; }
    public GpuMuxMode CurrentMuxMode { get; init; } = GpuMuxMode.Hybrid;
    public bool WhisperModeEnabled { get; init; }
    public RefreshMode CurrentRefreshMode { get; init; } = RefreshMode.Auto;
    public required int CurrentRefreshHz { get; init; }
    public required bool LcdOverdriveSupported { get; init; }
    public required bool LcdOverdriveEnabled { get; init; }
    public int KeyboardBrightness { get; init; } = 75;
    public bool KeyboardAutoOff { get; init; } = true;
    public bool KeyboardAutoOffSupported { get; init; } = true;
    public bool KeyboardAutoOffRefused { get; init; }
    public string CurrentDtsPreset { get; init; } = "APO4-Automatic";
    public required bool DtsAvailable { get; init; }
    public bool BatteryLimit80Supported { get; init; } = true;
    public bool BatteryLimit80Enabled { get; init; } = true;
    public SystemInfoManager.BatteryHealthInfo? BatteryHealth { get; init; } = new(57488, 55820, 38);
    public bool UsbChargingSupported { get; init; } = true;
    public bool UsbChargingEnabled { get; init; } = true;
    public int UsbChargingFloor { get; init; } = 20;
    public bool KeepAwakeEnabled { get; init; }
    public bool WinKeyLocked { get; init; }
    public bool OverlayEnabled { get; init; }
    public bool OsdToastsEnabled { get; init; } = true;
    public IReadOnlyList<AcerServiceManager.AcerServiceInfo> PreviewAcerServices { get; init; } = Array.Empty<AcerServiceManager.AcerServiceInfo>();
    public required NTelemetrySnapshot Telemetry { get; init; }
}

internal static class PreviewStateFactory
{
    internal static PreviewHardwareState Create(PreviewHardwareProfile profile, bool simulateAcerServices = false) =>
        Create(profile, simulateAcerServices ? PreviewAcerServicesMode.Running : PreviewAcerServicesMode.None);

    internal static PreviewHardwareState Create(PreviewHardwareProfile profile, PreviewAcerServicesMode acerServicesMode)
    {
        var state = profile switch
        {
            PreviewHardwareProfile.IntelNitroRgbRed => new PreviewHardwareState
            {
                ModelName = "Nitro AN515-58",
                CpuName = "Core i7-12700H",
                GpuName = "RTX 3070 Ti",
                IgpuName = "Iris Xe",
                HasNvidiaGpu = true,
                IsAdvancedOptimus = false,
                IsAmdCpu = false,
                IsIntelCpu = true,
                IsPredator = false,
                SupportedRefreshRates = new[] { 60, 144 },
                KeyboardBrightnessSteps = new[] { 0, 25, 50, 75, 100 },
                IsRgbKeyboard = true,
                IsWmiRgbKeyboard = true,
                RgbEffectsWritable = true,
                RgbZoneCount = 4,
                CurrentRgbEffect = KeyboardEffect.Breathing,
                CurrentRgbColor = NTheme.NitroRedAccent,
                CurrentRgbZoneColors = new[]
                {
                    NTheme.NitroRedAccent,
                    NTheme.NitroOrangeAccent,
                    Color.FromArgb(255, 196, 0),
                    Color.FromArgb(214, 43, 255)
                },
                RgbBrightness = 100,
                KeyboardAutoOffSupported = true,
                CoolBoostSupported = true,
                CoolBoostEnabled = true,
                CalibrationSupported = true,
                CurrentProfile = PowerProfile.Performance,
                CurrentMuxMode = GpuMuxMode.Hybrid,
                GpuMuxSupported = true,
                CurrentRefreshHz = 144,
                LcdOverdriveSupported = true,
                LcdOverdriveEnabled = true,
                DtsAvailable = true,
                CurrentDtsPreset = "APO4-Automatic",
                Telemetry = new NTelemetrySnapshot(
                    CpuTempC: 58, CpuWatts: 28.0, CpuClockMhz: 4100, CpuRpm: 2850,
                    GpuTempC: 51, GpuRpm: 2600, GpuSleepingD3: false, GpuWatts: 42.0, GpuLoadPct: 38, GpuClockMhz: 1620,
                    IgpuLoadPct: null, BatteryPct: 80, IsAcPower: true, IsCharging: false, BatteryRateW: 0.0,
                    PawnState: PawnIoDriverState.Running, ActiveAppProfileName: null,
                    CalibrationRunning: false, CalibrationStatusText: null,
                    IntelPl1W: 45, IntelPl2W: 80, IntelAskPl1W: 65, IntelAskPl2W: 115)
            },

            PreviewHardwareProfile.PredatorBlue => new PreviewHardwareState
            {
                ModelName = "Predator PHN16-72",
                CpuName = "Core i9-14900HX",
                GpuName = "RTX 4070",
                IgpuName = "Intel UHD",
                HasNvidiaGpu = true,
                IsAdvancedOptimus = true,
                IsAmdCpu = false,
                IsIntelCpu = true,
                IsPredator = true,
                SupportedRefreshRates = new[] { 60, 240 },
                KeyboardBrightnessSteps = new[] { 0, 25, 50, 75, 100 },
                IsRgbKeyboard = true,
                RgbEffectsWritable = true,
                RgbZoneCount = 4,
                CurrentRgbEffect = KeyboardEffect.Wave,
                CurrentRgbColor = NTheme.PredatorBlueAccent,
                CurrentRgbZoneColors = new[]
                {
                    NTheme.PredatorBlueAccent,
                    Color.FromArgb(0, 212, 255),
                    Color.FromArgb(108, 92, 231),
                    Color.FromArgb(6, 180, 138)
                },
                RgbBrightness = 100,
                KeyboardAutoOffSupported = true,
                CoolBoostSupported = false,
                CalibrationSupported = true,
                CurrentProfile = PowerProfile.Turbo,
                GpuMuxSupported = false,
                CurrentRefreshHz = 240,
                LcdOverdriveSupported = true,
                LcdOverdriveEnabled = true,
                DtsAvailable = true,
                CurrentDtsPreset = "APO4-Game3",
                Telemetry = new NTelemetrySnapshot(
                    CpuTempC: 62, CpuWatts: 48.0, CpuClockMhz: 4700, CpuRpm: 3400,
                    GpuTempC: 57, GpuRpm: 3200, GpuSleepingD3: false, GpuWatts: 88.0, GpuLoadPct: 76, GpuClockMhz: 2340,
                    IgpuLoadPct: null, BatteryPct: 80, IsAcPower: true, IsCharging: false, BatteryRateW: 0.0,
                    PawnState: PawnIoDriverState.Running, ActiveAppProfileName: "Cyberpunk2077.exe",
                    CalibrationRunning: false, CalibrationStatusText: null,
                    IntelPl1W: 55, IntelPl2W: 110, IntelAskPl1W: 90, IntelAskPl2W: 157)
            },

            PreviewHardwareProfile.IgpuOnly => new PreviewHardwareState
            {
                ModelName = "Nitro V 15 (iGPU)",
                CpuName = "Ryzen 5 7535HS",
                GpuName = "Radeon 660M",
                IgpuName = "Radeon 660M",
                HasNvidiaGpu = false,
                IsAdvancedOptimus = false,
                IsAmdCpu = true,
                IsIntelCpu = false,
                IsPredator = false,
                SupportedRefreshRates = new[] { 60 },
                KeyboardBrightnessSteps = new[] { 0, 50, 100 },
                IsRgbKeyboard = false,
                CoolBoostSupported = false,
                CalibrationSupported = false,
                CurrentProfile = PowerProfile.Balanced,
                GpuMuxSupported = false,
                CurrentRefreshHz = 60,
                LcdOverdriveSupported = false,
                LcdOverdriveEnabled = false,
                DtsAvailable = false,
                Telemetry = new NTelemetrySnapshot(
                    CpuTempC: 44, CpuWatts: 9.2, CpuClockMhz: 2950, CpuRpm: 1800,
                    GpuTempC: 0, GpuRpm: 0, GpuSleepingD3: true, GpuWatts: null, GpuLoadPct: null, GpuClockMhz: null,
                    IgpuLoadPct: 12, BatteryPct: 76, IsAcPower: false, IsCharging: false, BatteryRateW: 11.4,
                    PawnState: PawnIoDriverState.NotInstalled, ActiveAppProfileName: null,
                    CalibrationRunning: false, CalibrationStatusText: null)
            },

            _ => new PreviewHardwareState
            {
                ModelName = "Nitro ANV16-41",
                CpuName = "Ryzen 7 8845HS",
                GpuName = "RTX 4050",
                IgpuName = "Radeon 780M",
                HasNvidiaGpu = true,
                IsAdvancedOptimus = false,
                IsAmdCpu = true,
                IsIntelCpu = false,
                IsPredator = false,
                SupportedRefreshRates = new[] { 60, 165 },
                KeyboardBrightnessSteps = new[] { 0, 25, 50, 75, 100 },
                IsRgbKeyboard = false,
                CoolBoostSupported = false,
                CalibrationSupported = true,
                CurrentProfile = PowerProfile.Performance,
                GpuMuxSupported = true,
                CurrentMuxMode = GpuMuxMode.Hybrid,
                CurrentRefreshHz = 165,
                LcdOverdriveSupported = true,
                LcdOverdriveEnabled = true,
                DtsAvailable = true,
                CurrentDtsPreset = "APO4-Game3",
                Telemetry = new NTelemetrySnapshot(
                    CpuTempC: 49, CpuWatts: 13.4, CpuClockMhz: 3820, CpuRpm: 2350,
                    GpuTempC: 45, GpuRpm: 2200, GpuSleepingD3: true, GpuWatts: null, GpuLoadPct: null, GpuClockMhz: null,
                    IgpuLoadPct: 8, BatteryPct: 80, IsAcPower: true, IsCharging: false, BatteryRateW: 0.0,
                    PawnState: PawnIoDriverState.Running, ActiveAppProfileName: null,
                    CalibrationRunning: false, CalibrationStatusText: null,
                    CpuVcoreV: 1.11, PmStapmW: 45.0, PmSlowW: 50.0, PmFastW: 58.0, IgpuVramUsedMb: 420)
            }
        };

        return state with
        {
            IsAcPower = profile != PreviewHardwareProfile.IgpuOnly,
            KeyboardBrightness = state.KeyboardBrightnessSteps.Contains(75) ? 75 : state.KeyboardBrightnessSteps[^1],
            PreviewAcerServices = acerServicesMode switch
            {
                PreviewAcerServicesMode.Running => new AcerServiceManager.AcerServiceInfo[]
                {
                    new("PSSvc", "PredatorSense Service", @"C:\Program Files\Acer\NitroSense Service\PSSvc.exe", "Auto", "Running", false),
                    new("AcerQAAgent", "Quick Access Service", @"C:\Program Files\Acer\Quick Access\QAAgent.exe", "Auto", "Running", false)
                },
                PreviewAcerServicesMode.Disabled => new AcerServiceManager.AcerServiceInfo[]
                {
                    new("PSSvc", "PredatorSense Service", @"C:\Program Files\Acer\NitroSense Service\PSSvc.exe", "Disabled", "Stopped", false),
                    new("AcerQAAgent", "Quick Access Service", @"C:\Program Files\Acer\Quick Access\QAAgent.exe", "Disabled", "Stopped", false)
                },
                _ => Array.Empty<AcerServiceManager.AcerServiceInfo>()
            }
        };
    }

    internal static IReadOnlyList<PowerProfile> GetAllowedModes(PreviewHardwareProfile profile, bool isAc) =>
        profile switch
        {
            PreviewHardwareProfile.IntelNitroRgbRed => isAc
                ? new[] { PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Performance }
                : new[] { PowerProfile.Quiet, PowerProfile.Balanced },
            PreviewHardwareProfile.IgpuOnly => isAc
                ? new[] { PowerProfile.Eco, PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Performance }
                : new[] { PowerProfile.Eco, PowerProfile.Quiet, PowerProfile.Balanced },
            _ => isAc
                ? new[] { PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Performance, PowerProfile.Turbo }
                : new[] { PowerProfile.Eco, PowerProfile.Quiet, PowerProfile.Balanced }
        };
}
