using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using NHelper.Enums;
using NHelper.Managers;

namespace NHelper.Simulation;

/// <summary>
/// Reconstructs a faithful <see cref="SimulationProfile"/> from an N-Helper Diagnostics ZIP bundle
/// (<c>summary.txt</c>, <c>system.json</c>, <c>acer-wmi.json</c>, <c>lighting-sync.json</c>,
/// <c>nhelper-settings.json</c>, and <c>logs/nhelper.log</c> / rotated <c>logs/nhelper.1.log</c>).
/// All entries are optional and reconciled gracefully when absent.
/// </summary>
internal static class DiagnosticZipProfileLoader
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

    private static readonly Regex RotatedLogRegex = new(
        @"(?:^|/)nhelper\.(\d+)\.log$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex SummaryTelemetryRegex = new(
        @"CPU\s+([^/\r\n]+?)\s*C\s*/\s*([^;\r\n]+?)\s*RPM;\s*GPU\s+([^/\r\n]+?)\s*C\s*/\s*([^\r\n]+?)\s*RPM",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex BootLogoRecordRegex = new(
        @"record\s+0x0D\s*=\s*([^,\r\n]+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex BootLogoMiscRegex = new(
        @"misc\s+0x08\s*=\s*([^,\r\n]+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex ModelBiosTailRegex = new(
        @"^(?<rest>.+?)\s*\((?<bios>[^()]+)\)\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex BracketFamilyTailRegex = new(
        @"^(?<model>.+?)\s*\[(?<family>[^\[\]]+)\]\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex ParenFamilyTailRegex = new(
        @"^(?<model>.+?)\s*\((?<family>[^()]+)\)\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex EcHidSegmentRegex = new(
        @"^ec\s+hid\s+""?(?<ver>[^""\s]+)""?\s+modes\s*\[(?<modes>[^\]]*)\]",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex WmiModesSegmentRegex = new(
        @"^wmi\s+modes\s*\[(?<modes>[^\]]*)\]",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex AcSupportHexRegex = new(
        @"0x(?<hex>[0-9A-Fa-f]+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex LightingHidZonesRegex = new(
        @"\bzones\s*=\s*(\d+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex LightingHidLidRegex = new(
        @"\blid\s*=\s*(True|False)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex WmiKeyboardHeaderRegex = new(
        @"Keyboard:\s*WMI\s+(\d+)-zone\s+lighting\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex WmiKeyboardProtocolRegex = new(
        @"protocol\s*=\s*(legacy-3\.1|modern)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex WmiKeyboardRecordRegex = new(
        @"\brecord\s+(unreadable|[0-9A-Fa-f]{2,})",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex WmiKeyboardEffectRegex = new(
        @"effect\s+record\s+(writable|not\s+writable)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex BrightnessStepsRegex = new(
        @"Keyboard:\s*brightness\s+steps\s+are\s*\[([0-9,\s]+)\]",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>Loads an N-Helper diagnostic ZIP file from disk into a <see cref="SimulationProfile"/>.</summary>
    public static SimulationProfile LoadZip(string zipPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(zipPath);
        if (!File.Exists(zipPath))
            throw new FileNotFoundException($"Diagnostic ZIP file not found: {zipPath}", zipPath);

        using var archive = ZipFile.OpenRead(zipPath);
        return LoadArchive(archive, sourceDescription: Path.GetFullPath(zipPath));
    }

    /// <summary>Loads an in-memory or open <see cref="ZipArchive"/> into a <see cref="SimulationProfile"/>.</summary>
    public static SimulationProfile LoadArchive(ZipArchive archive, string? sourceDescription = null)
    {
        ArgumentNullException.ThrowIfNull(archive);

        var summary = ParseSummaryTxt(FindEntry(archive, "summary.txt"));
        var system = ParseSystemJson(FindEntry(archive, "system.json"));
        var acerWmi = ParseAcerWmiJson(FindEntry(archive, "acer-wmi.json"));
        var lightingSync = ParseLightingSyncJson(FindEntry(archive, "lighting-sync.json"));
        var seedSettings = ParseSettingsJson(FindEntry(archive, "nhelper-settings.json"));
        var logs = ParseLogs(archive);

        return Reconcile(summary, system, acerWmi, lightingSync, seedSettings, logs, sourceDescription);
    }

    // -------------------------------------------------------------------------
    // Reconciliation Engine
    // -------------------------------------------------------------------------

    private static SimulationProfile Reconcile(
        SummaryData summary,
        SystemData system,
        AcerWmiData acerWmi,
        LightingSyncData lightingSync,
        Dictionary<string, object>? seedSettings,
        LogData logs,
        string? sourceDescription)
    {
        // 1. Machine identity
        var modelName = FirstNonEmpty(system.Model, logs.Model, summary.Model) ?? "Unknown Acer Model";
        var familyDefaults = NitroSenseIniProfileLoader.ClassifyNs4ModelFamily(modelName);
        var systemFamily = FirstNonEmpty(logs.SystemFamily, familyDefaults.SystemFamily)
            ?? NitroSenseIniProfileLoader.InferSystemFamily(modelName);
        var biosVersion = FirstNonEmpty(system.BiosVersion, logs.BiosVersion, summary.BiosVersion) ?? "V1.00";

        // 2. WMI class presence & methods
        var hasGamingClass = acerWmi.GamingClassAvailable ?? summary.GamingClass ?? true;
        var hasBatteryClass = acerWmi.BatteryClassAvailable ?? summary.BatteryClass ?? true;
        var observedGamingMethods = acerWmi.GamingMethods is { Length: > 0 } gm ? gm : null;
        var observedBatteryMethods = acerWmi.BatteryMethods is { Length: > 0 } bm ? bm : null;

        // 3. EC HID surface
        var hasEcHid = logs.HasEcHid ?? string.Equals(logs.Channel, "EcHid", StringComparison.OrdinalIgnoreCase);
        var ecHidVersion = hasEcHid ? (logs.EcHidVersion ?? "0.7") : null;
        var ecHidModes = hasEcHid
            ? (logs.EcHidModes is { Length: > 0 } em
                ? em
                : [PowerProfile.Eco, PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Performance, PowerProfile.Turbo])
            : Array.Empty<PowerProfile>();

        // 4. SupportedProfiles (0x0A) — acer-wmi.json > Capabilities log > summary.txt
        SupportedProfilesSpec supportedProfiles;
        if (acerWmi.SupportedProfiles != null)
        {
            supportedProfiles = acerWmi.SupportedProfiles;
        }
        else if (logs.WmiModes is { Length: > 0 } wmiLogModes)
        {
            supportedProfiles = SupportedProfilesSpec.FromProfiles(wmiLogModes);
        }
        else if (logs.HasCapabilitiesLine &&
                 (string.Equals(logs.Channel, "WindowsPowerPlan", StringComparison.OrdinalIgnoreCase) ||
                  logs.ApgeAction == AcerActionFunction.CoolBoost ||
                  (logs.WmiModes != null && logs.WmiModes.Length == 0 && logs.OperatingModesListed == false)))
        {
            supportedProfiles = SupportedProfilesSpec.Unsupported();
        }
        else if (summary.ProfileBitmap.HasValue)
        {
            supportedProfiles = summary.ProfileBitmap.Value != 0
                ? SupportedProfilesSpec.FromBitmap(summary.ProfileBitmap.Value)
                : SupportedProfilesSpec.Unsupported();
        }
        else if (hasEcHid)
        {
            supportedProfiles = SupportedProfilesSpec.FromProfiles(ecHidModes);
        }
        else
        {
            supportedProfiles = SupportedProfilesSpec.FromProfiles(
                PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Performance);
        }

        // 5. APGeAction
        AcerActionFunction apgeAction;
        if (logs.ApgeAction.HasValue)
        {
            apgeAction = logs.ApgeAction.Value;
        }
        else if (hasEcHid || (supportedProfiles.StatusOk && supportedProfiles.Bitmap != 0))
        {
            apgeAction = AcerActionFunction.OperatingMode;
        }
        else
        {
            apgeAction = AcerActionFunction.CoolBoost;
        }

        // 6. SMBIOS gaming interface version, operating modes, legacy RGB, light bars, hotkeys
        byte? gamingMajor;
        byte? gamingMinor;
        if (logs.GamingInterfaceObserved)
        {
            gamingMajor = logs.GamingInterfaceMajor;
            gamingMinor = logs.GamingInterfaceMinor;
        }
        else if (apgeAction == AcerActionFunction.CoolBoost ||
                 (!hasEcHid && !supportedProfiles.StatusOk))
        {
            gamingMajor = 2;
            gamingMinor = 0x53; // 2.83 legacy
        }
        else
        {
            gamingMajor = 2;
            gamingMinor = 0x60; // 2.96 modern
        }

        var isLegacyGamingVersion = !(gamingMajor > 2 || (gamingMajor == 2 && gamingMinor >= 0x56));

        var operatingModesListed = logs.OperatingModesListed
            ?? (hasEcHid || (supportedProfiles.StatusOk && supportedProfiles.Bitmap != 0) ||
                apgeAction == AcerActionFunction.OperatingMode);

        var hasEcLightBars = logs.HasEcLightBars ?? false;
        var acSupportFlags = logs.AcSupportFlags;

        // 7. Keyboard lighting & backlight reconciliation
        // Precedence: latest Keyboard: log > lighting-sync.json > Capabilities: log > gamingMethods/family defaults
        var kbType = SimulatedKeyboardBacklightType.SingleColorWmi;
        var kbReadable = true;
        var kbEffectsWritable = false;
        var legacyWmiRgb = false;
        var lightingHidZones = 4;
        var lightingHidHasLid = false;
        byte initialKbBrightness = 100;

        if (logs.KeyboardKind == LogKeyboardKind.LightingHid)
        {
            kbType = SimulatedKeyboardBacklightType.LightingHidRgb;
            lightingHidZones = logs.LightingHidZones ?? 4;
            lightingHidHasLid = logs.LightingHidHasLid ?? false;
            kbReadable = false;
            kbEffectsWritable = false;
            legacyWmiRgb = false;
        }
        else if (logs.KeyboardKind == LogKeyboardKind.WmiZoned)
        {
            kbType = SimulatedKeyboardBacklightType.FourZoneWmiRgb;
            legacyWmiRgb = logs.WmiLegacyProtocol ?? isLegacyGamingVersion;
            kbReadable = logs.WmiBacklightReadable ?? !legacyWmiRgb;
            kbEffectsWritable = logs.WmiEffectsWritable ?? lightingSync.EffectsWritable ?? true;
            if (logs.WmiRecordBrightnessByte.HasValue)
                initialKbBrightness = logs.WmiRecordBrightnessByte.Value;
        }
        else if (string.Equals(lightingSync.Keyboard, "Enek", StringComparison.OrdinalIgnoreCase))
        {
            kbType = SimulatedKeyboardBacklightType.LightingHidRgb;
            lightingHidZones = 4;
            lightingHidHasLid = familyDefaults.LightingHidHasLid;
            kbReadable = false;
            kbEffectsWritable = false;
            legacyWmiRgb = false;
        }
        else if (string.Equals(lightingSync.Keyboard, "Wmi", StringComparison.OrdinalIgnoreCase))
        {
            kbType = SimulatedKeyboardBacklightType.FourZoneWmiRgb;
            var hasGetRgbMethod = observedGamingMethods != null &&
                observedGamingMethods.Contains(AcerWmiProtocol.GetGamingRgbKb, StringComparer.OrdinalIgnoreCase);
            var hasGetBlMethod = observedGamingMethods != null &&
                observedGamingMethods.Contains(AcerWmiProtocol.GetGamingKBBacklight, StringComparer.OrdinalIgnoreCase);

            legacyWmiRgb = isLegacyGamingVersion || logs.LegacyRgbSmbios == true ||
                           (observedGamingMethods != null && !hasGetRgbMethod);
            kbReadable = observedGamingMethods != null ? hasGetBlMethod : !legacyWmiRgb;
            kbEffectsWritable = lightingSync.EffectsWritable ?? true;
        }
        else
        {
            // lighting-sync.json said "none" or was absent; infer from Capabilities log / EC HID / methods
            if (logs.LegacyRgbSmbios == true || logs.KeyboardColor == 2)
            {
                var hasWmiRgbMethods = observedGamingMethods != null &&
                    observedGamingMethods.Contains(AcerWmiProtocol.SetGamingRgbKb, StringComparer.OrdinalIgnoreCase);
                if (hasWmiRgbMethods || logs.LegacyRgbSmbios == true)
                {
                    kbType = SimulatedKeyboardBacklightType.FourZoneWmiRgb;
                    legacyWmiRgb = isLegacyGamingVersion || logs.LegacyRgbSmbios == true;
                    kbReadable = observedGamingMethods != null
                        ? observedGamingMethods.Contains(AcerWmiProtocol.GetGamingKBBacklight, StringComparer.OrdinalIgnoreCase)
                        : !legacyWmiRgb;
                    kbEffectsWritable = lightingSync.EffectsWritable ?? true;
                }
                else
                {
                    kbType = SimulatedKeyboardBacklightType.LightingHidRgb;
                    lightingHidZones = 4;
                    lightingHidHasLid = familyDefaults.LightingHidHasLid;
                    kbReadable = false;
                    kbEffectsWritable = false;
                }
            }
            else if (hasEcHid)
            {
                kbType = SimulatedKeyboardBacklightType.SingleColorEcHid;
                kbReadable = false;
                kbEffectsWritable = false;
            }
            else if (logs.BrightnessStepsFirmwareDoesNotReport)
            {
                kbType = SimulatedKeyboardBacklightType.SingleColorWriteOnly;
                kbReadable = false;
                kbEffectsWritable = false;
            }
            else if (logs.KeyboardColor == 1)
            {
                kbType = SimulatedKeyboardBacklightType.SingleColorWmi;
                kbReadable = true;
                kbEffectsWritable = false;
            }
            else if (string.Equals(lightingSync.Keyboard, "none", StringComparison.OrdinalIgnoreCase))
            {
                // Keep single-color default unless the model family had no backlight
                kbType = familyDefaults.KeyboardType is SimulatedKeyboardBacklightType.FourZoneWmiRgb or SimulatedKeyboardBacklightType.LightingHidRgb
                    ? SimulatedKeyboardBacklightType.SingleColorWmi
                    : familyDefaults.KeyboardType;
                kbReadable = kbType == SimulatedKeyboardBacklightType.SingleColorWmi;
                kbEffectsWritable = false;
            }
            else
            {
                kbType = familyDefaults.KeyboardType;
                kbReadable = familyDefaults.BacklightReadable;
                kbEffectsWritable = familyDefaults.EffectsWritable;
                lightingHidZones = familyDefaults.LightingHidZones;
                lightingHidHasLid = familyDefaults.LightingHidHasLid;
            }
        }

        // Apply lighting-sync.json rgbBrightness & effectsWritable if observed
        if (lightingSync.RgbBrightness is >= 0 and <= 100)
            initialKbBrightness = (byte)lightingSync.RgbBrightness.Value;

        if (lightingSync.EffectsWritable.HasValue &&
            kbType == SimulatedKeyboardBacklightType.FourZoneWmiRgb &&
            logs.WmiEffectsWritable is null)
        {
            kbEffectsWritable = lightingSync.EffectsWritable.Value;
        }

        var legacyRgbSmbiosFlag = logs.LegacyRgbSmbios ?? (kbType == SimulatedKeyboardBacklightType.FourZoneWmiRgb && legacyWmiRgb);

        var kbSteps = logs.BrightnessSteps is { Length: >= 2 } logSteps
            ? logSteps
            : ParseStepsFromSettings(seedSettings)
              ?? (kbType == SimulatedKeyboardBacklightType.SingleColorWriteOnly
                  ? [0, 100]
                  : familyDefaults.BrightnessSteps);

        // 8. Generation classification (NS3 vs NS4/5)
        var isNs3 = apgeAction == AcerActionFunction.CoolBoost ||
                    isLegacyGamingVersion ||
                    legacyRgbSmbiosFlag ||
                    legacyWmiRgb ||
                    string.Equals(logs.Channel, "WindowsPowerPlan", StringComparison.OrdinalIgnoreCase) ||
                    (!hasEcHid && !supportedProfiles.StatusOk && !operatingModesListed);

        var generation = isNs3
            ? NitroSenseGeneration.NitroSense3
            : NitroSenseGeneration.NitroSense4Or5;

        // 9. Gaming & Battery methods (prefer real observed methods from acer-wmi.json)
        var gamingMethods = observedGamingMethods
            ?? NitroSenseIniProfileLoader.SelectGamingMethods(kbType, legacyWmiRgb, kbReadable);
        var batteryMethods = observedBatteryMethods
            ?? (hasBatteryClass ? SimulationProfile.DefaultBatteryMethods : Array.Empty<string>());

        // 10. Boot Logo (exact observed values from summary.txt when present)
        ushort? bootLogoSmbios0D;
        bool bootLogoWmi08Supported;
        bool initialBootLogoEnabled;
        if (summary.BootLogoObserved)
        {
            bootLogoSmbios0D = summary.BootLogoSmbios0D;
            bootLogoWmi08Supported = summary.BootLogoWmi08Supported;
            initialBootLogoEnabled = summary.InitialBootLogoEnabled;
        }
        else if (isNs3)
        {
            bootLogoSmbios0D = null;
            bootLogoWmi08Supported = false;
            initialBootLogoEnabled = false;
        }
        else
        {
            bootLogoSmbios0D = familyDefaults.BootLogoSmbios0D;
            bootLogoWmi08Supported = familyDefaults.BootLogoWmi08Supported;
            initialBootLogoEnabled = false;
        }

        // 11. Hotkeys
        IReadOnlyList<AcerHotkeyRecord> hotkeys;
        if (logs.HotkeyFunctionCount.HasValue)
        {
            hotkeys = logs.HotkeyFunctionCount.Value switch
            {
                >= 2 => StandardHotkeys,
                1 => BacklightOnlyHotkey,
                _ => Array.Empty<AcerHotkeyRecord>()
            };
        }
        else
        {
            hotkeys = isNs3 ? BacklightOnlyHotkey : StandardHotkeys;
        }

        // 12. Fans, MUX, Battery, CPU/GPU, Telemetry
        ushort fanTopologyMask = 0x0022; // CPU (0x02) + GPU1 (0x20)
        if (acerWmi.Gpu2FanRpm is > 0)
            fanTopologyMask |= 0x0100; // GPU2 fan

        var supportsChargeLimit80 = hasBatteryClass &&
            (batteryMethods.Length == 0 ||
             batteryMethods.Contains(AcerWmiProtocol.SetBatteryHealthControl, StringComparer.OrdinalIgnoreCase));
        var supportsBatteryCalibration = supportsChargeLimit80;

        var supportsGpuMux = !isNs3 && familyDefaults.SupportsGpuMux;
        var gpuMuxMask = supportsGpuMux ? familyDefaults.GpuMuxMask : (byte)0;
        var supportsDds = supportsGpuMux && familyDefaults.SupportsDds;

        var cpuName = FirstNonEmpty(system.CpuName, summary.CpuName) ?? "Unknown Processor";
        var cpuVendor = NitroSenseIniProfileLoader.InferCpuVendorFromModelOrName(cpuName, modelName);

        var hasDiscreteNvidia = system.HasDiscreteNvidiaGpu ?? summary.HasDiscreteNvidiaGpu ?? true;
        var gpuName = FirstNonEmpty(system.GpuName, summary.GpuName)
            ?? (hasDiscreteNvidia ? "NVIDIA GeForce Laptop GPU" : "Integrated Graphics");

        var cpuTemp = acerWmi.CpuTempC ?? summary.CpuTempC ?? 48;
        var cpuFanRpm = acerWmi.CpuFanRpm ?? summary.CpuFanRpm ?? 2200;
        var gpuTemp = acerWmi.GpuTempC ?? summary.GpuTempC ?? 42;
        var gpuFanRpm = acerWmi.GpuFanRpm ?? summary.GpuFanRpm ?? 2000;
        var gpu2FanRpm = acerWmi.Gpu2FanRpm ?? 0;
        var isAcOnline = system.PowerOnline ?? summary.PowerOnline ?? true;
        var batteryPercent = system.BatteryPercent is >= 0 and <= 100 ? system.BatteryPercent.Value : 88;
        var refreshRateHz = system.RefreshRateHz is > 0 ? system.RefreshRateHz.Value : 144;
        var supportedRefreshRates = refreshRateHz > 60 ? new[] { 60, refreshRateHz } : new[] { refreshRateHz };

        var telemetry = new SimulatedTelemetrySpec
        {
            CpuTempC = cpuTemp,
            CpuFanRpm = cpuFanRpm,
            GpuTempC = gpuTemp,
            GpuFanRpm = gpuFanRpm,
            Gpu2FanRpm = gpu2FanRpm,
            IsAcOnline = isAcOnline,
            BatteryPercent = batteryPercent,
            RefreshRateHz = refreshRateHz,
            SupportedRefreshRatesHz = supportedRefreshRates
        };

        return new SimulationProfile
        {
            Id = NitroSenseIniProfileLoader.SlugifyId(modelName),
            ModelName = modelName,
            SystemFamily = systemFamily,
            BiosVersion = biosVersion,
            Generation = generation,
            GamingInterfaceMajor = gamingMajor,
            GamingInterfaceMinor = gamingMinor,
            OperatingModesListedInSmbios = operatingModesListed,
            LegacyRgbSmbiosFlag = legacyRgbSmbiosFlag,
            HasEcLightBars = hasEcLightBars,
            AcSupportFlags = acSupportFlags,
            HotkeyFunctions = hotkeys,
            ApgeAction = apgeAction,
            SupportedProfiles = supportedProfiles,
            HasGamingClass = hasGamingClass,
            GamingMethods = gamingMethods,
            HasBatteryClass = hasBatteryClass,
            BatteryMethods = batteryMethods,
            HasActionClass = hasGamingClass,
            HasEcHid = hasEcHid,
            EcHidVersion = ecHidVersion,
            EcHidModes = ecHidModes,
            EcHidSupportsBacklight = hasEcHid && kbType == SimulatedKeyboardBacklightType.SingleColorEcHid,
            EcHidBatteryBoost = logs.EcHidBatteryBoost ?? (hasEcHid ? (ushort)1 : null),
            EcHidAdapter = logs.EcHidAdapter ?? (hasEcHid ? (ushort)1 : null),
            EcHidModeLimit = logs.EcHidModeLimit ?? (hasEcHid ? (ushort)0 : null),
            KeyboardBacklightType = kbType,
            GetGamingKBBacklightReadable = kbReadable,
            SetGamingKBBacklightIsArray = kbEffectsWritable,
            LegacyWmiRgbProtocol = legacyWmiRgb,
            InitialKeyboardBrightnessByte = initialKbBrightness,
            KeyboardBrightnessSteps = kbSteps,
            KeyboardTimeoutSupported = true,
            InitialKeyboardTimeoutSeconds = 30,
            LightingHidZones = lightingHidZones,
            LightingHidHasLid = lightingHidHasLid,
            BootLogoSmbios0D = bootLogoSmbios0D,
            BootLogoWmi08Supported = bootLogoWmi08Supported,
            InitialBootLogoEnabled = initialBootLogoEnabled,
            SupportsChargeLimit80 = supportsChargeLimit80,
            SupportsBatteryCalibration = supportsBatteryCalibration,
            SupportsUsbCharging = hasGamingClass,
            SupportsWinLock = hasGamingClass,
            WinLockInvertedByte3 = true,
            SupportsLcdOverdrive = hasGamingClass && (!isNs3 || gamingMinor is null or >= 0x53),
            SupportsBootSound = hasGamingClass && (!isNs3 || gamingMinor is null or >= 0x53),
            SupportsGpuMux = supportsGpuMux,
            GpuMuxMask = gpuMuxMask,
            InitialGpuMuxMode = 1,
            SupportsDds = supportsDds,
            FanTopologyMask = fanTopologyMask,
            SupportsCustomFans = hasGamingClass,
            CpuVendor = cpuVendor,
            CpuName = cpuName,
            GpuName = gpuName,
            HasDiscreteNvidiaGpu = hasDiscreteNvidia,
            ModernStandbyPowerPlans = true,
            InitialTelemetry = telemetry,
            SeedSettings = seedSettings is { Count: > 0 } ? seedSettings : null,
            SourceDescription = sourceDescription ?? $"Diagnostic ZIP: {modelName}"
        };
    }

    // -------------------------------------------------------------------------
    // 1. summary.txt Parser
    // -------------------------------------------------------------------------

    private sealed class SummaryData
    {
        public string? Model;
        public string? BiosVersion;
        public string? CpuName;
        public string? GpuName;
        public bool? HasDiscreteNvidiaGpu;
        public bool? GamingClass;
        public bool? BatteryClass;
        public byte? ProfileBitmap;
        public bool BootLogoObserved;
        public ushort? BootLogoSmbios0D;
        public bool BootLogoWmi08Supported;
        public bool InitialBootLogoEnabled;
        public int? CpuTempC;
        public int? CpuFanRpm;
        public int? GpuTempC;
        public int? GpuFanRpm;
        public bool? PowerOnline;
    }

    private static SummaryData ParseSummaryTxt(ZipArchiveEntry? entry)
    {
        var data = new SummaryData();
        if (entry == null) return data;

        var text = ReadEntryText(entry);
        if (string.IsNullOrWhiteSpace(text)) return data;

        var gpus = new List<string>();
        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } rawLine)
        {
            var line = rawLine.Trim();
            if (line.Length == 0) continue;

            if (TryStripPrefix(line, "Model:", out var modelRaw))
            {
                var cleaned = StripAcerManufacturerPrefix(modelRaw);
                if (!IsNa(cleaned)) data.Model = cleaned;
            }
            else if (TryStripPrefix(line, "BIOS:", out var biosRaw))
            {
                var parenIdx = biosRaw.IndexOf('(');
                var version = (parenIdx > 0 ? biosRaw[..parenIdx] : biosRaw).Trim();
                if (!IsNa(version)) data.BiosVersion = version;
            }
            else if (TryStripPrefix(line, "CPU:", out var cpuRaw))
            {
                var parenIdx = cpuRaw.IndexOf(" (", StringComparison.Ordinal);
                var name = (parenIdx > 0 ? cpuRaw[..parenIdx] : cpuRaw).Trim();
                if (!IsNa(name)) data.CpuName = name;
            }
            else if (TryStripPrefix(line, "GPU:", out var gpuRaw))
            {
                var pipeIdx = gpuRaw.IndexOf('|');
                var name = (pipeIdx > 0 ? gpuRaw[..pipeIdx] : gpuRaw).Trim();
                if (!IsNa(name)) gpus.Add(name);
            }
            else if (TryStripPrefix(line, "Acer WMI:", out var wmiRaw))
            {
                foreach (var pair in wmiRaw.Split(',', StringSplitOptions.RemoveEmptyEntries))
                {
                    var eq = pair.IndexOf('=');
                    if (eq <= 0) continue;
                    var k = pair[..eq].Trim();
                    var v = pair[(eq + 1)..].Trim();

                    if (k.Equals("gamingClass", StringComparison.OrdinalIgnoreCase) &&
                        bool.TryParse(v, out var gc))
                    {
                        data.GamingClass = gc;
                    }
                    else if (k.Equals("batteryClass", StringComparison.OrdinalIgnoreCase) &&
                             bool.TryParse(v, out var bc))
                    {
                        data.BatteryClass = bc;
                    }
                    else if (k.Equals("profileBitmap", StringComparison.OrdinalIgnoreCase) &&
                             TryParseByteFlexible(v, out var bmp))
                    {
                        data.ProfileBitmap = bmp;
                    }
                }
            }
            else if (TryStripPrefix(line, "Boot logo:", out var bootLogoRaw))
            {
                data.BootLogoObserved = true;

                var recMatch = BootLogoRecordRegex.Match(bootLogoRaw);
                if (recMatch.Success)
                {
                    var recVal = recMatch.Groups[1].Value.Trim();
                    if (recVal.Equals("absent", StringComparison.OrdinalIgnoreCase) ||
                        recVal.Equals("0", StringComparison.Ordinal) ||
                        IsNa(recVal))
                    {
                        data.BootLogoSmbios0D = null;
                    }
                    else if (ushort.TryParse(recVal, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedRec) &&
                             parsedRec > 0)
                    {
                        data.BootLogoSmbios0D = parsedRec;
                    }
                }

                var miscMatch = BootLogoMiscRegex.Match(bootLogoRaw);
                if (miscMatch.Success)
                {
                    var miscVal = miscMatch.Groups[1].Value.Trim();
                    if (miscVal.Equals("0", StringComparison.Ordinal))
                    {
                        data.BootLogoWmi08Supported = true;
                        data.InitialBootLogoEnabled = false;
                    }
                    else if (miscVal.Equals("1", StringComparison.Ordinal))
                    {
                        data.BootLogoWmi08Supported = true;
                        data.InitialBootLogoEnabled = true;
                    }
                    else
                    {
                        data.BootLogoWmi08Supported = false;
                        data.InitialBootLogoEnabled = false;
                    }
                }
            }
            else if (TryStripPrefix(line, "Acer telemetry:", out var telRaw))
            {
                var telMatch = SummaryTelemetryRegex.Match(telRaw);
                if (telMatch.Success)
                {
                    if (int.TryParse(telMatch.Groups[1].Value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var ct))
                        data.CpuTempC = ct;
                    if (int.TryParse(telMatch.Groups[2].Value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var cr))
                        data.CpuFanRpm = cr;
                    if (int.TryParse(telMatch.Groups[3].Value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var gt))
                        data.GpuTempC = gt;
                    if (int.TryParse(telMatch.Groups[4].Value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var gr))
                        data.GpuFanRpm = gr;
                }
            }
            else if (TryStripPrefix(line, "Battery power:", out var bpRaw))
            {
                foreach (var pair in bpRaw.Split(',', StringSplitOptions.RemoveEmptyEntries))
                {
                    var eq = pair.IndexOf('=');
                    if (eq <= 0) continue;
                    var k = pair[..eq].Trim();
                    var v = pair[(eq + 1)..].Trim();
                    if (k.Equals("AC", StringComparison.OrdinalIgnoreCase) && bool.TryParse(v, out var ac))
                        data.PowerOnline = ac;
                }
            }
        }

        if (gpus.Count > 0)
        {
            var nvidia = gpus.FirstOrDefault(g => g.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase));
            data.HasDiscreteNvidiaGpu = nvidia != null;
            data.GpuName = nvidia ?? gpus[0];
        }

        return data;
    }

    // -------------------------------------------------------------------------
    // 2. system.json Parser
    // -------------------------------------------------------------------------

    private sealed class SystemData
    {
        public string? Model;
        public string? BiosVersion;
        public string? CpuName;
        public string? GpuName;
        public bool? HasDiscreteNvidiaGpu;
        public bool? PowerOnline;
        public int? BatteryPercent;
        public int? RefreshRateHz;
    }

    private static SystemData ParseSystemJson(ZipArchiveEntry? entry)
    {
        var data = new SystemData();
        if (entry == null) return data;

        using var doc = TryParseJson(entry);
        if (doc == null || doc.RootElement.ValueKind != JsonValueKind.Object) return data;
        var root = doc.RootElement;

        if (TryGetPropertyIgnoreCase(root, "computer", out var computer) && computer.ValueKind == JsonValueKind.Object)
        {
            var model = TryReadString(computer, "Model");
            if (!IsNa(model)) data.Model = model;
        }

        if (TryGetPropertyIgnoreCase(root, "bios", out var bios) && bios.ValueKind == JsonValueKind.Object)
        {
            var ver = TryReadString(bios, "SMBIOSBIOSVersion");
            if (!IsNa(ver)) data.BiosVersion = ver;
        }

        if (TryGetPropertyIgnoreCase(root, "cpus", out var cpus) &&
            cpus.ValueKind == JsonValueKind.Array &&
            cpus.GetArrayLength() > 0)
        {
            var cpu0 = cpus[0];
            if (cpu0.ValueKind == JsonValueKind.Object)
            {
                var cpuName = TryReadString(cpu0, "Name");
                if (!IsNa(cpuName)) data.CpuName = cpuName;
            }
        }

        if (TryGetPropertyIgnoreCase(root, "gpus", out var gpus) && gpus.ValueKind == JsonValueKind.Array)
        {
            string? firstGpu = null;
            string? nvidiaGpu = null;
            int maxHz = 0;

            foreach (var gpu in gpus.EnumerateArray())
            {
                if (gpu.ValueKind != JsonValueKind.Object) continue;
                var name = TryReadString(gpu, "Name");
                if (!IsNa(name))
                {
                    firstGpu ??= name;
                    if (nvidiaGpu == null && name!.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase))
                        nvidiaGpu = name;
                }

                if (TryReadInt(gpu, "CurrentRefreshRate") is { } hz && hz > maxHz)
                    maxHz = hz;
            }

            if (firstGpu != null)
            {
                data.HasDiscreteNvidiaGpu = nvidiaGpu != null;
                data.GpuName = nvidiaGpu ?? firstGpu;
            }

            if (maxHz > 0)
                data.RefreshRateHz = maxHz;
        }

        if (TryGetPropertyIgnoreCase(root, "batteryPower", out var bp) && bp.ValueKind == JsonValueKind.Object)
            data.PowerOnline = TryReadBool(bp, "powerOnline");

        if (TryGetPropertyIgnoreCase(root, "battery", out var bat) && bat.ValueKind == JsonValueKind.Object)
            data.BatteryPercent = TryReadInt(bat, "EstimatedChargeRemaining");

        return data;
    }

    // -------------------------------------------------------------------------
    // 3. acer-wmi.json Parser
    // -------------------------------------------------------------------------

    private sealed class AcerWmiData
    {
        public bool? GamingClassAvailable;
        public string[]? GamingMethods;
        public bool? BatteryClassAvailable;
        public string[]? BatteryMethods;
        public SupportedProfilesSpec? SupportedProfiles;
        public int? CpuTempC;
        public int? CpuFanRpm;
        public int? GpuTempC;
        public int? GpuFanRpm;
        public int? Gpu2FanRpm;
    }

    private static AcerWmiData ParseAcerWmiJson(ZipArchiveEntry? entry)
    {
        var data = new AcerWmiData();
        if (entry == null) return data;

        using var doc = TryParseJson(entry);
        if (doc == null || doc.RootElement.ValueKind != JsonValueKind.Object) return data;
        var root = doc.RootElement;

        data.GamingClassAvailable = TryReadBool(root, "gamingClassAvailable");
        data.GamingMethods = TryReadStringArray(root, "gamingMethods");
        data.BatteryClassAvailable = TryReadBool(root, "batteryClassAvailable");
        data.BatteryMethods = TryReadStringArray(root, "batteryMethods");

        if (TryGetPropertyIgnoreCase(root, "supportedProfiles", out var sp) && sp.ValueKind == JsonValueKind.Object)
        {
            var raw = TryReadUInt64(sp, "raw");
            var statusOk = TryReadBool(sp, "statusOk");
            var bitmapInt = TryReadInt(sp, "bitmap");

            if (statusOk.HasValue || raw.HasValue || bitmapInt.HasValue)
            {
                var ok = statusOk ?? (raw.HasValue ? (raw.Value & AcerWmiProtocol.ByteMask) == 0 : (bitmapInt ?? 0) != 0);
                if (!ok)
                {
                    data.SupportedProfiles = SupportedProfilesSpec.Unsupported(raw ?? 1UL);
                }
                else
                {
                    var bmp = bitmapInt.HasValue
                        ? (byte)Math.Clamp(bitmapInt.Value, 0, 255)
                        : (raw.HasValue ? (byte)((raw.Value >> 8) & 0xFF) : (byte)0);
                    var effectiveRaw = raw ?? ((ulong)bmp << 8);
                    data.SupportedProfiles = new SupportedProfilesSpec(effectiveRaw, StatusOk: true, Bitmap: bmp);
                }
            }
        }

        if (TryGetPropertyIgnoreCase(root, "telemetry", out var tel) && tel.ValueKind == JsonValueKind.Object)
        {
            data.CpuTempC = TryReadInt(tel, "cpuTemperatureC");
            data.CpuFanRpm = TryReadInt(tel, "cpuFanRpm");
            data.GpuTempC = TryReadInt(tel, "gpuTemperatureC");
            data.GpuFanRpm = TryReadInt(tel, "gpuFanRpm");
        }

        if (TryGetPropertyIgnoreCase(root, "sensorProbes", out var probes) && probes.ValueKind == JsonValueKind.Object)
        {
            var gpu2 = TryReadInt(probes, "gpu2FanRpmValue");
            if (gpu2 is > 0)
                data.Gpu2FanRpm = gpu2;

            data.CpuFanRpm ??= TryReadInt(probes, "cpuFanRpmValue");
            data.GpuFanRpm ??= TryReadInt(probes, "gpuFanRpmValue");
        }

        return data;
    }

    // -------------------------------------------------------------------------
    // 4. lighting-sync.json Parser
    // -------------------------------------------------------------------------

    private sealed class LightingSyncData
    {
        public string? Keyboard;
        public bool? EffectsWritable;
        public int? RgbBrightness;
    }

    private static LightingSyncData ParseLightingSyncJson(ZipArchiveEntry? entry)
    {
        var data = new LightingSyncData();
        if (entry == null) return data;

        using var doc = TryParseJson(entry);
        if (doc == null || doc.RootElement.ValueKind != JsonValueKind.Object) return data;
        var root = doc.RootElement;

        data.Keyboard = TryReadString(root, "keyboard");
        data.EffectsWritable = TryReadBool(root, "effectsWritable");
        data.RgbBrightness = TryReadInt(root, "rgbBrightness");
        return data;
    }

    // -------------------------------------------------------------------------
    // 5. nhelper-settings.json Parser
    // -------------------------------------------------------------------------

    private static Dictionary<string, object>? ParseSettingsJson(ZipArchiveEntry? entry)
    {
        if (entry == null) return null;

        using var doc = TryParseJson(entry);
        if (doc == null || doc.RootElement.ValueKind != JsonValueKind.Object) return null;

        var result = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        foreach (var prop in doc.RootElement.EnumerateObject())
        {
            switch (prop.Value.ValueKind)
            {
                case JsonValueKind.String:
                    if (prop.Value.GetString() is { } str)
                        result[prop.Name] = str;
                    break;
                case JsonValueKind.True:
                    result[prop.Name] = true;
                    break;
                case JsonValueKind.False:
                    result[prop.Name] = false;
                    break;
                case JsonValueKind.Number:
                    if (prop.Value.TryGetInt32(out var i32))
                        result[prop.Name] = i32;
                    else if (prop.Value.TryGetInt64(out var i64))
                        result[prop.Name] = i64;
                    else if (prop.Value.TryGetDouble(out var dbl))
                        result[prop.Name] = dbl;
                    break;
                case JsonValueKind.Null:
                case JsonValueKind.Undefined:
                    // Skip nulls cleanly
                    break;
                default:
                    result[prop.Name] = prop.Value.GetRawText();
                    break;
            }
        }

        return result.Count > 0 ? result : null;
    }

    // -------------------------------------------------------------------------
    // 6. logs/nhelper.log (+ rotated logs/nhelper.1.log) Parser
    // -------------------------------------------------------------------------

    private enum LogKeyboardKind
    {
        None,
        LightingHid,
        WmiZoned
    }

    private sealed class LogData
    {
        public bool HasCapabilitiesLine;
        public string? Model;
        public string? SystemFamily;
        public string? BiosVersion;
        public string? Channel;
        public bool? HasEcHid;
        public string? EcHidVersion;
        public PowerProfile[]? EcHidModes;
        public ushort? EcHidBatteryBoost;
        public ushort? EcHidAdapter;
        public ushort? EcHidModeLimit;
        public PowerProfile[]? WmiModes;
        public AcerActionFunction? ApgeAction;
        public bool GamingInterfaceObserved;
        public byte? GamingInterfaceMajor;
        public byte? GamingInterfaceMinor;
        public bool? OperatingModesListed;
        public int? KeyboardColor;
        public bool? LegacyRgbSmbios;
        public bool? HasEcLightBars;
        public int? HotkeyFunctionCount;
        public byte? AcSupportFlags;

        public LogKeyboardKind KeyboardKind;
        public int? LightingHidZones;
        public bool? LightingHidHasLid;
        public bool? WmiLegacyProtocol;
        public bool? WmiBacklightReadable;
        public bool? WmiEffectsWritable;
        public byte? WmiRecordBrightnessByte;

        public int[]? BrightnessSteps;
        public bool BrightnessStepsFirmwareDoesNotReport;

        public void ApplyCapabilities(CapabilitiesLogSnapshot cap)
        {
            HasCapabilitiesLine = true;
            Model = cap.Model;
            SystemFamily = cap.SystemFamily;
            BiosVersion = cap.BiosVersion;
            Channel = cap.Channel;
            HasEcHid = cap.HasEcHid;
            EcHidVersion = cap.EcHidVersion;
            EcHidModes = cap.EcHidModes;
            EcHidBatteryBoost = cap.EcHidBatteryBoost;
            EcHidAdapter = cap.EcHidAdapter;
            EcHidModeLimit = cap.EcHidModeLimit;
            WmiModes = cap.WmiModes;
            ApgeAction = cap.ApgeAction;
            GamingInterfaceObserved = cap.GamingInterfaceObserved;
            GamingInterfaceMajor = cap.GamingInterfaceMajor;
            GamingInterfaceMinor = cap.GamingInterfaceMinor;
            OperatingModesListed = cap.OperatingModesListed;
            KeyboardColor = cap.KeyboardColor;
            LegacyRgbSmbios = cap.LegacyRgbSmbios;
            HasEcLightBars = cap.HasEcLightBars;
            HotkeyFunctionCount = cap.HotkeyFunctionCount;
            AcSupportFlags = cap.AcSupportFlags;
        }

        public void ResetKeyboardLighting()
        {
            KeyboardKind = LogKeyboardKind.None;
            LightingHidZones = null;
            LightingHidHasLid = null;
            WmiLegacyProtocol = null;
            WmiBacklightReadable = null;
            WmiEffectsWritable = null;
            WmiRecordBrightnessByte = null;
        }
    }

    private static LogData ParseLogs(ZipArchive archive)
    {
        var data = new LogData();
        var logEntries = FindLogEntriesOldestToNewest(archive);
        foreach (var entry in logEntries)
        {
            var text = ReadEntryText(entry);
            if (string.IsNullOrWhiteSpace(text))
                continue;

            using var reader = new StringReader(text);
            while (reader.ReadLine() is { } line)
            {
                if (line.Length == 0) continue;

                if (line.Contains("Capabilities:", StringComparison.OrdinalIgnoreCase))
                    TryParseCapabilitiesLine(line, data);

                if (line.Contains("Keyboard:", StringComparison.OrdinalIgnoreCase))
                    TryParseKeyboardLine(line, data);
            }
        }

        return data;
    }

    private static void TryParseCapabilitiesLine(string line, LogData data)
    {
        var capIdx = line.IndexOf("Capabilities:", StringComparison.OrdinalIgnoreCase);
        if (capIdx < 0) return;

        var afterCap = line[(capIdx + "Capabilities:".Length)..];
        var modelIdx = afterCap.IndexOf("model ", StringComparison.OrdinalIgnoreCase);
        if (modelIdx < 0) return;

        var payload = afterCap[modelIdx..];
        if (!payload.Contains("channel ", StringComparison.OrdinalIgnoreCase) &&
            !payload.Contains("gaming interface ", StringComparison.OrdinalIgnoreCase))
            return;

        // Fresh snapshot for this Capabilities: line so earlier runs never leak stale fields.
        var cap = new CapabilitiesLogSnapshot();

        var segments = payload.Split(';', StringSplitOptions.RemoveEmptyEntries);
        foreach (var rawSeg in segments)
        {
            var seg = rawSeg.Trim();
            if (seg.Length == 0) continue;

            if (TryStripPrefix(seg, "model ", out var modelSeg))
            {
                ParseCapabilitiesModelSegment(modelSeg, cap);
            }
            else if (TryStripPrefix(seg, "channel ", out var channelSeg))
            {
                cap.Channel = channelSeg.Trim();
            }
            else if (seg.StartsWith("ec hid ", StringComparison.OrdinalIgnoreCase))
            {
                if (seg.Equals("ec hid absent", StringComparison.OrdinalIgnoreCase))
                {
                    cap.HasEcHid = false;
                    cap.EcHidVersion = null;
                    cap.EcHidModes = null;
                }
                else
                {
                    var match = EcHidSegmentRegex.Match(seg);
                    if (match.Success)
                    {
                        cap.HasEcHid = true;
                        var ver = match.Groups["ver"].Value.Trim();
                        cap.EcHidVersion = ver == "?" ? null : ver;
                        cap.EcHidModes = ParsePowerProfileList(match.Groups["modes"].Value);
                    }
                }
            }
            else if (TryStripPrefix(seg, "ec power ", out var ecPowerSeg))
            {
                ParseEcPowerTokens(ecPowerSeg, cap);
            }
            else if (seg.StartsWith("wmi modes", StringComparison.OrdinalIgnoreCase))
            {
                var match = WmiModesSegmentRegex.Match(seg);
                if (match.Success)
                    cap.WmiModes = ParsePowerProfileList(match.Groups["modes"].Value);
            }
            else if (TryStripPrefix(seg, "apge action ", out var actionSeg))
            {
                if (actionSeg.Equals("OperatingMode", StringComparison.OrdinalIgnoreCase))
                    cap.ApgeAction = AcerActionFunction.OperatingMode;
                else if (actionSeg.Equals("CoolBoost", StringComparison.OrdinalIgnoreCase))
                    cap.ApgeAction = AcerActionFunction.CoolBoost;
                else if (actionSeg.Equals("None", StringComparison.OrdinalIgnoreCase) ||
                         actionSeg.Equals("Unknown", StringComparison.OrdinalIgnoreCase))
                    cap.ApgeAction = AcerActionFunction.Unknown;
            }
            else if (TryStripPrefix(seg, "gaming interface ", out var giSeg))
            {
                cap.GamingInterfaceObserved = true;
                if (giSeg.Equals("unknown", StringComparison.OrdinalIgnoreCase))
                {
                    cap.GamingInterfaceMajor = null;
                    cap.GamingInterfaceMinor = null;
                }
                else if (NitroSenseIniProfileLoader.TryParseGamingInterface(giSeg, out var maj, out var min))
                {
                    cap.GamingInterfaceMajor = maj;
                    cap.GamingInterfaceMinor = min;
                }
            }
            else if (TryStripPrefix(seg, "operating modes ", out var opSeg))
            {
                if (opSeg.Equals("listed", StringComparison.OrdinalIgnoreCase))
                    cap.OperatingModesListed = true;
                else if (opSeg.Equals("not listed", StringComparison.OrdinalIgnoreCase))
                    cap.OperatingModesListed = false;
            }
            else if (TryStripPrefix(seg, "keyboard colour ", out var kbColorSeg) ||
                     TryStripPrefix(seg, "keyboard color ", out kbColorSeg))
            {
                if (int.TryParse(kbColorSeg.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var colorCode))
                    cap.KeyboardColor = colorCode;
                else if (kbColorSeg.Equals("unknown", StringComparison.OrdinalIgnoreCase))
                    cap.KeyboardColor = null;
            }
            else if (TryStripPrefix(seg, "legacy rgb ", out var legacySeg))
            {
                if (legacySeg.Equals("yes", StringComparison.OrdinalIgnoreCase))
                    cap.LegacyRgbSmbios = true;
                else if (legacySeg.Equals("no", StringComparison.OrdinalIgnoreCase))
                    cap.LegacyRgbSmbios = false;
            }
            else if (TryStripPrefix(seg, "ec light bars ", out var lbSeg))
            {
                if (lbSeg.Equals("yes", StringComparison.OrdinalIgnoreCase))
                    cap.HasEcLightBars = true;
                else if (lbSeg.Equals("no", StringComparison.OrdinalIgnoreCase))
                    cap.HasEcLightBars = false;
            }
            else if (TryStripPrefix(seg, "hotkey functions ", out var hkSeg))
            {
                if (int.TryParse(hkSeg.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var hkCount))
                    cap.HotkeyFunctionCount = hkCount;
            }
            else if (TryStripPrefix(seg, "ac support ", out var acSeg))
            {
                var hexMatch = AcSupportHexRegex.Match(acSeg);
                if (hexMatch.Success &&
                    byte.TryParse(hexMatch.Groups["hex"].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var acByte))
                {
                    cap.AcSupportFlags = acByte;
                }
            }
        }

        data.ApplyCapabilities(cap);
    }

    private sealed class CapabilitiesLogSnapshot
    {
        public string? Model;
        public string? SystemFamily;
        public string? BiosVersion;
        public string? Channel;
        public bool? HasEcHid;
        public string? EcHidVersion;
        public PowerProfile[]? EcHidModes;
        public ushort? EcHidBatteryBoost;
        public ushort? EcHidAdapter;
        public ushort? EcHidModeLimit;
        public PowerProfile[]? WmiModes;
        public AcerActionFunction? ApgeAction;
        public bool GamingInterfaceObserved;
        public byte? GamingInterfaceMajor;
        public byte? GamingInterfaceMinor;
        public bool? OperatingModesListed;
        public int? KeyboardColor;
        public bool? LegacyRgbSmbios;
        public bool? HasEcLightBars;
        public int? HotkeyFunctionCount;
        public byte? AcSupportFlags;
    }

    private static void ParseCapabilitiesModelSegment(string modelSeg, CapabilitiesLogSnapshot cap)
    {
        var rest = modelSeg.Trim();
        var biosMatch = ModelBiosTailRegex.Match(rest);
        if (biosMatch.Success)
        {
            var bios = biosMatch.Groups["bios"].Value.Trim();
            if (!bios.Equals("unknown BIOS", StringComparison.OrdinalIgnoreCase) &&
                !bios.Equals("unknown", StringComparison.OrdinalIgnoreCase))
            {
                cap.BiosVersion = bios;
            }
            rest = biosMatch.Groups["rest"].Value.Trim();
        }

        // Family can be in [Family] (current AcerCapabilities.cs) or (Family) (alternate format)
        var bracketMatch = BracketFamilyTailRegex.Match(rest);
        if (bracketMatch.Success)
        {
            cap.SystemFamily = bracketMatch.Groups["family"].Value.Trim();
            rest = bracketMatch.Groups["model"].Value.Trim();
        }
        else
        {
            var parenMatch = ParenFamilyTailRegex.Match(rest);
            if (parenMatch.Success)
            {
                cap.SystemFamily = parenMatch.Groups["family"].Value.Trim();
                rest = parenMatch.Groups["model"].Value.Trim();
            }
        }

        if (!string.IsNullOrWhiteSpace(rest) && !rest.Equals("unknown", StringComparison.OrdinalIgnoreCase))
            cap.Model = rest;
    }

    private static void ParseEcPowerTokens(string ecPowerSeg, CapabilitiesLogSnapshot cap)
    {
        var tokens = ecPowerSeg.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i + 1 < tokens.Length; i += 2)
        {
            if (!ushort.TryParse(tokens[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var val))
                continue;

            if (tokens[i].Equals("boost", StringComparison.OrdinalIgnoreCase))
                cap.EcHidBatteryBoost = val;
            else if (tokens[i].Equals("adapter", StringComparison.OrdinalIgnoreCase))
                cap.EcHidAdapter = val;
            else if (tokens[i].Equals("limit", StringComparison.OrdinalIgnoreCase))
                cap.EcHidModeLimit = val;
        }
    }

    private static void TryParseKeyboardLine(string line, LogData data)
    {
        // 1. LightingHID 0xFF5A discovery line
        if (line.Contains("LightingHID", StringComparison.OrdinalIgnoreCase) &&
            line.Contains("discovered", StringComparison.OrdinalIgnoreCase))
        {
            data.ResetKeyboardLighting();
            data.KeyboardKind = LogKeyboardKind.LightingHid;
            var zonesMatch = LightingHidZonesRegex.Match(line);
            if (zonesMatch.Success &&
                int.TryParse(zonesMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var zones))
            {
                data.LightingHidZones = zones;
            }

            var lidMatch = LightingHidLidRegex.Match(line);
            if (lidMatch.Success && bool.TryParse(lidMatch.Groups[1].Value, out var lid))
                data.LightingHidHasLid = lid;

            return;
        }

        // 2. WMI N-zone lighting line
        if (WmiKeyboardHeaderRegex.IsMatch(line))
        {
            data.ResetKeyboardLighting();
            data.KeyboardKind = LogKeyboardKind.WmiZoned;

            var protoMatch = WmiKeyboardProtocolRegex.Match(line);
            if (protoMatch.Success)
            {
                data.WmiLegacyProtocol = protoMatch.Groups[1].Value
                    .Equals("legacy-3.1", StringComparison.OrdinalIgnoreCase);
            }

            var recMatch = WmiKeyboardRecordRegex.Match(line);
            if (recMatch.Success)
            {
                var recVal = recMatch.Groups[1].Value;
                if (recVal.Equals("unreadable", StringComparison.OrdinalIgnoreCase))
                {
                    data.WmiBacklightReadable = false;
                }
                else
                {
                    data.WmiBacklightReadable = true;
                    if (recVal.Length >= 8 &&
                        byte.TryParse(recVal.AsSpan(6, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var br) &&
                        br <= 100)
                    {
                        data.WmiRecordBrightnessByte = br;
                    }
                }
            }

            var effMatch = WmiKeyboardEffectRegex.Match(line);
            if (effMatch.Success)
            {
                data.WmiEffectsWritable = effMatch.Groups[1].Value
                    .Equals("writable", StringComparison.OrdinalIgnoreCase);
            }

            return;
        }

        // 3. Brightness sweep steps line
        var stepsMatch = BrightnessStepsRegex.Match(line);
        if (stepsMatch.Success)
        {
            var steps = ParseCommaIntList(stepsMatch.Groups[1].Value);
            if (steps.Length >= 2)
            {
                data.BrightnessSteps = steps;
                data.BrightnessStepsFirmwareDoesNotReport =
                    line.Contains("does not report the level", StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    // -------------------------------------------------------------------------
    // ZIP Entry & JSON Utilities
    // -------------------------------------------------------------------------

    private static ZipArchiveEntry? FindEntry(ZipArchive archive, string normalizedRelativePath)
    {
        ZipArchiveEntry? suffixMatch = null;
        var suffix = "/" + normalizedRelativePath;

        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name))
                continue;

            var normalized = NormalizeZipPath(entry.FullName);
            if (normalized.Equals(normalizedRelativePath, StringComparison.OrdinalIgnoreCase))
                return entry;

            if (suffixMatch == null && normalized.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                suffixMatch = entry;
        }

        return suffixMatch;
    }

    private static List<ZipArchiveEntry> FindLogEntriesOldestToNewest(ZipArchive archive)
    {
        var rotated = new List<(int Index, ZipArchiveEntry Entry)>();
        ZipArchiveEntry? mainLog = null;

        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name))
                continue;

            var normalized = NormalizeZipPath(entry.FullName);
            if (normalized.Equals("logs/nhelper.log", StringComparison.OrdinalIgnoreCase) ||
                normalized.EndsWith("/logs/nhelper.log", StringComparison.OrdinalIgnoreCase) ||
                normalized.Equals("nhelper.log", StringComparison.OrdinalIgnoreCase))
            {
                mainLog = entry;
                continue;
            }

            var rotMatch = RotatedLogRegex.Match(normalized);
            if (rotMatch.Success &&
                int.TryParse(rotMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var idx))
            {
                rotated.Add((idx, entry));
            }
        }

        // Process oldest rotated log first (highest index), then nhelper.1.log, then nhelper.log last so main log wins.
        var ordered = rotated
            .OrderByDescending(x => x.Index)
            .Select(x => x.Entry)
            .ToList();

        if (mainLog != null)
            ordered.Add(mainLog);

        return ordered;
    }

    private static string NormalizeZipPath(string fullName) =>
        fullName.Replace('\\', '/').TrimStart('/');

    private static string ReadEntryText(ZipArchiveEntry entry)
    {
        try
        {
            using var stream = entry.Open();
            using var reader = new StreamReader(stream, detectEncodingFromByteOrderMarks: true);
            return reader.ReadToEnd();
        }
        catch
        {
            return string.Empty;
        }
    }

    private static JsonDocument? TryParseJson(ZipArchiveEntry entry)
    {
        var text = ReadEntryText(entry);
        if (string.IsNullOrWhiteSpace(text))
            return null;

        try
        {
            return JsonDocument.Parse(text, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string propertyName, out JsonElement value)
    {
        if (obj.ValueKind == JsonValueKind.Object)
        {
            if (obj.TryGetProperty(propertyName, out value))
                return true;

            foreach (var prop in obj.EnumerateObject())
            {
                if (prop.Name.Equals(propertyName, StringComparison.OrdinalIgnoreCase))
                {
                    value = prop.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    private static string? TryReadString(JsonElement obj, string propertyName)
    {
        if (!TryGetPropertyIgnoreCase(obj, propertyName, out var el))
            return null;

        return el.ValueKind == JsonValueKind.String ? el.GetString()?.Trim() : null;
    }

    private static bool? TryReadBool(JsonElement obj, string propertyName)
    {
        if (!TryGetPropertyIgnoreCase(obj, propertyName, out var el))
            return null;

        if (el.ValueKind == JsonValueKind.True) return true;
        if (el.ValueKind == JsonValueKind.False) return false;
        if (el.ValueKind == JsonValueKind.String && bool.TryParse(el.GetString(), out var parsed))
            return parsed;

        return null;
    }

    private static int? TryReadInt(JsonElement obj, string propertyName)
    {
        if (!TryGetPropertyIgnoreCase(obj, propertyName, out var el))
            return null;

        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var val))
            return val;
        if (el.ValueKind == JsonValueKind.String &&
            int.TryParse(el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            return parsed;

        return null;
    }

    private static ulong? TryReadUInt64(JsonElement obj, string propertyName)
    {
        if (!TryGetPropertyIgnoreCase(obj, propertyName, out var el))
            return null;

        if (el.ValueKind == JsonValueKind.Number && el.TryGetUInt64(out var val))
            return val;
        if (el.ValueKind == JsonValueKind.String)
        {
            var s = el.GetString()?.Trim();
            if (!string.IsNullOrEmpty(s))
            {
                if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
                    ulong.TryParse(s[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hex))
                    return hex;
                if (ulong.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var dec))
                    return dec;
            }
        }

        return null;
    }

    private static string[]? TryReadStringArray(JsonElement obj, string propertyName)
    {
        if (!TryGetPropertyIgnoreCase(obj, propertyName, out var el) || el.ValueKind != JsonValueKind.Array)
            return null;

        var list = new List<string>();
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { } s && !string.IsNullOrWhiteSpace(s))
                list.Add(s.Trim());
        }

        return list.ToArray();
    }

    private static PowerProfile[] ParsePowerProfileList(string raw)
    {
        var list = new List<PowerProfile>();
        var seen = new HashSet<PowerProfile>();
        foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            if (Enum.TryParse<PowerProfile>(part.Trim(), ignoreCase: true, out var profile) && seen.Add(profile))
                list.Add(profile);
        }
        return list.ToArray();
    }

    private static int[]? ParseStepsFromSettings(Dictionary<string, object>? seedSettings)
    {
        if (seedSettings == null || !seedSettings.TryGetValue("KbBrightnessLevels", out var rawObj))
            return null;

        var raw = rawObj?.ToString();
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var steps = ParseCommaIntList(raw);
        return steps.Length >= 2 ? steps : null;
    }

    private static int[] ParseCommaIntList(string raw)
    {
        var list = new List<int>();
        foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            if (int.TryParse(part.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var val))
                list.Add(val);
        }
        return list.ToArray();
    }

    private static bool TryParseByteFlexible(string raw, out byte value)
    {
        value = 0;
        var s = raw.Trim();
        if (IsNa(s)) return false;
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return byte.TryParse(s[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
        return byte.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    private static bool TryStripPrefix(string line, string prefix, out string remainder)
    {
        if (line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            remainder = line[prefix.Length..].Trim();
            return true;
        }
        remainder = string.Empty;
        return false;
    }

    private static string StripAcerManufacturerPrefix(string modelRaw)
    {
        var s = modelRaw.Trim();
        if (s.StartsWith("Acer Inc. ", StringComparison.OrdinalIgnoreCase) && s.Length > "Acer Inc. ".Length)
            return s["Acer Inc. ".Length..].Trim();
        if (s.StartsWith("Acer ", StringComparison.OrdinalIgnoreCase) && s.Length > "Acer ".Length)
            return s["Acer ".Length..].Trim();
        return s;
    }

    private static bool IsNa(string? value) =>
        string.IsNullOrWhiteSpace(value) ||
        value.Equals("n/a", StringComparison.OrdinalIgnoreCase) ||
        value.Equals("none", StringComparison.OrdinalIgnoreCase) ||
        value.Equals("unknown", StringComparison.OrdinalIgnoreCase);

    private static string? FirstNonEmpty(params string?[] candidates)
    {
        foreach (var c in candidates)
        {
            if (!string.IsNullOrWhiteSpace(c))
                return c.Trim();
        }
        return null;
    }
}
