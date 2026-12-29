using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using NHelper.Enums;
using NHelper.Managers;
using NHelper.Simulation;
using Xunit;

namespace NHelper.Tests;

[Collection("AppEventsStatic")]
public sealed class SimulationProfileLoaderTests
{
    // -------------------------------------------------------------------------
    // 1. NitroSenseIniProfileLoader tests (minimal synthetic INI samples only)
    // -------------------------------------------------------------------------

    [Fact]
    public void NitroSenseIni_Ns3Type0_FeatureOnly_ReconstructsLegacyWriteOnlyCoolBoostProfile()
    {
        const string featureIni = """
            [MachineType]
            Type=0
            [YearType]
            Year=2018
            """;

        var profile = NitroSenseIniProfileLoader.ParseNitroSense3Bundle(
            modelName: "Nitro AN515-42",
            featureIniContent: featureIni,
            hwSupportIniContent: null,
            nitroSenseIniContent: null);

        Assert.Equal(NitroSenseGeneration.NitroSense3, profile.Generation);
        Assert.Equal(AcerActionFunction.CoolBoost, profile.ApgeAction);
        Assert.False(profile.SupportedProfiles.StatusOk);
        Assert.Equal((byte)0, profile.SupportedProfiles.Bitmap);
        Assert.Equal(SimulatedKeyboardBacklightType.SingleColorWriteOnly, profile.KeyboardBacklightType);
        Assert.False(profile.GetGamingKBBacklightReadable);
        Assert.Null(profile.BootLogoSmbios0D);
        Assert.False(profile.BootLogoWmi08Supported);
        Assert.False(profile.SupportsWinLock);
    }

    [Fact]
    public void NitroSenseIni_Ns3Type1_ColonDelimitersAndFanDtail_ReconstructsLegacy4ZoneRgbProfile()
    {
        const string featureIni = """
            [MachineType]
            Type=1
            [YearType]
            Year=2021
            """;

        const string hwSupportIni = """
            [LightingType]
            Type:1
            [ZoneDefaultColor]
            Zone1:FF0000
            [KeyboardSetting]
            FUN1:Backlight
            FUN2:Windowskey
            [AdvanceSetting]
            FUN1:LCD
            FUN2:Animation
            [FanDtail]
            Type:1
            """;

        var profile = NitroSenseIniProfileLoader.ParseNitroSense3Bundle(
            modelName: "Nitro AN515-45",
            featureIniContent: featureIni,
            hwSupportIniContent: hwSupportIni,
            nitroSenseIniContent: null);

        Assert.Equal(NitroSenseGeneration.NitroSense3, profile.Generation);
        Assert.Equal(AcerActionFunction.CoolBoost, profile.ApgeAction);
        Assert.False(profile.SupportedProfiles.StatusOk);
        Assert.Equal((byte)0, profile.SupportedProfiles.Bitmap);
        Assert.Equal(SimulatedKeyboardBacklightType.FourZoneWmiRgb, profile.KeyboardBacklightType);
        Assert.True(profile.LegacyWmiRgbProtocol);
        Assert.True(profile.SetGamingKBBacklightIsArray);
        Assert.True(profile.SupportsWinLock);
        Assert.True(profile.SupportsLcdOverdrive);
        Assert.Null(profile.BootLogoSmbios0D);
        Assert.False(profile.BootLogoWmi08Supported);
    }

    [Fact]
    public void NitroSenseIni_Ns3Type2_WithNitroSenseIni_ReconstructsTransitionalWmiProfile()
    {
        const string featureIni = """
            [MachineType]
            Type=2
            [YearType]
            Year=2022
            """;

        const string hwSupportIni = """
            [LightingType]
            Type:1
            [KeyboardSetting]
            FUN1:Backlight
            FUN2:Windowskey
            [AdvanceSetting]
            FUN1:LCD
            FUN2:Animation
            """;

        const string nitroSenseIni = """
            [OC_GPU]
            Count=1
            [PCI\VEN_10DE&DEV_24A0&SUBSYS_159C1025]
            Quiet=0
            Default=1
            Performance=2
            """;

        var profile = NitroSenseIniProfileLoader.ParseNitroSense3Bundle(
            modelName: "Nitro AN515-58",
            featureIniContent: featureIni,
            hwSupportIniContent: hwSupportIni,
            nitroSenseIniContent: nitroSenseIni);

        Assert.Equal(NitroSenseGeneration.NitroSense3, profile.Generation);
        Assert.Equal(AcerActionFunction.OperatingMode, profile.ApgeAction);
        Assert.True(profile.SupportedProfiles.StatusOk);
        Assert.True(HasProfileBit(profile.SupportedProfiles.Bitmap, PowerProfile.Quiet));
        Assert.True(HasProfileBit(profile.SupportedProfiles.Bitmap, PowerProfile.Balanced));
        Assert.True(HasProfileBit(profile.SupportedProfiles.Bitmap, PowerProfile.Performance));
        Assert.False(HasProfileBit(profile.SupportedProfiles.Bitmap, PowerProfile.Turbo));
        Assert.Equal(SimulatedKeyboardBacklightType.FourZoneWmiRgb, profile.KeyboardBacklightType);
        Assert.False(profile.LegacyWmiRgbProtocol);
        Assert.True(profile.SupportsGpuMux);

        using (new SimulationSession(profile))
        {
            Assert.Equal(PowerModeChannel.Wmi, AcerCapabilitiesProvider.Current.PowerModeChannel);
        }
    }

    [Fact]
    public void NitroSenseIni_Ns4NitroV_ReconstructsModernWmiWithTurboEcoMuxAndBootLogo()
    {
        const string ini = """
            [OC_GPU]
            Count=1
            [PCI\VEN_10DE&DEV_28E0&SUBSYS_172E1025]
            Quiet=0
            Balanced=1
            Performance=2
            Turbo=3
            """;

        var profile = NitroSenseIniProfileLoader.ParseSingle(ini, "Nitro ANV16-41");

        Assert.Equal(NitroSenseGeneration.NitroSense4Or5, profile.Generation);
        Assert.Equal(AcerActionFunction.OperatingMode, profile.ApgeAction);
        Assert.True(profile.SupportedProfiles.StatusOk);
        Assert.True(HasProfileBit(profile.SupportedProfiles.Bitmap, PowerProfile.Quiet));
        Assert.True(HasProfileBit(profile.SupportedProfiles.Bitmap, PowerProfile.Balanced));
        Assert.True(HasProfileBit(profile.SupportedProfiles.Bitmap, PowerProfile.Performance));
        Assert.True(HasProfileBit(profile.SupportedProfiles.Bitmap, PowerProfile.Turbo));
        Assert.True(HasProfileBit(profile.SupportedProfiles.Bitmap, PowerProfile.Eco));
        Assert.Equal(SimulatedKeyboardBacklightType.SingleColorWmi, profile.KeyboardBacklightType);
        Assert.True(profile.SupportsGpuMux);
        Assert.True(profile.SupportsDds);
        Assert.Equal((ushort)1, profile.BootLogoSmbios0D);
        Assert.True(profile.BootLogoWmi08Supported);

        using (new SimulationSession(profile))
        {
            Assert.Equal(PowerModeChannel.Wmi, AcerCapabilitiesProvider.Current.PowerModeChannel);
        }
    }

    [Fact]
    public void NitroSenseIni_Ns4Predator_DualGpuFansAndMalformedTrailingUnderscorePciSection()
    {
        const string ini = """
            [FanSupport]
            CPU=1
            GPU=2
            System=0
            [OC_CPU]
            Count=1
            CPUName1=13th Gen Intel(R) Core(TM) i9-13900HX
            [OC_GPU]
            Count=1
            [PCI\VEN_10DE&DEV_2757&SUBSYS_168B1025]_
            Quiet=0
            Default=1
            Extreme=2
            Turbo=3
            """;

        var profile = NitroSenseIniProfileLoader.ParseSingle(ini, "Predator PTX17-71");

        Assert.Equal(NitroSenseGeneration.NitroSense4Or5, profile.Generation);
        Assert.Equal("Predator", profile.SystemFamily);
        Assert.Equal("Intel", profile.CpuVendor);
        Assert.Contains("i9-13900HX", profile.CpuName, StringComparison.Ordinal);

        // Dual-GPU fan topology bit 0x100 plus CPU (0x02) and GPU1 (0x20), System (0x08) unset.
        Assert.NotEqual(0, profile.FanTopologyMask & 0x0100);
        Assert.Equal((ushort)0x0122, profile.FanTopologyMask);

        Assert.True(profile.SupportedProfiles.StatusOk);
        Assert.True(HasProfileBit(profile.SupportedProfiles.Bitmap, PowerProfile.Quiet));
        Assert.True(HasProfileBit(profile.SupportedProfiles.Bitmap, PowerProfile.Balanced));
        Assert.True(HasProfileBit(profile.SupportedProfiles.Bitmap, PowerProfile.Performance));
        Assert.True(HasProfileBit(profile.SupportedProfiles.Bitmap, PowerProfile.Turbo));
        Assert.Equal(SimulatedKeyboardBacklightType.LightingHidRgb, profile.KeyboardBacklightType);
        Assert.Equal((ushort)1, profile.BootLogoSmbios0D);
        Assert.True(profile.BootLogoWmi08Supported);
    }

    [Fact]
    public void NitroSenseIni_ExplicitFeatureFlagOverrides_ApplyCleanly()
    {
        const string overriddenNs4Ini = """
            [OC_GPU]
            Count=1
            [PCI\VEN_10DE&DEV_28E0&SUBSYS_172E1025]
            Quiet=0
            Balanced=1
            Performance=2
            [Features]
            CoolBoost=true
            Turbo=true
            MUX=false
            BootLogo=false
            [Simulation]
            KeyboardType=FourZoneWmiRgb
            BrightnessSteps=0,33,66,100
            """;

        var profile = NitroSenseIniProfileLoader.ParseSingle(overriddenNs4Ini, "Nitro ANV16-41");

        Assert.Equal(AcerActionFunction.CoolBoost, profile.ApgeAction);
        Assert.True(HasProfileBit(profile.SupportedProfiles.Bitmap, PowerProfile.Turbo));
        Assert.False(profile.SupportsGpuMux);
        Assert.False(profile.SupportsDds);
        Assert.Null(profile.BootLogoSmbios0D);
        Assert.False(profile.BootLogoWmi08Supported);
        Assert.Equal(SimulatedKeyboardBacklightType.FourZoneWmiRgb, profile.KeyboardBacklightType);
        Assert.Equal([0, 33, 66, 100], profile.KeyboardBrightnessSteps);

        const string overrideOnlyIni = """
            [Simulation]
            Model=Predator Custom-99
            Generation=NitroSense4Or5
            KeyboardType=LightingHidRgb
            [Features]
            Turbo=false
            MUX=true
            DDS=true
            BootLogo=true
            """;

        var custom = NitroSenseIniProfileLoader.ParseSingle(overrideOnlyIni, "FallbackName");

        Assert.Equal("Predator Custom-99", custom.ModelName);
        Assert.Equal(NitroSenseGeneration.NitroSense4Or5, custom.Generation);
        Assert.Equal(SimulatedKeyboardBacklightType.LightingHidRgb, custom.KeyboardBacklightType);
        Assert.False(HasProfileBit(custom.SupportedProfiles.Bitmap, PowerProfile.Turbo));
        Assert.True(custom.SupportsGpuMux);
        Assert.True(custom.SupportsDds);
        Assert.Equal((ushort)1, custom.BootLogoSmbios0D);
        Assert.True(custom.BootLogoWmi08Supported);
    }

    [Fact]
    public void NitroSenseIni_LoadDirectory_MergesNs3FolderLoadsNs4SkipsNonModelsAndRejectsInLoadFile()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"NHelperSimIniTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            var ns3Dir = Path.Combine(tempRoot, "Nitro AN515-45");
            Directory.CreateDirectory(ns3Dir);

            var featurePath = Path.Combine(ns3Dir, "Feature.ini");
            var hwSupportPath = Path.Combine(ns3Dir, "HW_Support.ini");
            File.WriteAllText(featurePath, "[MachineType]\nType=1\n[YearType]\nYear=2021\n");
            File.WriteAllText(hwSupportPath, "[LightingType]\nType:1\n[KeyboardSetting]\nFUN1:Backlight\nFUN2:Windowskey\n");

            var ns4Path = Path.Combine(tempRoot, "Nitro ANV16-41.ini");
            File.WriteAllText(
                ns4Path,
                "[OC_GPU]\nCount=1\n[PCI\\VEN_10DE&DEV_28E0&SUBSYS_172E1025]\nQuiet=0\nBalanced=1\nPerformance=2\nTurbo=3\n");

            var rgbDevicePath = Path.Combine(tempRoot, "RGBDevice.ini");
            File.WriteAllText(rgbDevicePath, "[RGBDevice]\nCount=1\n");

            var dpsPath = Path.Combine(tempRoot, "DPS.ini");
            File.WriteAllText(dpsPath, "[Predator]\nModel=PH16-71\n");

            var loaded = NitroSenseIniProfileLoader.LoadDirectory(tempRoot);

            Assert.Empty(loaded.Warnings);
            Assert.Equal(2, loaded.Profiles.Count);
            Assert.Equal(2, loaded.SkippedFiles.Count);
            Assert.Contains(loaded.SkippedFiles, p => Path.GetFileName(p).Equals("RGBDevice.ini", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(loaded.SkippedFiles, p => Path.GetFileName(p).Equals("DPS.ini", StringComparison.OrdinalIgnoreCase));

            var ns3Profile = Assert.Single(loaded.Profiles, p => p.ModelName.Equals("Nitro AN515-45", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(NitroSenseGeneration.NitroSense3, ns3Profile.Generation);
            Assert.Equal(SimulatedKeyboardBacklightType.FourZoneWmiRgb, ns3Profile.KeyboardBacklightType);
            Assert.Equal(AcerActionFunction.CoolBoost, ns3Profile.ApgeAction);

            var ns4Profile = Assert.Single(loaded.Profiles, p => p.ModelName.Equals("Nitro ANV16-41", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(NitroSenseGeneration.NitroSense4Or5, ns4Profile.Generation);
            Assert.Equal(SimulatedKeyboardBacklightType.SingleColorWmi, ns4Profile.KeyboardBacklightType);
            Assert.Equal(AcerActionFunction.OperatingMode, ns4Profile.ApgeAction);

            // LoadFile merges NS3 sibling files and explicitly rejects non-model lookup configs.
            var singleNs3 = NitroSenseIniProfileLoader.LoadFile(featurePath);
            Assert.Equal("Nitro AN515-45", singleNs3.ModelName);
            Assert.Equal(SimulatedKeyboardBacklightType.FourZoneWmiRgb, singleNs3.KeyboardBacklightType);

            Assert.Throws<InvalidOperationException>(() => NitroSenseIniProfileLoader.LoadFile(rgbDevicePath));
            Assert.Throws<InvalidOperationException>(() => NitroSenseIniProfileLoader.LoadFile(dpsPath));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    // -------------------------------------------------------------------------
    // 2. DiagnosticZipProfileLoader tests (inline in-memory ZipArchive)
    // -------------------------------------------------------------------------

    [Fact]
    public void DiagnosticZip_An515_45_SelectsLatestLogLinesReconstructsProfileAndPassesSmokeTest()
    {
        var entries = new Dictionary<string, string>
        {
            ["summary.txt"] = """
                Model: Acer Nitro AN515-45
                BIOS: V1.08 (2022-03-14)
                CPU: AMD Ryzen 7 5800H with Radeon Graphics (8C/16T)
                GPU: NVIDIA GeForce RTX 3060 Laptop GPU | 6144 MB
                Acer WMI: gamingClass=True, batteryClass=True, profileBitmap=0
                Boot logo: record 0x0D=absent, misc 0x08=no answer
                Acer telemetry: CPU 54 C / 2400 RPM; GPU 46 C / 2150 RPM
                Battery power: AC=True
                """,
            ["system.json"] = """
                {
                  "computer": { "Model": "Nitro AN515-45" },
                  "bios": { "SMBIOSBIOSVersion": "V1.08" },
                  "cpus": [ { "Name": "AMD Ryzen 7 5800H with Radeon Graphics" } ],
                  "gpus": [ { "Name": "NVIDIA GeForce RTX 3060 Laptop GPU", "CurrentRefreshRate": 144 } ],
                  "batteryPower": { "powerOnline": true },
                  "battery": { "EstimatedChargeRemaining": 91 }
                }
                """,
            ["acer-wmi.json"] = """
                {
                  "gamingClassAvailable": true,
                  "gamingMethods": [
                    "GetGamingMiscSetting", "SetGamingMiscSetting",
                    "GetGamingFanBehavior", "SetGamingFanBehavior", "SetGamingFanSpeed",
                    "GetGamingSysInfo", "GetGamingProfile", "SetGamingProfile",
                    "SetGamingKBBacklight", "SetGamingRgbKb", "SetGamingLED"
                  ],
                  "batteryClassAvailable": true,
                  "batteryMethods": [
                    "SetBatteryHealthControl", "GetBatteryHealthControlStatus"
                  ],
                  "supportedProfiles": { "raw": 1, "statusOk": false, "bitmap": 0 },
                  "telemetry": {
                    "cpuTemperatureC": 54,
                    "cpuFanRpm": 2400,
                    "gpuTemperatureC": 46,
                    "gpuFanRpm": 2150
                  }
                }
                """,
            ["lighting-sync.json"] = """
                {
                  "keyboard": "Wmi",
                  "effectsWritable": true,
                  "rgbBrightness": 75
                }
                """,
            ["nhelper-settings.json"] = """
                {
                  "Theme": "Light",
                  "AccentColor": "#FF6B00",
                  "LastPowerMode": "Balanced",
                  "RgbBrightness": 75
                }
                """,
            ["logs/nhelper.log"] = """
                2026-01-01 10:00:00 [INF] Capabilities: model Nitro AN515-45 [Nitro] (V1.00); channel Wmi; ec hid absent; wmi modes [Quiet, Balanced, Performance, Turbo]; apge action OperatingMode; gaming interface 2.96; operating modes listed; keyboard colour 1; legacy rgb no; hotkey functions 2
                2026-01-01 10:00:01 [INF] Keyboard: LightingHID 0xFF5A discovered (zones=4, lid=True)
                2026-03-10 12:00:00 [INF] Capabilities: model Nitro AN515-45 [Nitro] (V1.08); channel WindowsPowerPlan; ec hid absent; wmi modes []; apge action CoolBoost; gaming interface 2.83; operating modes not listed; keyboard colour 2; legacy rgb yes; hotkey functions 1
                2026-03-10 12:00:01 [INF] Keyboard: WMI 4-zone lighting (protocol=legacy-3.1, record unreadable, effect record writable)
                """
        };

        using var archive = CreateInMemoryZip(entries);
        var profile = DiagnosticZipProfileLoader.LoadArchive(archive, "NHelper-Diagnostics-AN515-45-synthetic.zip");

        Assert.Equal("Nitro AN515-45", profile.ModelName);
        Assert.Equal("V1.08", profile.BiosVersion);
        Assert.Equal(NitroSenseGeneration.NitroSense3, profile.Generation);
        Assert.Equal(AcerActionFunction.CoolBoost, profile.ApgeAction);
        Assert.False(profile.SupportedProfiles.StatusOk);
        Assert.Equal((byte)0, profile.SupportedProfiles.Bitmap);
        Assert.Equal(SimulatedKeyboardBacklightType.FourZoneWmiRgb, profile.KeyboardBacklightType);
        Assert.True(profile.LegacyWmiRgbProtocol);
        Assert.True(profile.SetGamingKBBacklightIsArray);
        Assert.False(profile.GetGamingKBBacklightReadable);
        Assert.Equal((byte)75, profile.InitialKeyboardBrightnessByte);
        Assert.Null(profile.BootLogoSmbios0D);
        Assert.False(profile.BootLogoWmi08Supported);

        Assert.Equal(54, profile.InitialTelemetry.CpuTempC);
        Assert.Equal(2400, profile.InitialTelemetry.CpuFanRpm);
        Assert.Equal(46, profile.InitialTelemetry.GpuTempC);
        Assert.Equal(2150, profile.InitialTelemetry.GpuFanRpm);
        Assert.True(profile.InitialTelemetry.IsAcOnline);
        Assert.Equal(91, profile.InitialTelemetry.BatteryPercent);
        Assert.Equal(144, profile.InitialTelemetry.RefreshRateHz);

        Assert.NotNull(profile.SeedSettings);
        Assert.Equal("Light", profile.SeedSettings!["Theme"]);
        Assert.Equal("#FF6B00", profile.SeedSettings["AccentColor"]);
        Assert.Equal("Balanced", profile.SeedSettings["LastPowerMode"]);
        Assert.Equal(75, profile.SeedSettings["RgbBrightness"]);

        // End-to-end smoke test of the reconstructed AN515-45 ZIP profile.
        var smoke = SimulationSmokeRunner.SmokeTestProfile(profile);
        Assert.True(smoke.Passed, $"Reconstructed AN515-45 ZIP smoke failed: {string.Join(" | ", smoke.Failures)}");
        Assert.Empty(smoke.Failures);
        Assert.Equal(PowerModeChannel.WindowsPowerPlan, smoke.Channel);
        Assert.Equal(0, smoke.Wmi0BWrites);
        Assert.True(smoke.PowerPlanWrites > 0);
        Assert.True(smoke.RowA1bVisible);
        Assert.False(smoke.BootLogoSupported);
        Assert.False(smoke.BootLogoUiEnabled);
    }

    [Fact]
    public void DiagnosticZip_ModernAnv16_41_AndEcHid_DetectsChannelsBootLogoAndSingleColorKeyboard()
    {
        // 1. Modern WMI Nitro V 16 (ANV16-41)
        var wmiEntries = new Dictionary<string, string>
        {
            ["summary.txt"] = """
                Model: Acer Nitro ANV16-41
                BIOS: V1.10 (2024-06-01)
                CPU: AMD Ryzen 7 8845HS w/ Radeon 780M Graphics (8C/16T)
                GPU: NVIDIA GeForce RTX 4060 Laptop GPU | 8192 MB
                Acer WMI: gamingClass=True, batteryClass=True, profileBitmap=0x73
                Boot logo: record 0x0D=1, misc 0x08=1
                Acer telemetry: CPU 49 C / 2200 RPM; GPU 43 C / 2050 RPM
                Battery power: AC=True
                """,
            ["acer-wmi.json"] = """
                {
                  "gamingClassAvailable": true,
                  "batteryClassAvailable": true,
                  "supportedProfiles": { "raw": 29440, "statusOk": true, "bitmap": 115 }
                }
                """,
            ["lighting-sync.json"] = """
                {
                  "keyboard": "none",
                  "effectsWritable": false
                }
                """,
            ["logs/nhelper.log"] = """
                2026-03-10 12:00:00 [INF] Capabilities: model Nitro ANV16-41 [Nitro] (V1.10); channel Wmi; ec hid absent; wmi modes [Quiet, Balanced, Performance, Turbo, Eco]; apge action OperatingMode; gaming interface 2.96; operating modes listed; keyboard colour 1; legacy rgb no; hotkey functions 2
                """
        };

        using (var wmiArchive = CreateInMemoryZip(wmiEntries))
        {
            var wmiProfile = DiagnosticZipProfileLoader.LoadArchive(wmiArchive, "synthetic-anv16-41.zip");

            Assert.Equal("Nitro ANV16-41", wmiProfile.ModelName);
            Assert.Equal(NitroSenseGeneration.NitroSense4Or5, wmiProfile.Generation);
            Assert.False(wmiProfile.HasEcHid);
            Assert.True(wmiProfile.SupportsWmiPowerMode0B);
            Assert.True(wmiProfile.SupportedProfiles.StatusOk);
            Assert.Equal((byte)0x73, wmiProfile.SupportedProfiles.Bitmap);
            Assert.Equal(SimulatedKeyboardBacklightType.SingleColorWmi, wmiProfile.KeyboardBacklightType);
            Assert.Equal((ushort)1, wmiProfile.BootLogoSmbios0D);
            Assert.True(wmiProfile.BootLogoWmi08Supported);
            Assert.True(wmiProfile.InitialBootLogoEnabled);
        }

        // 2. Modern 2024+ EC HID model (AN16S-61)
        var ecHidEntries = new Dictionary<string, string>
        {
            ["summary.txt"] = """
                Model: Acer Nitro AN16S-61
                BIOS: V1.05 (2025-02-10)
                CPU: AMD Ryzen AI 7 350 w/ Radeon 860M (8C/16T)
                GPU: NVIDIA GeForce RTX 5070 Laptop GPU | 8192 MB
                Acer WMI: gamingClass=True, batteryClass=True, profileBitmap=0x73
                Boot logo: record 0x0D=1, misc 0x08=1
                Acer telemetry: CPU 46 C / 2050 RPM; GPU 40 C / 1900 RPM
                Battery power: AC=True
                """,
            ["lighting-sync.json"] = """
                {
                  "keyboard": "none",
                  "effectsWritable": false
                }
                """,
            ["logs/nhelper.log"] = """
                2026-03-10 12:00:00 [INF] Capabilities: model Nitro AN16S-61 [Nitro] (V1.05); channel EcHid; ec hid "0.7" modes [Eco, Quiet, Balanced, Performance, Turbo]; ec power boost 1 adapter 1 limit 0; apge action OperatingMode; gaming interface 2.96; operating modes listed; keyboard colour 1; legacy rgb no; hotkey functions 2
                """
        };

        using (var ecArchive = CreateInMemoryZip(ecHidEntries))
        {
            var ecProfile = DiagnosticZipProfileLoader.LoadArchive(ecArchive, "synthetic-an16s-61.zip");

            Assert.Equal("Nitro AN16S-61", ecProfile.ModelName);
            Assert.Equal(NitroSenseGeneration.NitroSense4Or5, ecProfile.Generation);
            Assert.True(ecProfile.HasEcHid);
            Assert.Equal("0.7", ecProfile.EcHidVersion);
            Assert.Contains(PowerProfile.Eco, ecProfile.EcHidModes);
            Assert.Contains(PowerProfile.Quiet, ecProfile.EcHidModes);
            Assert.Contains(PowerProfile.Balanced, ecProfile.EcHidModes);
            Assert.Contains(PowerProfile.Performance, ecProfile.EcHidModes);
            Assert.Contains(PowerProfile.Turbo, ecProfile.EcHidModes);
            Assert.Equal(SimulatedKeyboardBacklightType.SingleColorEcHid, ecProfile.KeyboardBacklightType);
            Assert.Equal((ushort)1, ecProfile.BootLogoSmbios0D);
            Assert.True(ecProfile.BootLogoWmi08Supported);
            Assert.True(ecProfile.InitialBootLogoEnabled);
        }
    }

    [Fact]
    public void DiagnosticZip_MinimalPartialArchive_FallsBackGracefullyWithoutExceptions()
    {
        var partialEntries = new Dictionary<string, string>
        {
            ["summary.txt"] = """
                Model: Acer Nitro ANV15-41
                BIOS: V1.14 (2024-04-01)
                CPU: AMD Ryzen 5 7535HS with Radeon Graphics (6C/12T)
                GPU: NVIDIA GeForce RTX 4050 Laptop GPU | 6144 MB
                Acer telemetry: CPU 47 C / 2100 RPM; GPU 41 C / 1950 RPM
                Battery power: AC=True
                """,
            ["acer-wmi.json"] = """
                {
                  "gamingClassAvailable": true,
                  "batteryClassAvailable": true,
                  "supportedProfiles": { "raw": 4864, "statusOk": true, "bitmap": 19 }
                }
                """
        };

        using var archive = CreateInMemoryZip(partialEntries);
        var profile = DiagnosticZipProfileLoader.LoadArchive(archive, "minimal-partial.zip");

        Assert.Equal("Nitro ANV15-41", profile.ModelName);
        Assert.Equal("V1.14", profile.BiosVersion);
        Assert.True(profile.SupportedProfiles.StatusOk);
        Assert.Equal((byte)0x13, profile.SupportedProfiles.Bitmap);
        Assert.Equal(47, profile.InitialTelemetry.CpuTempC);
        Assert.Equal(2100, profile.InitialTelemetry.CpuFanRpm);
        Assert.Equal(41, profile.InitialTelemetry.GpuTempC);
        Assert.Equal(1950, profile.InitialTelemetry.GpuFanRpm);
        Assert.Null(profile.SeedSettings);
    }

    [Fact]
    public void BuildArchetypeKey_CollapsesCpuVendorAndPlatformFlags_PreservesHardwareAxes()
    {
        var amdAn515 = SimulationCatalog.An515_45;
        var intelSibling = amdAn515 with
        {
            Id = "an515-55",
            ModelName = "Nitro AN515-55",
            CpuVendor = "Intel",
            CpuName = "Intel Core i5-10300H",
            HasDiscreteNvidiaGpu = false,
            ModernStandbyPowerPlans = false
        };

        Assert.Equal(amdAn515.BuildArchetypeKey(), intelSibling.BuildArchetypeKey());
        Assert.NotEqual(
            SimulationCatalog.Ph16_71.BuildArchetypeKey(),
            SimulationCatalog.Ptx17_71.BuildArchetypeKey());
    }

    [Fact]
    public void CatalogAndIniLoader_ProduceMatchingArchetypeKeys_ForAlignedModels()
    {
        var an515_42 = NitroSenseIniProfileLoader.ParseNitroSense3Bundle(
            "Nitro AN515-42",
            "[MachineType]\nType=0\n[YearType]\nYear=2018\n",
            null);
        Assert.Equal(SimulationCatalog.An515_42.BuildArchetypeKey(), an515_42.BuildArchetypeKey());

        var an515_45 = NitroSenseIniProfileLoader.ParseNitroSense3Bundle(
            "Nitro AN515-45",
            "[MachineType]\nType=1\n[YearType]\nYear=2021\n",
            "[LightingType]\nType:1\n[KeyboardSetting]\nFUN1:Backlight\nFUN2:Windowskey\n[AdvanceSetting]\nFUN1:LCD\nFUN2:Animation\n");
        Assert.Equal(SimulationCatalog.An515_45.BuildArchetypeKey(), an515_45.BuildArchetypeKey());

        var an515_58 = NitroSenseIniProfileLoader.ParseNitroSense3Bundle(
            "Nitro AN515-58",
            "[MachineType]\nType=2\n[YearType]\nYear=2022\n",
            "[LightingType]\nType:1\n[KeyboardSetting]\nFUN1:Backlight\nFUN2:Windowskey\n[AdvanceSetting]\nFUN1:LCD\nFUN2:Animation\n",
            "[PCI\\VEN_10DE&DEV_24A0&SUBSYS_159E1025]\nQuiet=0\nDefault=1\nPerformance=2\n");
        Assert.Equal(SimulationCatalog.An515_58.BuildArchetypeKey(), an515_58.BuildArchetypeKey());

        var anv15_41 = NitroSenseIniProfileLoader.ParseSingle(
            "[OC_GPU]\nCount=1\n[PCI\\VEN_10DE&DEV_28E0&SUBSYS_172E1025]\nQuiet=0\nDefault=1\nPerformance=2\n",
            "Nitro ANV15-41");
        Assert.Equal(SimulationCatalog.Anv15_41.BuildArchetypeKey(), anv15_41.BuildArchetypeKey());

        var anv16_41 = NitroSenseIniProfileLoader.ParseSingle(
            "[OC_GPU]\nCount=1\n[PCI\\VEN_10DE&DEV_28E0&SUBSYS_172E1025]\nQuiet=0\nBalanced=1\nPerformance=2\nTurbo=3\n",
            "Nitro ANV16-41");
        Assert.Equal(SimulationCatalog.Anv16_41.BuildArchetypeKey(), anv16_41.BuildArchetypeKey());

        var an16_41 = NitroSenseIniProfileLoader.ParseSingle(
            "[OC_GPU]\nCount=1\n[PCI\\VEN_10DE&DEV_28E0&SUBSYS_172E1025]\nQuiet=0\nDefault=1\nExtreme=2\nTurbo=3\n",
            "Nitro AN16-41");
        Assert.Equal(SimulationCatalog.An16_41.BuildArchetypeKey(), an16_41.BuildArchetypeKey());

        var ph16_71 = NitroSenseIniProfileLoader.ParseSingle(
            "[OC_GPU]\nCount=1\n[PCI\\VEN_10DE&DEV_2757&SUBSYS_168B1025]\nQuiet=0\nDefault=1\nExtreme=2\nTurbo=3\n",
            "Predator PH16-71");
        Assert.Equal(SimulationCatalog.Ph16_71.BuildArchetypeKey(), ph16_71.BuildArchetypeKey());

        var ph315_55 = NitroSenseIniProfileLoader.ParseSingle(
            "[OC_GPU]\nCount=1\n[PCI\\VEN_10DE&DEV_24A0&SUBSYS_159C1025]\nQuiet=0\nDefault=1\nExtreme=2\nTurbo=3\n",
            "Predator PH315-55");
        Assert.Equal(SimulationCatalog.Ph315_55.BuildArchetypeKey(), ph315_55.BuildArchetypeKey());

        var ptx17_71 = NitroSenseIniProfileLoader.ParseSingle(
            "[FanSupport]\nCPU=1\nGPU=2\nSystem=0\n[OC_GPU]\nCount=1\n[PCI\\VEN_10DE&DEV_2757&SUBSYS_168B1025]\nQuiet=0\nDefault=1\nExtreme=2\nTurbo=3\n",
            "Predator PTX17-71");
        Assert.Equal(SimulationCatalog.Ptx17_71.BuildArchetypeKey(), ptx17_71.BuildArchetypeKey());
    }

    private static bool HasProfileBit(byte bitmap, PowerProfile profile) =>
        (bitmap & (1 << (int)profile)) != 0;

    private static ZipArchive CreateInMemoryZip(IReadOnlyDictionary<string, string> entries)
    {
        var ms = new MemoryStream();
        using (var writer = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var kv in entries)
            {
                var entry = writer.CreateEntry(kv.Key);
                using var stream = entry.Open();
                var bytes = Encoding.UTF8.GetBytes(kv.Value);
                stream.Write(bytes, 0, bytes.Length);
            }
        }

        ms.Position = 0;
        return new ZipArchive(ms, ZipArchiveMode.Read, leaveOpen: false);
    }
}
