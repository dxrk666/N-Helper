using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using NHelper.Enums;
using NHelper.Managers;

namespace NHelper.Simulation;

/// <summary>Result of recursively scanning a directory of Acer NitroSense / PredatorSense INI files.</summary>
internal sealed record IniDirectoryLoadResult(
    IReadOnlyList<SimulationProfile> Profiles,
    IReadOnlyList<string> SkippedFiles,
    IReadOnlyList<string> Warnings);

/// <summary>
/// Parses Acer OEM NitroSense 3 (<c>Feature.ini</c> / <c>HW_Support.ini</c> / <c>NitroSense.ini</c>)
/// and NitroSense 4/5 / PredatorSense (<c>&lt;Model&gt;.ini</c>) configuration files into
/// <see cref="SimulationProfile"/> instances without bundling any OEM files.
/// </summary>
internal static class NitroSenseIniProfileLoader
{
    private const string FeatureIniName = "Feature.ini";
    private const string HwSupportIniName = "HW_Support.ini";
    private const string NitroSenseIniName = "NitroSense.ini";

    private static readonly AcerHotkeyRecord[] StandardHotkeys =
    [
        new(0x83, 0x00, 0x0002), // Touchpad toggle
        new(0x84, 0x00, 0x0008)  // Backlight auto-off hotkey
    ];

    private static readonly AcerHotkeyRecord[] BacklightOnlyHotkey =
    [
        new(0x84, 0x00, 0x0008)
    ];

    private static readonly HashSet<string> Ns3BundleFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        FeatureIniName,
        HwSupportIniName,
        NitroSenseIniName
    };

    private static readonly HashSet<string> KnownNonModelFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "RGBDevice.ini",
        "DPS.ini"
    };

    private static readonly HashSet<string> Ns3MarkerSections = new(StringComparer.OrdinalIgnoreCase)
    {
        "MachineType",
        "LightingType",
        "AdvanceSetting",
        "KeyboardSetting",
        "YearType",
        "ZoneDefaultColor",
        "FanDtail"
    };

    private static readonly HashSet<string> Ns3HwSupportSections = new(StringComparer.OrdinalIgnoreCase)
    {
        "LightingType",
        "AdvanceSetting",
        "KeyboardSetting",
        "FanSupport",
        "ZoneDefaultColor",
        "FanDtail"
    };

    private static readonly HashSet<string> Ns4MarkerSections = new(StringComparer.OrdinalIgnoreCase)
    {
        "OC_GPU",
        "OC_CPU",
        "PL_CPU"
    };

    private static readonly string[] OverrideSectionOrder =
    [
        "Hardware",
        "Capabilities",
        "Features",
        "Power",
        "Keyboard",
        "Simulation"
    ];

    private static readonly HashSet<string> OverrideSectionSet = new(OverrideSectionOrder, StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> NonModelLookupSections = new(StringComparer.OrdinalIgnoreCase)
    {
        "RGBDevice",
        "Aspire",
        "Predator",
        "Swift",
        "Nitro",
        "TravelMate",
        "ConceptD",
        "Enduro",
        "Spin",
        "Extensa",
        "Chromebook"
    };

    private static readonly Regex AmdModelSuffixRegex = new(@"-[46]\d", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex IntelModelSuffixRegex = new(@"-[57]\d", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex GamingVersionRegex = new(@"^\s*(\d+)[.,](\d{1,2})\s*$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// Loads a single Acer INI file into a <see cref="SimulationProfile"/>.
    /// When the file is <c>Feature.ini</c>, <c>HW_Support.ini</c>, or <c>NitroSense.ini</c>,
    /// sibling bundle files in the same folder are automatically discovered and merged,
    /// using the parent folder name as the model name.
    /// Throws <see cref="InvalidOperationException"/> for non-model lookup files such as
    /// <c>RGBDevice.ini</c> or <c>DPS.ini</c>.
    /// </summary>
    public static SimulationProfile LoadFile(string iniPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(iniPath);
        if (!File.Exists(iniPath))
            throw new FileNotFoundException($"INI file not found: {iniPath}", iniPath);

        var fullPath = Path.GetFullPath(iniPath);
        var fileName = Path.GetFileName(fullPath);

        if (Ns3BundleFileNames.Contains(fileName))
        {
            var folderPath = Path.GetDirectoryName(fullPath) ?? string.Empty;
            var folderName = Path.GetFileName(folderPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            var modelName = string.IsNullOrWhiteSpace(folderName)
                ? Path.GetFileNameWithoutExtension(fullPath)
                : folderName;

            var featurePath = FindSiblingFile(folderPath, FeatureIniName);
            var hwSupportPath = FindSiblingFile(folderPath, HwSupportIniName);
            var nitroSensePath = FindSiblingFile(folderPath, NitroSenseIniName);

            var featureContent = featurePath != null ? File.ReadAllText(featurePath) : null;
            var hwSupportContent = hwSupportPath != null ? File.ReadAllText(hwSupportPath) : null;
            var nitroSenseContent = nitroSensePath != null ? File.ReadAllText(nitroSensePath) : null;

            return ParseNitroSense3Bundle(
                modelName,
                featureContent,
                hwSupportContent,
                nitroSenseContent,
                sourceDescription: string.IsNullOrWhiteSpace(folderPath) ? fullPath : folderPath);
        }

        if (KnownNonModelFileNames.Contains(fileName))
            throw new InvalidOperationException($"INI file '{fullPath}' is a non-model lookup configuration ({fileName}).");

        var content = File.ReadAllText(fullPath);
        var standaloneModelName = Path.GetFileNameWithoutExtension(fullPath);
        return ParseSingle(content, standaloneModelName, sourceDescription: fullPath);
    }

    /// <summary>Parses a single raw INI text payload directly into a <see cref="SimulationProfile"/>.</summary>
    public static SimulationProfile ParseSingle(string content, string modelName, string? sourceDescription = null)
    {
        ArgumentNullException.ThrowIfNull(content);
        var outcome = TryParseSingleInternal(content, modelName, sourceDescription, out var profile, out var message);
        if (outcome == IniParseOutcome.Ok && profile != null)
            return profile;

        throw new InvalidOperationException(message ?? $"Failed to parse INI for '{modelName}'.");
    }

    private static IniParseOutcome TryParseSingleInternal(
        string content,
        string modelName,
        string? sourceDescription,
        out SimulationProfile? profile,
        out string? errorMessage)
    {
        profile = null;
        errorMessage = null;

        var normalizedModel = NormalizeModelName(modelName);
        var doc = ParseIniDocument(content);

        if (doc.Sections.Count == 0)
        {
            errorMessage = $"INI content for '{normalizedModel}' contains no valid sections.";
            return IniParseOutcome.Error;
        }

        var hasNs3 = HasNs3Sections(doc);
        var hasNs4 = HasNs4Sections(doc);
        var hasOverrides = HasOverrideSections(doc);

        if (IsNonModelDocument(doc, hasNs3, hasNs4, hasOverrides))
        {
            errorMessage = $"INI content for '{normalizedModel}' is a non-model lookup configuration.";
            return IniParseOutcome.NonModel;
        }

        if (!hasNs3 && !hasNs4 && !hasOverrides)
        {
            errorMessage = $"INI content for '{normalizedModel}' does not contain recognized model or simulation sections.";
            return IniParseOutcome.Error;
        }

        if (hasNs3)
        {
            var hasHwSupport = HasHwSupportSections(doc);
            var hasPci = HasPciSections(doc);
            profile = BuildNitroSense3Profile(
                normalizedModel,
                doc,
                hasHwSupport: hasHwSupport,
                hasNitroSenseIni: hasPci,
                sourceDescription: sourceDescription ?? $"INI: {normalizedModel}");
            return IniParseOutcome.Ok;
        }

        if (hasNs4)
        {
            profile = BuildNitroSense4Or5Profile(
                normalizedModel,
                doc,
                sourceDescription: sourceDescription ?? $"INI: {normalizedModel}");
            return IniParseOutcome.Ok;
        }

        // Override-only synthetic profile INI
        profile = BuildOverrideOnlyProfile(
            normalizedModel,
            doc,
            sourceDescription: sourceDescription ?? $"Synthetic INI: {normalizedModel}");
        return IniParseOutcome.Ok;
    }

    /// <summary>Parses an in-memory NitroSense 3 folder bundle (<c>Feature.ini</c>, <c>HW_Support.ini</c>, <c>NitroSense.ini</c>).</summary>
    public static SimulationProfile ParseNitroSense3Bundle(
        string modelName,
        string? featureIniContent,
        string? hwSupportIniContent,
        string? nitroSenseIniContent = null,
        string? sourceDescription = null)
    {
        var outcome = TryParseNitroSense3BundleInternal(
            modelName,
            featureIniContent,
            hwSupportIniContent,
            nitroSenseIniContent,
            sourceDescription,
            out var profile,
            out var errorMessage);
        if (outcome == IniParseOutcome.Ok && profile != null)
            return profile;

        throw new InvalidOperationException(errorMessage ?? $"Failed to parse NitroSense 3 bundle for '{modelName}'.");
    }

    private static IniParseOutcome TryParseNitroSense3BundleInternal(
        string modelName,
        string? featureIniContent,
        string? hwSupportIniContent,
        string? nitroSenseIniContent,
        string? sourceDescription,
        out SimulationProfile? profile,
        out string? errorMessage)
    {
        profile = null;
        errorMessage = null;

        if (string.IsNullOrWhiteSpace(featureIniContent) &&
            string.IsNullOrWhiteSpace(hwSupportIniContent) &&
            string.IsNullOrWhiteSpace(nitroSenseIniContent))
        {
            errorMessage = $"NitroSense 3 bundle for '{modelName}' requires at least one non-empty INI file.";
            return IniParseOutcome.Error;
        }

        var normalizedModel = NormalizeModelName(modelName);
        var merged = new IniDocument();

        if (!string.IsNullOrWhiteSpace(featureIniContent))
            MergeIniDocument(merged, ParseIniDocument(featureIniContent));

        var hasHwSupport = !string.IsNullOrWhiteSpace(hwSupportIniContent);
        if (hasHwSupport)
            MergeIniDocument(merged, ParseIniDocument(hwSupportIniContent!));

        var hasNitroSenseIni = !string.IsNullOrWhiteSpace(nitroSenseIniContent);
        if (hasNitroSenseIni)
            MergeIniDocument(merged, ParseIniDocument(nitroSenseIniContent!));

        if (merged.Sections.Count == 0)
        {
            errorMessage = $"NitroSense 3 bundle for '{normalizedModel}' contains no valid INI sections.";
            return IniParseOutcome.Error;
        }

        if (!hasHwSupport)
            hasHwSupport = HasHwSupportSections(merged);

        // If only NitroSense.ini was supplied without Feature.ini or HW_Support.ini, check non-model config guard.
        if (string.IsNullOrWhiteSpace(featureIniContent) &&
            string.IsNullOrWhiteSpace(hwSupportIniContent) &&
            !HasNs3Sections(merged) &&
            !HasNs4Sections(merged) &&
            !HasOverrideSections(merged))
        {
            errorMessage = $"'{normalizedModel}' NitroSense.ini does not contain model configuration sections.";
            return IniParseOutcome.NonModel;
        }

        profile = BuildNitroSense3Profile(
            normalizedModel,
            merged,
            hasHwSupport: hasHwSupport,
            hasNitroSenseIni: hasNitroSenseIni || HasPciSections(merged),
            sourceDescription: sourceDescription ?? $"NS3 bundle: {normalizedModel}");
        return IniParseOutcome.Ok;
    }

    /// <summary>
    /// Recursively scans <paramref name="rootDir"/> for <c>*.ini</c> files, grouping NitroSense 3 model folders
    /// into one profile per folder, loading standalone NS4/5 model INIs individually, skipping non-model lookup
    /// configs into <see cref="IniDirectoryLoadResult.SkippedFiles"/>, and capturing unexpected parse issues
    /// in <see cref="IniDirectoryLoadResult.Warnings"/> without throwing.
    /// </summary>
    public static IniDirectoryLoadResult LoadDirectory(string rootDir)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDir);
        if (!Directory.Exists(rootDir))
            throw new DirectoryNotFoundException($"INI directory not found: {rootDir}");

        var profiles = new List<SimulationProfile>();
        var skipped = new List<string>();
        var warnings = new List<string>();

        List<string> allIniFiles;
        try
        {
            allIniFiles = Directory
                .EnumerateFiles(rootDir, "*.ini", SearchOption.AllDirectories)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex)
        {
            warnings.Add($"{rootDir}: failed to enumerate INI files ({ex.Message})");
            return new IniDirectoryLoadResult(profiles, skipped, warnings);
        }

        var byDirectory = allIniFiles
            .GroupBy(p => Path.GetDirectoryName(p) ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase);

        foreach (var group in byDirectory)
        {
            var dirPath = group.Key;
            string? featurePath = null;
            string? hwSupportPath = null;
            string? nitroSensePath = null;
            var standaloneFiles = new List<string>();

            foreach (var filePath in group)
            {
                var fileName = Path.GetFileName(filePath);
                if (fileName.Equals(FeatureIniName, StringComparison.OrdinalIgnoreCase))
                    featurePath = filePath;
                else if (fileName.Equals(HwSupportIniName, StringComparison.OrdinalIgnoreCase))
                    hwSupportPath = filePath;
                else if (fileName.Equals(NitroSenseIniName, StringComparison.OrdinalIgnoreCase))
                    nitroSensePath = filePath;
                else
                    standaloneFiles.Add(filePath);
            }

            if (featurePath != null || hwSupportPath != null || nitroSensePath != null)
            {
                var folderName = Path.GetFileName(dirPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                var modelName = string.IsNullOrWhiteSpace(folderName) ? "NitroSense3Model" : folderName;
                try
                {
                    var featureText = featurePath != null ? File.ReadAllText(featurePath) : null;
                    var hwSupportText = hwSupportPath != null ? File.ReadAllText(hwSupportPath) : null;
                    var nitroSenseText = nitroSensePath != null ? File.ReadAllText(nitroSensePath) : null;

                    var outcome = TryParseNitroSense3BundleInternal(
                        modelName,
                        featureText,
                        hwSupportText,
                        nitroSenseText,
                        sourceDescription: dirPath,
                        out var profile,
                        out var err);

                    if (outcome == IniParseOutcome.Ok && profile != null)
                    {
                        profiles.Add(profile);
                    }
                    else if (outcome == IniParseOutcome.NonModel)
                    {
                        if (featurePath != null) skipped.Add(featurePath);
                        if (hwSupportPath != null) skipped.Add(hwSupportPath);
                        if (nitroSensePath != null) skipped.Add(nitroSensePath);
                    }
                    else
                    {
                        warnings.Add($"{dirPath}: {err}");
                    }
                }
                catch (Exception ex)
                {
                    warnings.Add($"{dirPath}: {ex.Message}");
                }
            }

            foreach (var filePath in standaloneFiles)
            {
                var fileName = Path.GetFileName(filePath);
                if (KnownNonModelFileNames.Contains(fileName))
                {
                    skipped.Add(filePath);
                    continue;
                }

                try
                {
                    var content = File.ReadAllText(filePath);
                    var modelName = Path.GetFileNameWithoutExtension(filePath);
                    var outcome = TryParseSingleInternal(
                        content,
                        modelName,
                        sourceDescription: filePath,
                        out var profile,
                        out var err);

                    if (outcome == IniParseOutcome.Ok && profile != null)
                        profiles.Add(profile);
                    else if (outcome == IniParseOutcome.NonModel)
                        skipped.Add(filePath);
                    else
                        warnings.Add($"{filePath}: {err}");
                }
                catch (Exception ex)
                {
                    warnings.Add($"{filePath}: {ex.Message}");
                }
            }
        }

        profiles.Sort((a, b) =>
        {
            var cmp = StringComparer.OrdinalIgnoreCase.Compare(a.ModelName, b.ModelName);
            return cmp != 0
                ? cmp
                : StringComparer.OrdinalIgnoreCase.Compare(a.SourceDescription, b.SourceDescription);
        });

        return new IniDirectoryLoadResult(profiles, skipped, warnings);
    }

    // -------------------------------------------------------------------------
    // NS3 Profile Builder
    // -------------------------------------------------------------------------

    private static SimulationProfile BuildNitroSense3Profile(
        string modelName,
        IniDocument doc,
        bool hasHwSupport,
        bool hasNitroSenseIni,
        string sourceDescription)
    {
        var machineType = TryGetInt(doc, "MachineType", "Type");
        var year = TryGetInt(doc, "YearType", "Year");

        var isType2 = machineType == 2 || hasNitroSenseIni;
        var isType1 = !isType2 && (machineType == 1 || (machineType is null && hasHwSupport));

        var systemFamily = InferSystemFamily(modelName);
        var (cpuVendor, cpuName) = InferCpu(doc, modelName);
        var hasDiscreteGpu = InferDiscreteNvidiaGpu(doc, defaultValue: true);

        byte gamingMajor;
        byte gamingMinor;
        bool operatingModesListed;
        AcerActionFunction apgeAction;
        SupportedProfilesSpec supportedProfiles;
        SimulatedKeyboardBacklightType kbType;
        bool kbReadable;
        bool kbEffectsWritable;
        bool legacyWmiRgb;
        bool legacyRgbSmbios;
        int[] kbSteps;
        bool kbTimeoutSupported;
        int lightingHidZones = 4;
        bool lightingHidHasLid = false;
        bool supportsWinLock;
        bool winLockInvertedByte3;
        bool supportsLcdOverdrive;
        bool supportsBootSound;
        bool supportsGpuMux;
        byte gpuMuxMask;
        bool supportsDds = false;
        bool supportsChargeLimit80 = true;
        bool supportsBatteryCalibration;
        bool supportsUsbCharging;
        ushort fanTopologyMask;
        bool modernStandby;

        if (isType2)
        {
            // Type=2 OR sibling NitroSense.ini present (2022 transitional NS3)
            gamingMajor = 2;
            gamingMinor = 0x56; // 2.86
            operatingModesListed = true;
            apgeAction = AcerActionFunction.OperatingMode;

            var (modes, _) = ParsePciPowerModes(doc);
            if (modes.Count == 0)
            {
                modes.Add(PowerProfile.Quiet);
                modes.Add(PowerProfile.Balanced);
                modes.Add(PowerProfile.Performance);
            }
            supportedProfiles = SupportedProfilesSpec.FromProfiles(modes.ToArray());

            var hw = ParseHwSupport(doc, isModern286OrLater: true, defaultWhenMissing: SimulatedKeyboardBacklightType.FourZoneWmiRgb);
            kbType = hw.KeyboardType;
            kbReadable = hw.BacklightReadable;
            kbEffectsWritable = hw.EffectsWritable;
            legacyWmiRgb = false;
            legacyRgbSmbios = false;
            kbSteps = hw.BrightnessSteps;
            kbTimeoutSupported = hw.TimeoutSupported;
            supportsWinLock = hw.SupportsWinLock;
            winLockInvertedByte3 = hw.WinLockInvertedByte3;
            supportsLcdOverdrive = hw.SupportsLcdOverdrive;
            supportsBootSound = hw.SupportsBootSound;
            fanTopologyMask = hw.FanTopologyMask;

            supportsGpuMux = true;
            gpuMuxMask = 0x03;
            supportsBatteryCalibration = true;
            supportsUsbCharging = true;
            modernStandby = true;
        }
        else if (isType1)
        {
            // Type=1 (with HW_Support.ini, no NitroSense.ini, e.g. AN515-45 / AN515-55 / AN515-57)
            gamingMajor = 2;
            gamingMinor = 0x53; // 2.83 (< 2.86)
            operatingModesListed = false;
            apgeAction = AcerActionFunction.CoolBoost;
            supportedProfiles = SupportedProfilesSpec.Unsupported();

            var hw = ParseHwSupport(doc, isModern286OrLater: false, defaultWhenMissing: SimulatedKeyboardBacklightType.SingleColorWmi);
            kbType = hw.KeyboardType;
            kbReadable = hw.BacklightReadable;
            kbEffectsWritable = hw.EffectsWritable;
            legacyWmiRgb = hw.LegacyWmiRgbProtocol;
            legacyRgbSmbios = hw.LegacyRgbSmbiosFlag;
            kbSteps = hw.BrightnessSteps;
            kbTimeoutSupported = hw.TimeoutSupported;
            supportsWinLock = hw.SupportsWinLock;
            winLockInvertedByte3 = hw.WinLockInvertedByte3;
            supportsLcdOverdrive = hw.SupportsLcdOverdrive;
            supportsBootSound = hw.SupportsBootSound;
            fanTopologyMask = hw.FanTopologyMask;

            supportsGpuMux = false;
            gpuMuxMask = 0;
            supportsBatteryCalibration = true;
            supportsUsbCharging = true;
            modernStandby = year is null or >= 2020;
        }
        else
        {
            // Type=0 (no HW_Support.ini, no NitroSense.ini, e.g. AN515-42 / AN515-52 / AN515-53)
            gamingMajor = 2;
            gamingMinor = 0x50; // 2.80 (< 2.86)
            operatingModesListed = false;
            apgeAction = AcerActionFunction.CoolBoost;
            supportedProfiles = SupportedProfilesSpec.Unsupported();

            kbType = SimulatedKeyboardBacklightType.SingleColorWriteOnly;
            kbReadable = false;
            kbEffectsWritable = false;
            legacyWmiRgb = false;
            legacyRgbSmbios = false;
            kbSteps = [0, 100];
            kbTimeoutSupported = true;
            supportsWinLock = false;
            winLockInvertedByte3 = false;
            supportsLcdOverdrive = false;
            supportsBootSound = false;
            supportsGpuMux = false;
            gpuMuxMask = 0;
            supportsChargeLimit80 = false;
            supportsBatteryCalibration = false;
            supportsUsbCharging = false;
            fanTopologyMask = 0x0022;
            modernStandby = false;
        }

        var profile = new SimulationProfile
        {
            Id = SlugifyId(modelName),
            ModelName = modelName,
            SystemFamily = systemFamily,
            BiosVersion = isType2 ? "V2.05" : isType1 ? "V1.08" : "V1.18",
            Generation = NitroSenseGeneration.NitroSense3,
            GamingInterfaceMajor = gamingMajor,
            GamingInterfaceMinor = gamingMinor,
            OperatingModesListedInSmbios = operatingModesListed,
            LegacyRgbSmbiosFlag = legacyRgbSmbios,
            HasEcLightBars = false,
            HotkeyFunctions = BuildHotkeys(kbTimeoutSupported, includeTouchpad: isType2),
            ApgeAction = apgeAction,
            SupportedProfiles = supportedProfiles,
            HasGamingClass = true,
            GamingMethods = SelectGamingMethods(kbType, legacyWmiRgb, kbReadable),
            HasBatteryClass = supportsChargeLimit80 || supportsBatteryCalibration,
            BatteryMethods = (supportsChargeLimit80 || supportsBatteryCalibration)
                ? SimulationProfile.DefaultBatteryMethods
                : Array.Empty<string>(),
            HasActionClass = true,
            KeyboardBacklightType = kbType,
            GetGamingKBBacklightReadable = kbReadable,
            SetGamingKBBacklightIsArray = kbEffectsWritable,
            LegacyWmiRgbProtocol = legacyWmiRgb,
            InitialKeyboardBrightnessByte = 100,
            KeyboardBrightnessSteps = kbSteps,
            KeyboardTimeoutSupported = kbTimeoutSupported,
            InitialKeyboardTimeoutSeconds = 30,
            LightingHidZones = lightingHidZones,
            LightingHidHasLid = lightingHidHasLid,
            BootLogoSmbios0D = null,
            BootLogoWmi08Supported = false,
            SupportsChargeLimit80 = supportsChargeLimit80,
            SupportsBatteryCalibration = supportsBatteryCalibration,
            SupportsUsbCharging = supportsUsbCharging,
            SupportsWinLock = supportsWinLock,
            WinLockInvertedByte3 = winLockInvertedByte3,
            SupportsLcdOverdrive = supportsLcdOverdrive,
            SupportsBootSound = supportsBootSound,
            SupportsGpuMux = supportsGpuMux,
            GpuMuxMask = gpuMuxMask,
            InitialGpuMuxMode = 1,
            SupportsDds = supportsDds,
            FanTopologyMask = fanTopologyMask,
            SupportsCustomFans = true,
            CpuVendor = cpuVendor,
            CpuName = cpuName,
            GpuName = hasDiscreteGpu ? "NVIDIA GeForce RTX Laptop GPU" : "Integrated / AMD Radeon Graphics",
            HasDiscreteNvidiaGpu = hasDiscreteGpu,
            ModernStandbyPowerPlans = modernStandby,
            SourceDescription = sourceDescription
        };

        return ApplyExplicitOverrides(profile, doc);
    }

    private readonly record struct HwSupportParsed(
        SimulatedKeyboardBacklightType KeyboardType,
        bool BacklightReadable,
        bool EffectsWritable,
        bool LegacyWmiRgbProtocol,
        bool LegacyRgbSmbiosFlag,
        int[] BrightnessSteps,
        bool TimeoutSupported,
        bool SupportsWinLock,
        bool WinLockInvertedByte3,
        bool SupportsLcdOverdrive,
        bool SupportsBootSound,
        ushort FanTopologyMask);

    private static HwSupportParsed ParseHwSupport(
        IniDocument doc,
        bool isModern286OrLater,
        SimulatedKeyboardBacklightType defaultWhenMissing)
    {
        var lighting = doc.GetSection("LightingType");
        var zoneDefault = doc.GetSection("ZoneDefaultColor");
        var kbSetting = doc.GetSection("KeyboardSetting");
        var advSetting = doc.GetSection("AdvanceSetting");

        SimulatedKeyboardBacklightType kbType;
        bool kbReadable;
        bool kbEffectsWritable;
        bool legacyWmiRgb = false;
        bool legacyRgbSmbios = false;

        var perKey = TryGetInt(lighting, "PerKey");
        var lightType = TryGetInt(lighting, "Type");
        var hasZoneDefaultColors = zoneDefault != null &&
            zoneDefault.Values.Keys.Any(k => k.StartsWith("Zone", StringComparison.OrdinalIgnoreCase));

        if (perKey == 1)
        {
            kbType = SimulatedKeyboardBacklightType.LightingHidRgb;
            kbReadable = false;
            kbEffectsWritable = false;
        }
        else if (lightType == 1 || hasZoneDefaultColors)
        {
            kbType = SimulatedKeyboardBacklightType.FourZoneWmiRgb;
            kbReadable = isModern286OrLater;
            kbEffectsWritable = true;
            legacyWmiRgb = !isModern286OrLater;
            legacyRgbSmbios = !isModern286OrLater;
        }
        else if (lighting != null)
        {
            kbType = SimulatedKeyboardBacklightType.SingleColorWmi;
            kbReadable = true;
            kbEffectsWritable = false;
        }
        else
        {
            kbType = defaultWhenMissing;
            kbReadable = kbType != SimulatedKeyboardBacklightType.LightingHidRgb &&
                         kbType != SimulatedKeyboardBacklightType.SingleColorWriteOnly &&
                         !(kbType == SimulatedKeyboardBacklightType.FourZoneWmiRgb && !isModern286OrLater);
            kbEffectsWritable = kbType == SimulatedKeyboardBacklightType.FourZoneWmiRgb;
            legacyWmiRgb = kbType == SimulatedKeyboardBacklightType.FourZoneWmiRgb && !isModern286OrLater;
            legacyRgbSmbios = legacyWmiRgb;
        }

        bool timeoutSupported;
        bool supportsWinLock;
        if (kbSetting != null)
        {
            timeoutSupported = SectionFunValuesContain(kbSetting, "Backlight");
            supportsWinLock = SectionFunValuesContain(kbSetting, "Windowskey");
        }
        else
        {
            timeoutSupported = true;
            supportsWinLock = isModern286OrLater;
        }

        bool supportsLcdOverdrive;
        bool supportsBootSound;
        if (advSetting != null)
        {
            supportsLcdOverdrive = SectionFunValuesContain(advSetting, "LCD");
            supportsBootSound = SectionFunValuesContain(advSetting, "Animation");
        }
        else
        {
            supportsLcdOverdrive = isModern286OrLater;
            supportsBootSound = isModern286OrLater;
        }

        var fanMask = ParseFanSupportMask(doc);

        return new HwSupportParsed(
            KeyboardType: kbType,
            BacklightReadable: kbReadable,
            EffectsWritable: kbEffectsWritable,
            LegacyWmiRgbProtocol: legacyWmiRgb,
            LegacyRgbSmbiosFlag: legacyRgbSmbios,
            BrightnessSteps: [0, 25, 50, 75, 100],
            TimeoutSupported: timeoutSupported,
            SupportsWinLock: supportsWinLock,
            WinLockInvertedByte3: supportsWinLock,
            SupportsLcdOverdrive: supportsLcdOverdrive,
            SupportsBootSound: supportsBootSound,
            FanTopologyMask: fanMask);
    }

    // -------------------------------------------------------------------------
    // NS4 / NS5 Profile Builder
    // -------------------------------------------------------------------------

    private static SimulationProfile BuildNitroSense4Or5Profile(
        string modelName,
        IniDocument doc,
        string sourceDescription)
    {
        var (modes, usesModernModeNaming) = ParsePciPowerModes(doc);

        // Modern 2024+ models using Balanced + Performance + Turbo naming also support Eco on battery.
        if (usesModernModeNaming && !modes.Contains(PowerProfile.Eco))
            modes.Add(PowerProfile.Eco);

        // Ensure at least Quiet / Balanced / Performance when PCI GPU profiles (or NS4/5 OC sections) exist.
        EnsureBaselinePowerModes(modes);

        var supportedProfiles = SupportedProfilesSpec.FromProfiles(modes.ToArray());
        var (gamingMajor, gamingMinor) = InferNs4GamingInterface(modelName);
        var fanMask = ParseFanSupportMask(doc);
        var (cpuVendor, cpuName) = InferCpu(doc, modelName);
        var hasDiscreteGpu = InferDiscreteNvidiaGpu(doc, defaultValue: true);

        var family = ClassifyNs4ModelFamily(modelName);

        var profile = new SimulationProfile
        {
            Id = SlugifyId(modelName),
            ModelName = modelName,
            SystemFamily = family.SystemFamily,
            BiosVersion = gamingMinor == 0x56 ? "V2.10" : gamingMinor == 0x5B ? "V1.12" : "V1.10",
            Generation = NitroSenseGeneration.NitroSense4Or5,
            GamingInterfaceMajor = gamingMajor,
            GamingInterfaceMinor = gamingMinor,
            OperatingModesListedInSmbios = true,
            LegacyRgbSmbiosFlag = false,
            HasEcLightBars = family.HasEcLightBars,
            AcSupportFlags = family.AcSupportFlags,
            HotkeyFunctions = StandardHotkeys,
            ApgeAction = AcerActionFunction.OperatingMode,
            SupportedProfiles = supportedProfiles,
            HasGamingClass = true,
            GamingMethods = SelectGamingMethods(family.KeyboardType, legacyWmiRgb: false, family.BacklightReadable),
            HasBatteryClass = true,
            BatteryMethods = SimulationProfile.DefaultBatteryMethods,
            HasActionClass = true,
            KeyboardBacklightType = family.KeyboardType,
            GetGamingKBBacklightReadable = family.BacklightReadable,
            SetGamingKBBacklightIsArray = family.EffectsWritable,
            LegacyWmiRgbProtocol = false,
            InitialKeyboardBrightnessByte = 100,
            KeyboardBrightnessSteps = family.BrightnessSteps,
            KeyboardTimeoutSupported = true,
            InitialKeyboardTimeoutSeconds = 30,
            LightingHidZones = family.LightingHidZones,
            LightingHidHasLid = family.LightingHidHasLid,
            BootLogoSmbios0D = family.BootLogoSmbios0D,
            BootLogoWmi08Supported = family.BootLogoWmi08Supported,
            SupportsChargeLimit80 = family.SupportsChargeLimit80,
            SupportsBatteryCalibration = family.SupportsBatteryCalibration,
            SupportsUsbCharging = family.SupportsUsbCharging,
            SupportsWinLock = family.SupportsWinLock,
            WinLockInvertedByte3 = family.WinLockInvertedByte3,
            SupportsLcdOverdrive = family.SupportsLcdOverdrive,
            SupportsBootSound = family.SupportsBootSound,
            SupportsGpuMux = family.SupportsGpuMux,
            GpuMuxMask = family.GpuMuxMask,
            InitialGpuMuxMode = 1,
            SupportsDds = family.SupportsDds,
            FanTopologyMask = fanMask,
            SupportsCustomFans = true,
            CpuVendor = cpuVendor,
            CpuName = cpuName,
            GpuName = hasDiscreteGpu ? "NVIDIA GeForce RTX Laptop GPU" : "Integrated Graphics",
            HasDiscreteNvidiaGpu = hasDiscreteGpu,
            ModernStandbyPowerPlans = true,
            SourceDescription = sourceDescription
        };

        return ApplyExplicitOverrides(profile, doc);
    }

    private static SimulationProfile BuildOverrideOnlyProfile(
        string modelName,
        IniDocument doc,
        string sourceDescription)
    {
        var family = ClassifyNs4ModelFamily(modelName);
        var (cpuVendor, cpuName) = InferCpu(doc, modelName);

        var baseline = new SimulationProfile
        {
            Id = SlugifyId(modelName),
            ModelName = modelName,
            SystemFamily = family.SystemFamily,
            BiosVersion = "V1.10",
            Generation = NitroSenseGeneration.NitroSense4Or5,
            GamingInterfaceMajor = 2,
            GamingInterfaceMinor = 0x60,
            OperatingModesListedInSmbios = true,
            HotkeyFunctions = StandardHotkeys,
            ApgeAction = AcerActionFunction.OperatingMode,
            SupportedProfiles = SupportedProfilesSpec.FromProfiles(
                PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Performance),
            HasGamingClass = true,
            GamingMethods = SelectGamingMethods(family.KeyboardType, legacyWmiRgb: false, family.BacklightReadable),
            HasBatteryClass = true,
            BatteryMethods = SimulationProfile.DefaultBatteryMethods,
            HasActionClass = true,
            KeyboardBacklightType = family.KeyboardType,
            GetGamingKBBacklightReadable = family.BacklightReadable,
            SetGamingKBBacklightIsArray = family.EffectsWritable,
            KeyboardBrightnessSteps = family.BrightnessSteps,
            LightingHidZones = family.LightingHidZones,
            LightingHidHasLid = family.LightingHidHasLid,
            BootLogoSmbios0D = family.BootLogoSmbios0D,
            BootLogoWmi08Supported = family.BootLogoWmi08Supported,
            SupportsChargeLimit80 = family.SupportsChargeLimit80,
            SupportsBatteryCalibration = family.SupportsBatteryCalibration,
            SupportsUsbCharging = family.SupportsUsbCharging,
            SupportsWinLock = family.SupportsWinLock,
            WinLockInvertedByte3 = family.WinLockInvertedByte3,
            SupportsLcdOverdrive = family.SupportsLcdOverdrive,
            SupportsBootSound = family.SupportsBootSound,
            SupportsGpuMux = family.SupportsGpuMux,
            GpuMuxMask = family.GpuMuxMask,
            SupportsDds = family.SupportsDds,
            FanTopologyMask = 0x0022,
            SupportsCustomFans = true,
            CpuVendor = cpuVendor,
            CpuName = cpuName,
            HasDiscreteNvidiaGpu = true,
            ModernStandbyPowerPlans = true,
            SourceDescription = sourceDescription
        };

        return ApplyExplicitOverrides(baseline, doc);
    }

    // -------------------------------------------------------------------------
    // Explicit Override Layer (synthetic test / custom INI overrides)
    // -------------------------------------------------------------------------

    private static SimulationProfile ApplyExplicitOverrides(SimulationProfile profile, IniDocument doc)
    {
        var overrides = CollectOverrideValues(doc);
        if (overrides.Count == 0)
            return profile;

        var modelName = profile.ModelName;
        var id = profile.Id;
        var systemFamily = profile.SystemFamily;
        var biosVersion = profile.BiosVersion;
        var generation = profile.Generation;
        var gamingMajor = profile.GamingInterfaceMajor;
        var gamingMinor = profile.GamingInterfaceMinor;
        var operatingModesListed = profile.OperatingModesListedInSmbios;
        var legacyRgbSmbios = profile.LegacyRgbSmbiosFlag;
        var apgeAction = profile.ApgeAction;
        var supportedProfiles = profile.SupportedProfiles;
        var hasEcHid = profile.HasEcHid;
        var ecHidVersion = profile.EcHidVersion;
        var ecHidModes = profile.EcHidModes;
        var ecHidSupportsBacklight = profile.EcHidSupportsBacklight;
        var ecHidBatteryBoost = profile.EcHidBatteryBoost;
        var ecHidAdapter = profile.EcHidAdapter;
        var ecHidModeLimit = profile.EcHidModeLimit;

        var kbType = profile.KeyboardBacklightType;
        var kbReadable = profile.GetGamingKBBacklightReadable;
        var kbEffectsWritable = profile.SetGamingKBBacklightIsArray;
        var legacyWmiRgb = profile.LegacyWmiRgbProtocol;
        var kbSteps = profile.KeyboardBrightnessSteps;
        var lightingHidZones = profile.LightingHidZones;
        var lightingHidHasLid = profile.LightingHidHasLid;

        var bootLogoSmbios0D = profile.BootLogoSmbios0D;
        var bootLogoWmi08 = profile.BootLogoWmi08Supported;
        var supportsChargeLimit80 = profile.SupportsChargeLimit80;
        var supportsBatteryCalibration = profile.SupportsBatteryCalibration;
        var supportsUsbCharging = profile.SupportsUsbCharging;
        var supportsWinLock = profile.SupportsWinLock;
        var winLockInverted = profile.WinLockInvertedByte3;
        var supportsLcdOverdrive = profile.SupportsLcdOverdrive;
        var supportsBootSound = profile.SupportsBootSound;
        var supportsGpuMux = profile.SupportsGpuMux;
        var gpuMuxMask = profile.GpuMuxMask;
        var supportsDds = profile.SupportsDds;
        var fanTopologyMask = profile.FanTopologyMask;
        var supportsCustomFans = profile.SupportsCustomFans;
        var cpuVendor = profile.CpuVendor;
        var cpuName = profile.CpuName;
        var gpuName = profile.GpuName;
        var hasDiscreteGpu = profile.HasDiscreteNvidiaGpu;
        var hasBatteryClass = profile.HasBatteryClass;

        var explicitKeyboardTypeSet = false;
        var explicitLegacyWmiSet = false;
        var explicitStatusOk = (bool?)null;

        if (TryGetString(overrides, out var rawModel, "Model", "ModelName"))
        {
            modelName = NormalizeModelName(rawModel);
            id = SlugifyId(modelName);
            systemFamily = InferSystemFamily(modelName);
        }

        if (TryGetString(overrides, out var rawFamily, "SystemFamily", "Family"))
            systemFamily = rawFamily;

        if (TryGetString(overrides, out var rawBios, "BiosVersion", "BIOS"))
            biosVersion = rawBios;

        if (TryGetString(overrides, out var rawGen, "Generation") && TryParseGeneration(rawGen, out var parsedGen))
            generation = parsedGen;

        if (TryGetString(overrides, out var rawGi, "GamingInterface"))
        {
            if (rawGi.Equals("none", StringComparison.OrdinalIgnoreCase) ||
                rawGi.Equals("null", StringComparison.OrdinalIgnoreCase) ||
                rawGi.Equals("unknown", StringComparison.OrdinalIgnoreCase))
            {
                gamingMajor = null;
                gamingMinor = null;
            }
            else if (TryParseGamingInterface(rawGi, out var maj, out var min))
            {
                gamingMajor = maj;
                gamingMinor = min;
                if (kbType == SimulatedKeyboardBacklightType.FourZoneWmiRgb)
                {
                    var isLegacyVer = !(maj > 2 || (maj == 2 && min >= 0x56));
                    legacyWmiRgb = isLegacyVer;
                    legacyRgbSmbios = isLegacyVer;
                }
            }
        }

        var coolBoostOverride = TryGetBool(overrides, "CoolBoost");
        var opModeOverride = TryGetBool(overrides, "OperatingMode");

        if (coolBoostOverride == true)
        {
            apgeAction = AcerActionFunction.CoolBoost;
        }
        else if (coolBoostOverride == false && apgeAction == AcerActionFunction.CoolBoost)
        {
            apgeAction = AcerActionFunction.Unknown;
        }

        if (opModeOverride == true)
        {
            apgeAction = AcerActionFunction.OperatingMode;
            operatingModesListed = true;
        }
        else if (opModeOverride == false)
        {
            operatingModesListed = false;
            if (apgeAction == AcerActionFunction.OperatingMode)
                apgeAction = coolBoostOverride == true ? AcerActionFunction.CoolBoost : AcerActionFunction.Unknown;
        }

        // SupportedProfiles raw / statusOk / bitmap overrides
        var rawProfilesVal = TryGetUInt64(overrides, "SupportedProfilesRaw");
        explicitStatusOk = TryGetBool(overrides, "SupportedProfilesStatusOk");
        var bitmapVal = TryGetByte(overrides, "SupportedProfilesBitmap");

        if (rawProfilesVal.HasValue || explicitStatusOk.HasValue || bitmapVal.HasValue)
        {
            var statusOk = explicitStatusOk ??
                (rawProfilesVal.HasValue
                    ? (rawProfilesVal.Value & AcerWmiProtocol.ByteMask) == 0
                    : bitmapVal.HasValue || supportedProfiles.StatusOk);

            if (!statusOk)
            {
                supportedProfiles = SupportedProfilesSpec.Unsupported(rawProfilesVal ?? 1UL);
            }
            else
            {
                byte bitmap;
                if (bitmapVal.HasValue)
                {
                    bitmap = bitmapVal.Value;
                }
                else if (rawProfilesVal.HasValue)
                {
                    bitmap = (byte)((rawProfilesVal.Value >> 8) & 0xFF);
                }
                else if (supportedProfiles.Bitmap != 0)
                {
                    bitmap = supportedProfiles.Bitmap;
                }
                else
                {
                    bitmap = SupportedProfilesSpec.FromProfiles(
                        PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Performance).Bitmap;
                }

                var effectiveRaw = rawProfilesVal ?? ((ulong)bitmap << 8);
                supportedProfiles = new SupportedProfilesSpec(effectiveRaw, StatusOk: true, Bitmap: bitmap);
            }
        }

        // Turbo / Eco bit overrides
        var turboOverride = TryGetBool(overrides, "Turbo");
        var ecoOverride = TryGetBool(overrides, "Eco");
        if (turboOverride.HasValue || ecoOverride.HasValue)
        {
            if (supportedProfiles.StatusOk || (explicitStatusOk != false && (turboOverride == true || ecoOverride == true)))
            {
                var bitmap = supportedProfiles.StatusOk
                    ? supportedProfiles.Bitmap
                    : SupportedProfilesSpec.FromProfiles(
                        PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Performance).Bitmap;

                if (turboOverride == true)
                    bitmap |= (byte)(1 << (int)PowerProfile.Turbo);
                else if (turboOverride == false)
                    bitmap &= (byte)(~(1 << (int)PowerProfile.Turbo) & 0xFF);

                if (ecoOverride == true)
                    bitmap |= (byte)(1 << (int)PowerProfile.Eco);
                else if (ecoOverride == false)
                    bitmap &= (byte)(~(1 << (int)PowerProfile.Eco) & 0xFF);

                supportedProfiles = SupportedProfilesSpec.FromBitmap(bitmap);
            }
        }

        // Keyboard overrides
        if (TryGetString(overrides, out var rawKbType, "KeyboardType") &&
            TryParseKeyboardType(rawKbType, out var parsedKbType))
        {
            kbType = parsedKbType;
            explicitKeyboardTypeSet = true;
            ApplyKeyboardTypeDefaults(kbType, gamingMajor, gamingMinor, ref kbReadable, ref kbEffectsWritable, ref legacyWmiRgb, ref legacyRgbSmbios);
        }

        var perKeyOverride = TryGetBool(overrides, "PerKey");
        if (perKeyOverride == true)
        {
            kbType = SimulatedKeyboardBacklightType.LightingHidRgb;
            explicitKeyboardTypeSet = true;
            kbReadable = false;
            kbEffectsWritable = false;
            legacyWmiRgb = false;
            legacyRgbSmbios = false;
            lightingHidZones = 4;
        }
        else if (perKeyOverride == false && kbType == SimulatedKeyboardBacklightType.LightingHidRgb)
        {
            kbType = SimulatedKeyboardBacklightType.SingleColorWmi;
            explicitKeyboardTypeSet = true;
            kbReadable = true;
            kbEffectsWritable = false;
        }

        var fourZoneOverride = TryGetBool(overrides, "FourZoneRgb");
        if (fourZoneOverride == true)
        {
            kbType = SimulatedKeyboardBacklightType.FourZoneWmiRgb;
            explicitKeyboardTypeSet = true;
            ApplyKeyboardTypeDefaults(kbType, gamingMajor, gamingMinor, ref kbReadable, ref kbEffectsWritable, ref legacyWmiRgb, ref legacyRgbSmbios);
        }
        else if (fourZoneOverride == false && kbType == SimulatedKeyboardBacklightType.FourZoneWmiRgb)
        {
            kbType = SimulatedKeyboardBacklightType.SingleColorWmi;
            explicitKeyboardTypeSet = true;
            kbReadable = true;
            kbEffectsWritable = false;
            legacyWmiRgb = false;
            legacyRgbSmbios = false;
        }

        var rgbOverride = TryGetBool(overrides, "RGB");
        if (rgbOverride == true && kbType is not (SimulatedKeyboardBacklightType.FourZoneWmiRgb or SimulatedKeyboardBacklightType.LightingHidRgb))
        {
            kbType = SimulatedKeyboardBacklightType.FourZoneWmiRgb;
            explicitKeyboardTypeSet = true;
            ApplyKeyboardTypeDefaults(kbType, gamingMajor, gamingMinor, ref kbReadable, ref kbEffectsWritable, ref legacyWmiRgb, ref legacyRgbSmbios);
        }
        else if (rgbOverride == false && kbType is SimulatedKeyboardBacklightType.FourZoneWmiRgb or SimulatedKeyboardBacklightType.LightingHidRgb)
        {
            kbType = SimulatedKeyboardBacklightType.SingleColorWmi;
            explicitKeyboardTypeSet = true;
            kbReadable = true;
            kbEffectsWritable = false;
            legacyWmiRgb = false;
            legacyRgbSmbios = false;
        }

        if (TryGetBool(overrides, "LegacyRgb") is { } legacyRgbOverride)
        {
            legacyWmiRgb = legacyRgbOverride;
            legacyRgbSmbios = legacyRgbOverride;
            explicitLegacyWmiSet = true;
        }

        if (TryGetBool(overrides, "BacklightReadable") is { } readableOverride)
            kbReadable = readableOverride;

        if (TryGetBool(overrides, "EffectsWritable") is { } effectsOverride)
            kbEffectsWritable = effectsOverride;

        if (TryGetString(overrides, out var rawSteps, "BrightnessSteps"))
        {
            var parsedSteps = ParseIntList(rawSteps);
            if (parsedSteps.Length >= 2)
                kbSteps = parsedSteps;
        }

        // MUX & DDS
        if (TryGetBool(overrides, "MUX") is { } muxOverride)
        {
            supportsGpuMux = muxOverride;
            if (muxOverride)
            {
                if (gpuMuxMask == 0)
                    gpuMuxMask = supportsDds ? (byte)0x07 : (byte)0x03;
            }
            else
            {
                gpuMuxMask = 0;
                supportsDds = false;
            }
        }

        if (TryGetBool(overrides, "DDS") is { } ddsOverride)
        {
            supportsDds = ddsOverride;
            if (ddsOverride)
            {
                supportsGpuMux = true;
                gpuMuxMask = 0x07;
            }
            else if (supportsGpuMux && gpuMuxMask == 0x07)
            {
                gpuMuxMask = 0x03;
            }
        }

        // BootLogo
        if (TryGetBool(overrides, "BootLogo") is { } bootLogoOverride)
        {
            bootLogoSmbios0D = bootLogoOverride ? (ushort)1 : null;
            bootLogoWmi08 = bootLogoOverride;
        }

        // Battery / Fans / WinLock / Misc
        if (TryGetBool(overrides, "BatteryChargeLimit") is { } chargeLimitOverride)
        {
            supportsChargeLimit80 = chargeLimitOverride;
            if (chargeLimitOverride)
                hasBatteryClass = true;
        }

        if (TryGetBool(overrides, "BatteryCalibration") is { } calOverride)
        {
            supportsBatteryCalibration = calOverride;
            if (calOverride)
                hasBatteryClass = true;
        }

        if (TryGetBool(overrides, "UsbCharging") is { } usbOverride)
            supportsUsbCharging = usbOverride;

        if (TryGetBool(overrides, "FanControl") is { } fanControlOverride)
            supportsCustomFans = fanControlOverride;

        if (TryGetUInt16(overrides, "FanTopologyMask") is { } fanMaskOverride && fanMaskOverride != 0)
            fanTopologyMask = fanMaskOverride;

        if (TryGetBool(overrides, "WinLock") is { } winLockOverride)
        {
            supportsWinLock = winLockOverride;
            if (winLockOverride)
                winLockInverted = true;
        }

        if (TryGetBool(overrides, "LcdOverdrive") is { } odOverride)
            supportsLcdOverdrive = odOverride;

        if (TryGetBool(overrides, "BootSound") is { } bootSoundOverride)
            supportsBootSound = bootSoundOverride;

        // EC HID override
        if (TryGetBool(overrides, "EcHid") is { } ecHidOverride)
        {
            hasEcHid = ecHidOverride;
            if (ecHidOverride)
            {
                ecHidVersion ??= "0.7";
                ecHidModes = ExtractModesFromBitmap(supportedProfiles.StatusOk ? supportedProfiles.Bitmap : (byte)0x73);
                if (ecHidModes.Length == 0)
                {
                    ecHidModes =
                    [
                        PowerProfile.Eco,
                        PowerProfile.Quiet,
                        PowerProfile.Balanced,
                        PowerProfile.Performance,
                        PowerProfile.Turbo
                    ];
                }
                ecHidSupportsBacklight = true;
                ecHidBatteryBoost ??= 1;
                ecHidAdapter ??= 1;
                ecHidModeLimit ??= 0;

                if (!explicitKeyboardTypeSet && kbType is SimulatedKeyboardBacklightType.SingleColorWmi or SimulatedKeyboardBacklightType.SingleColorWriteOnly)
                {
                    kbType = SimulatedKeyboardBacklightType.SingleColorEcHid;
                    kbReadable = false;
                }
            }
            else
            {
                ecHidVersion = null;
                ecHidModes = Array.Empty<PowerProfile>();
                ecHidSupportsBacklight = false;
                ecHidBatteryBoost = null;
                ecHidAdapter = null;
                ecHidModeLimit = null;
                if (!explicitKeyboardTypeSet && kbType == SimulatedKeyboardBacklightType.SingleColorEcHid)
                {
                    kbType = SimulatedKeyboardBacklightType.SingleColorWmi;
                    kbReadable = true;
                }
            }
        }
        else if (hasEcHid && (turboOverride.HasValue || ecoOverride.HasValue))
        {
            var modeSet = new List<PowerProfile>(ecHidModes);
            if (turboOverride == true && !modeSet.Contains(PowerProfile.Turbo))
                modeSet.Add(PowerProfile.Turbo);
            else if (turboOverride == false)
                modeSet.Remove(PowerProfile.Turbo);

            if (ecoOverride == true && !modeSet.Contains(PowerProfile.Eco))
                modeSet.Add(PowerProfile.Eco);
            else if (ecoOverride == false)
                modeSet.Remove(PowerProfile.Eco);

            ecHidModes = modeSet.ToArray();
        }

        if (TryGetString(overrides, out var rawCpuVendor, "CpuVendor"))
            cpuVendor = rawCpuVendor;
        if (TryGetString(overrides, out var rawCpuName, "CpuName"))
            cpuName = rawCpuName;
        if (TryGetString(overrides, out var rawGpuName, "GpuName"))
            gpuName = rawGpuName;
        if (TryGetBool(overrides, "HasDiscreteNvidiaGpu") is { } dgpuOverride)
            hasDiscreteGpu = dgpuOverride;

        // Keep legacy flag aligned if user toggled RGB type without explicitly overriding LegacyRgb
        if (!explicitLegacyWmiSet && kbType != SimulatedKeyboardBacklightType.FourZoneWmiRgb)
        {
            legacyWmiRgb = false;
            legacyRgbSmbios = false;
        }

        return profile with
        {
            Id = id,
            ModelName = modelName,
            SystemFamily = systemFamily,
            BiosVersion = biosVersion,
            Generation = generation,
            GamingInterfaceMajor = gamingMajor,
            GamingInterfaceMinor = gamingMinor,
            OperatingModesListedInSmbios = operatingModesListed,
            LegacyRgbSmbiosFlag = legacyRgbSmbios,
            ApgeAction = apgeAction,
            SupportedProfiles = supportedProfiles,
            GamingMethods = SelectGamingMethods(kbType, legacyWmiRgb, kbReadable),
            HasBatteryClass = hasBatteryClass,
            BatteryMethods = hasBatteryClass ? SimulationProfile.DefaultBatteryMethods : Array.Empty<string>(),
            HasEcHid = hasEcHid,
            EcHidVersion = ecHidVersion,
            EcHidModes = ecHidModes,
            EcHidSupportsBacklight = ecHidSupportsBacklight,
            EcHidBatteryBoost = ecHidBatteryBoost,
            EcHidAdapter = ecHidAdapter,
            EcHidModeLimit = ecHidModeLimit,
            KeyboardBacklightType = kbType,
            GetGamingKBBacklightReadable = kbReadable,
            SetGamingKBBacklightIsArray = kbEffectsWritable,
            LegacyWmiRgbProtocol = legacyWmiRgb,
            KeyboardBrightnessSteps = kbSteps,
            LightingHidZones = lightingHidZones,
            LightingHidHasLid = lightingHidHasLid,
            BootLogoSmbios0D = bootLogoSmbios0D,
            BootLogoWmi08Supported = bootLogoWmi08,
            SupportsChargeLimit80 = supportsChargeLimit80,
            SupportsBatteryCalibration = supportsBatteryCalibration,
            SupportsUsbCharging = supportsUsbCharging,
            SupportsWinLock = supportsWinLock,
            WinLockInvertedByte3 = winLockInverted,
            SupportsLcdOverdrive = supportsLcdOverdrive,
            SupportsBootSound = supportsBootSound,
            SupportsGpuMux = supportsGpuMux,
            GpuMuxMask = gpuMuxMask,
            SupportsDds = supportsDds,
            FanTopologyMask = fanTopologyMask,
            SupportsCustomFans = supportsCustomFans,
            CpuVendor = cpuVendor,
            CpuName = cpuName,
            GpuName = gpuName,
            HasDiscreteNvidiaGpu = hasDiscreteGpu
        };
    }

    // -------------------------------------------------------------------------
    // Model-Family & Hardware Inference Helpers (also shared internally with ZIP loader)
    // -------------------------------------------------------------------------

    internal readonly record struct ModelFamilyHardwareDefaults(
        string SystemFamily,
        SimulatedKeyboardBacklightType KeyboardType,
        bool BacklightReadable,
        bool EffectsWritable,
        int[] BrightnessSteps,
        int LightingHidZones,
        bool LightingHidHasLid,
        bool HasEcLightBars,
        byte? AcSupportFlags,
        ushort? BootLogoSmbios0D,
        bool BootLogoWmi08Supported,
        bool SupportsChargeLimit80,
        bool SupportsBatteryCalibration,
        bool SupportsUsbCharging,
        bool SupportsWinLock,
        bool WinLockInvertedByte3,
        bool SupportsLcdOverdrive,
        bool SupportsBootSound,
        bool SupportsGpuMux,
        byte GpuMuxMask,
        bool SupportsDds);

    internal static ModelFamilyHardwareDefaults ClassifyNs4ModelFamily(string modelName)
    {
        var safeModel = modelName ?? string.Empty;
        var upper = safeModel.ToUpperInvariant();

        // 1. Nitro V 15 (ANV15-41/42/51/52)
        if (upper.Contains("ANV15-", StringComparison.Ordinal))
        {
            var isAnv15_41 = upper.Contains("ANV15-41", StringComparison.Ordinal);
            return new ModelFamilyHardwareDefaults(
                SystemFamily: "Nitro",
                KeyboardType: SimulatedKeyboardBacklightType.SingleColorWmi,
                BacklightReadable: true,
                EffectsWritable: false,
                BrightnessSteps: isAnv15_41 ? [0, 50, 100] : [0, 25, 50, 75, 100],
                LightingHidZones: 4,
                LightingHidHasLid: false,
                HasEcLightBars: false,
                AcSupportFlags: null,
                BootLogoSmbios0D: null,
                BootLogoWmi08Supported: false,
                SupportsChargeLimit80: true,
                SupportsBatteryCalibration: true,
                SupportsUsbCharging: true,
                SupportsWinLock: true,
                WinLockInvertedByte3: true,
                SupportsLcdOverdrive: false,
                SupportsBootSound: true,
                SupportsGpuMux: false,
                GpuMuxMask: 0,
                SupportsDds: false);
        }

        // 2. Nitro V 14 / 16 / 17 (ANV14-*, ANV16-*, ANV17-*)
        if (upper.Contains("ANV14-", StringComparison.Ordinal) ||
            upper.Contains("ANV16-", StringComparison.Ordinal) ||
            upper.Contains("ANV17-", StringComparison.Ordinal))
        {
            return new ModelFamilyHardwareDefaults(
                SystemFamily: "Nitro",
                KeyboardType: SimulatedKeyboardBacklightType.SingleColorWmi,
                BacklightReadable: true,
                EffectsWritable: false,
                BrightnessSteps: [0, 25, 50, 75, 100],
                LightingHidZones: 4,
                LightingHidHasLid: false,
                HasEcLightBars: false,
                AcSupportFlags: 0x06,
                BootLogoSmbios0D: 1,
                BootLogoWmi08Supported: true,
                SupportsChargeLimit80: true,
                SupportsBatteryCalibration: true,
                SupportsUsbCharging: true,
                SupportsWinLock: true,
                WinLockInvertedByte3: true,
                SupportsLcdOverdrive: true,
                SupportsBootSound: true,
                SupportsGpuMux: true,
                GpuMuxMask: 0x07,
                SupportsDds: true);
        }

        // 3. Transitional 2022 Nitro 5 (AN515-58, AN517-55)
        if (upper.Contains("AN515-58", StringComparison.Ordinal) ||
            upper.Contains("AN517-55", StringComparison.Ordinal))
        {
            return new ModelFamilyHardwareDefaults(
                SystemFamily: "Nitro",
                KeyboardType: SimulatedKeyboardBacklightType.FourZoneWmiRgb,
                BacklightReadable: true,
                EffectsWritable: true,
                BrightnessSteps: [0, 25, 50, 75, 100],
                LightingHidZones: 4,
                LightingHidHasLid: false,
                HasEcLightBars: false,
                AcSupportFlags: null,
                BootLogoSmbios0D: null,
                BootLogoWmi08Supported: false,
                SupportsChargeLimit80: true,
                SupportsBatteryCalibration: true,
                SupportsUsbCharging: true,
                SupportsWinLock: true,
                WinLockInvertedByte3: true,
                SupportsLcdOverdrive: true,
                SupportsBootSound: true,
                SupportsGpuMux: true,
                GpuMuxMask: 0x03,
                SupportsDds: false);
        }

        // 4. Modern Nitro 14 / 16 / 17 & T7001
        if (upper.Contains("AN14-", StringComparison.Ordinal) ||
            upper.Contains("AN16-", StringComparison.Ordinal) ||
            upper.Contains("AN16S-", StringComparison.Ordinal) ||
            upper.Contains("AN17-", StringComparison.Ordinal) ||
            upper.Contains("T7001", StringComparison.Ordinal))
        {
            return new ModelFamilyHardwareDefaults(
                SystemFamily: "Nitro",
                KeyboardType: SimulatedKeyboardBacklightType.FourZoneWmiRgb,
                BacklightReadable: true,
                EffectsWritable: true,
                BrightnessSteps: [0, 25, 50, 75, 100],
                LightingHidZones: 4,
                LightingHidHasLid: false,
                HasEcLightBars: false,
                AcSupportFlags: 0x06,
                BootLogoSmbios0D: 1,
                BootLogoWmi08Supported: true,
                SupportsChargeLimit80: true,
                SupportsBatteryCalibration: true,
                SupportsUsbCharging: true,
                SupportsWinLock: true,
                WinLockInvertedByte3: true,
                SupportsLcdOverdrive: true,
                SupportsBootSound: true,
                SupportsGpuMux: true,
                GpuMuxMask: 0x07,
                SupportsDds: true);
        }

        // 5. Transitional 2022 Predator Helios 300 (PH315-55 / PH3D15-71, gaming interface 2.91)
        if (upper.Contains("PH315-55", StringComparison.Ordinal) ||
            upper.Contains("PH3D15-71", StringComparison.Ordinal))
        {
            return new ModelFamilyHardwareDefaults(
                SystemFamily: "Predator",
                KeyboardType: SimulatedKeyboardBacklightType.LightingHidRgb,
                BacklightReadable: false,
                EffectsWritable: false,
                BrightnessSteps: [0, 25, 50, 75, 100],
                LightingHidZones: 4,
                LightingHidHasLid: false,
                HasEcLightBars: false,
                AcSupportFlags: null,
                BootLogoSmbios0D: 1,
                BootLogoWmi08Supported: true,
                SupportsChargeLimit80: true,
                SupportsBatteryCalibration: true,
                SupportsUsbCharging: true,
                SupportsWinLock: true,
                WinLockInvertedByte3: true,
                SupportsLcdOverdrive: true,
                SupportsBootSound: true,
                SupportsGpuMux: true,
                GpuMuxMask: 0x03,
                SupportsDds: false);
        }

        // 6. Predator Helios / Helios Neo / Triton / Triton Neo / Triton X (2023+)
        if (IsPredatorModel(upper))
        {
            return new ModelFamilyHardwareDefaults(
                SystemFamily: "Predator",
                KeyboardType: SimulatedKeyboardBacklightType.LightingHidRgb,
                BacklightReadable: false,
                EffectsWritable: false,
                BrightnessSteps: [0, 25, 50, 75, 100],
                LightingHidZones: 4,
                LightingHidHasLid: true,
                HasEcLightBars: true,
                AcSupportFlags: 0x06,
                BootLogoSmbios0D: 1,
                BootLogoWmi08Supported: true,
                SupportsChargeLimit80: true,
                SupportsBatteryCalibration: true,
                SupportsUsbCharging: true,
                SupportsWinLock: true,
                WinLockInvertedByte3: true,
                SupportsLcdOverdrive: true,
                SupportsBootSound: true,
                SupportsGpuMux: true,
                GpuMuxMask: 0x07,
                SupportsDds: true);
        }

        // 6. Generic fallback for other Nitro / Acer models
        return new ModelFamilyHardwareDefaults(
            SystemFamily: InferSystemFamily(safeModel),
            KeyboardType: SimulatedKeyboardBacklightType.SingleColorWmi,
            BacklightReadable: true,
            EffectsWritable: false,
            BrightnessSteps: [0, 25, 50, 75, 100],
            LightingHidZones: 4,
            LightingHidHasLid: false,
            HasEcLightBars: false,
            AcSupportFlags: null,
            BootLogoSmbios0D: null,
            BootLogoWmi08Supported: false,
            SupportsChargeLimit80: true,
            SupportsBatteryCalibration: true,
            SupportsUsbCharging: true,
            SupportsWinLock: true,
            WinLockInvertedByte3: true,
            SupportsLcdOverdrive: true,
            SupportsBootSound: true,
            SupportsGpuMux: false,
            GpuMuxMask: 0,
            SupportsDds: false);
    }

    internal static string InferSystemFamily(string modelName)
    {
        var upper = (modelName ?? string.Empty).ToUpperInvariant();
        if (IsPredatorModel(upper))
            return "Predator";
        if (upper.Contains("NITRO", StringComparison.Ordinal) ||
            upper.Contains("AN5", StringComparison.Ordinal) ||
            upper.Contains("AN1", StringComparison.Ordinal) ||
            upper.Contains("ANV", StringComparison.Ordinal) ||
            upper.Contains("ANX", StringComparison.Ordinal) ||
            upper.Contains("T7001", StringComparison.Ordinal))
            return "Nitro";
        return "Acer";
    }

    internal static string InferCpuVendorFromModelOrName(string? cpuName, string modelName)
    {
        if (!string.IsNullOrWhiteSpace(cpuName))
        {
            if (cpuName.Contains("AMD", StringComparison.OrdinalIgnoreCase) ||
                cpuName.Contains("Ryzen", StringComparison.OrdinalIgnoreCase))
                return "AMD";
            if (cpuName.Contains("Intel", StringComparison.OrdinalIgnoreCase) ||
                cpuName.Contains("Core", StringComparison.OrdinalIgnoreCase))
                return "Intel";
        }

        if (AmdModelSuffixRegex.IsMatch(modelName))
            return "AMD";
        if (IntelModelSuffixRegex.IsMatch(modelName))
            return "Intel";

        return IsPredatorModel(modelName.ToUpperInvariant()) ? "Intel" : "AMD";
    }

    internal static string SlugifyId(string modelName)
    {
        var sb = new StringBuilder(modelName.Length);
        var lastWasDash = false;
        foreach (var ch in modelName.Trim())
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(char.ToLowerInvariant(ch));
                lastWasDash = false;
            }
            else if (!lastWasDash && sb.Length > 0)
            {
                sb.Append('-');
                lastWasDash = true;
            }
        }

        var result = sb.ToString().Trim('-');
        return result.Length > 0 ? result : "custom-profile";
    }

    internal static string[] SelectGamingMethods(
        SimulatedKeyboardBacklightType kbType,
        bool legacyWmiRgb,
        bool backlightReadable)
    {
        if (kbType == SimulatedKeyboardBacklightType.FourZoneWmiRgb)
        {
            return legacyWmiRgb && !backlightReadable
                ? SimulationProfile.DefaultLegacy31RgbGamingMethods
                : SimulationProfile.DefaultModernRgbGamingMethods;
        }

        return SimulationProfile.DefaultModernGamingMethods;
    }

    private static bool IsPredatorModel(string upperModelName) =>
        upperModelName.Contains("PREDATOR", StringComparison.Ordinal) ||
        ContainsModelTokenPrefix(upperModelName, "PHN") ||
        ContainsModelTokenPrefix(upperModelName, "PTN") ||
        ContainsModelTokenPrefix(upperModelName, "PTX") ||
        ContainsModelTokenPrefix(upperModelName, "PH") ||
        ContainsModelTokenPrefix(upperModelName, "PT");

    private static bool ContainsModelTokenPrefix(string upper, string prefix)
    {
        var idx = upper.IndexOf(prefix, StringComparison.Ordinal);
        while (idx >= 0)
        {
            var boundaryBefore = idx == 0 || !char.IsLetterOrDigit(upper[idx - 1]);
            var afterIdx = idx + prefix.Length;
            var digitAfter = afterIdx < upper.Length && (char.IsDigit(upper[afterIdx]) || upper[afterIdx] == 'N' || upper[afterIdx] == 'X');
            if (boundaryBefore && digitAfter)
                return true;
            idx = upper.IndexOf(prefix, idx + 1, StringComparison.Ordinal);
        }
        return false;
    }

    private static (byte Major, byte Minor) InferNs4GamingInterface(string modelName)
    {
        var upper = modelName.ToUpperInvariant();
        if (upper.Contains("AN515-58", StringComparison.Ordinal) ||
            upper.Contains("AN517-55", StringComparison.Ordinal))
            return (2, 0x56); // 2.86

        if (upper.Contains("PH315-55", StringComparison.Ordinal) ||
            upper.Contains("PH3D15-71", StringComparison.Ordinal))
            return (2, 0x5B); // 2.91

        return (2, 0x60); // 2.96
    }

    private static (string Vendor, string Name) InferCpu(IniDocument doc, string modelName)
    {
        var rawCpu = TryGetCpuNameFromSection(doc.GetSection("OC_CPU"))
            ?? TryGetCpuNameFromSection(doc.GetSection("PL_CPU"));

        var vendor = InferCpuVendorFromModelOrName(rawCpu, modelName);
        var name = !string.IsNullOrWhiteSpace(rawCpu)
            ? rawCpu
            : string.Equals(vendor, "AMD", StringComparison.OrdinalIgnoreCase)
                ? "AMD Ryzen Mobile Processor"
                : "Intel Core Mobile Processor";
        return (vendor, name);
    }

    private static string? TryGetCpuNameFromSection(IniSection? section)
    {
        if (section == null) return null;
        if (section.Values.TryGetValue("CPUName1", out var cpu1) && !string.IsNullOrWhiteSpace(cpu1))
            return cpu1.Trim();

        foreach (var kv in section.Entries)
        {
            if (kv.Key.StartsWith("CPUName", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(kv.Value))
                return kv.Value.Trim();
        }

        return null;
    }

    private static bool InferDiscreteNvidiaGpu(IniDocument doc, bool defaultValue)
    {
        var ocGpuCount = TryGetInt(doc, "OC_GPU", "Count");
        if (ocGpuCount.HasValue)
            return ocGpuCount.Value > 0 || HasNvidiaPciSection(doc);

        if (HasPciSections(doc))
            return HasNvidiaPciSection(doc) || defaultValue;

        return defaultValue;
    }

    private static bool HasNvidiaPciSection(IniDocument doc) =>
        doc.Sections.Any(s =>
            s.Name.StartsWith("PCI\\", StringComparison.OrdinalIgnoreCase) &&
            s.Name.Contains("VEN_10DE", StringComparison.OrdinalIgnoreCase));

    private static (List<PowerProfile> Modes, bool UsesModernNaming) ParsePciPowerModes(IniDocument doc)
    {
        var modes = new List<PowerProfile>();
        var seen = new HashSet<PowerProfile>();
        bool sawBalancedKey = false;
        bool sawPerformanceKey = false;
        bool sawTurboKey = false;

        foreach (var section in doc.Sections)
        {
            if (!section.Name.StartsWith("PCI\\", StringComparison.OrdinalIgnoreCase))
                continue;

            foreach (var key in section.Values.Keys)
            {
                if (key.Equals("Quiet", StringComparison.OrdinalIgnoreCase))
                {
                    if (seen.Add(PowerProfile.Quiet)) modes.Add(PowerProfile.Quiet);
                }
                else if (key.Equals("Balanced", StringComparison.OrdinalIgnoreCase))
                {
                    sawBalancedKey = true;
                    if (seen.Add(PowerProfile.Balanced)) modes.Add(PowerProfile.Balanced);
                }
                else if (key.Equals("Default", StringComparison.OrdinalIgnoreCase))
                {
                    if (seen.Add(PowerProfile.Balanced)) modes.Add(PowerProfile.Balanced);
                }
                else if (key.Equals("Performance", StringComparison.OrdinalIgnoreCase))
                {
                    sawPerformanceKey = true;
                    if (seen.Add(PowerProfile.Performance)) modes.Add(PowerProfile.Performance);
                }
                else if (key.Equals("Extreme", StringComparison.OrdinalIgnoreCase))
                {
                    if (seen.Add(PowerProfile.Performance)) modes.Add(PowerProfile.Performance);
                }
                else if (key.Equals("Turbo", StringComparison.OrdinalIgnoreCase))
                {
                    sawTurboKey = true;
                    if (seen.Add(PowerProfile.Turbo)) modes.Add(PowerProfile.Turbo);
                }
                else if (key.Equals("Eco", StringComparison.OrdinalIgnoreCase))
                {
                    if (seen.Add(PowerProfile.Eco)) modes.Add(PowerProfile.Eco);
                }
            }
        }

        return (modes, sawBalancedKey && sawPerformanceKey && sawTurboKey);
    }

    private static void EnsureBaselinePowerModes(List<PowerProfile> modes)
    {
        if (!modes.Contains(PowerProfile.Quiet)) modes.Add(PowerProfile.Quiet);
        if (!modes.Contains(PowerProfile.Balanced)) modes.Add(PowerProfile.Balanced);
        if (!modes.Contains(PowerProfile.Performance)) modes.Add(PowerProfile.Performance);
    }

    private static ushort ParseFanSupportMask(IniDocument doc)
    {
        var fanSupport = doc.GetSection("FanSupport");
        if (fanSupport == null)
            return 0x0022;

        ushort mask = 0;
        if ((TryGetInt(fanSupport, "CPU") ?? 0) >= 1) mask |= 0x0002;
        var gpuCount = TryGetInt(fanSupport, "GPU") ?? 0;
        if (gpuCount >= 1) mask |= 0x0020;
        if (gpuCount >= 2) mask |= 0x0100;
        if ((TryGetInt(fanSupport, "System") ?? 0) >= 1) mask |= 0x0008;

        return mask != 0 ? mask : (ushort)0x0022;
    }

    private static bool SectionFunValuesContain(IniSection section, string needle)
    {
        foreach (var kv in section.Entries)
        {
            if (kv.Key.StartsWith("FUN", StringComparison.OrdinalIgnoreCase) &&
                kv.Value.Contains(needle, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        // Fallback: also inspect non-FUN values if an INI uses custom keys inside the section
        foreach (var kv in section.Entries)
        {
            if (kv.Value.Contains(needle, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static IReadOnlyList<AcerHotkeyRecord> BuildHotkeys(bool timeoutSupported, bool includeTouchpad)
    {
        if (includeTouchpad && timeoutSupported) return StandardHotkeys;
        if (timeoutSupported) return BacklightOnlyHotkey;
        return Array.Empty<AcerHotkeyRecord>();
    }

    private static void ApplyKeyboardTypeDefaults(
        SimulatedKeyboardBacklightType kbType,
        byte? gamingMajor,
        byte? gamingMinor,
        ref bool kbReadable,
        ref bool kbEffectsWritable,
        ref bool legacyWmiRgb,
        ref bool legacyRgbSmbios)
    {
        switch (kbType)
        {
            case SimulatedKeyboardBacklightType.FourZoneWmiRgb:
            {
                var isLegacy = !(gamingMajor > 2 || (gamingMajor == 2 && gamingMinor >= 0x56));
                kbReadable = !isLegacy;
                kbEffectsWritable = true;
                legacyWmiRgb = isLegacy;
                legacyRgbSmbios = isLegacy;
                break;
            }
            case SimulatedKeyboardBacklightType.LightingHidRgb:
                kbReadable = false;
                kbEffectsWritable = false;
                legacyWmiRgb = false;
                legacyRgbSmbios = false;
                break;
            case SimulatedKeyboardBacklightType.SingleColorWmi:
                kbReadable = true;
                kbEffectsWritable = false;
                legacyWmiRgb = false;
                legacyRgbSmbios = false;
                break;
            case SimulatedKeyboardBacklightType.SingleColorWriteOnly:
            case SimulatedKeyboardBacklightType.SingleColorEcHid:
            case SimulatedKeyboardBacklightType.None:
                kbReadable = false;
                kbEffectsWritable = false;
                legacyWmiRgb = false;
                legacyRgbSmbios = false;
                break;
        }
    }

    // -------------------------------------------------------------------------
    // Schema Detection & INI Parser
    // -------------------------------------------------------------------------

    private static bool HasNs3Sections(IniDocument doc) =>
        doc.Sections.Any(s => Ns3MarkerSections.Contains(s.Name));

    private static bool HasHwSupportSections(IniDocument doc) =>
        doc.Sections.Any(s => Ns3HwSupportSections.Contains(s.Name));

    private static bool HasPciSections(IniDocument doc) =>
        doc.Sections.Any(s => s.Name.StartsWith("PCI\\", StringComparison.OrdinalIgnoreCase));

    private static bool HasNs4Sections(IniDocument doc) =>
        doc.Sections.Any(s =>
            Ns4MarkerSections.Contains(s.Name) ||
            s.Name.StartsWith("PCI\\", StringComparison.OrdinalIgnoreCase));

    private static bool HasOverrideSections(IniDocument doc) =>
        doc.Sections.Any(s => OverrideSectionSet.Contains(s.Name));

    private static bool IsNonModelDocument(IniDocument doc, bool hasNs3, bool hasNs4, bool hasOverrides)
    {
        if (hasNs3 || hasNs4 || hasOverrides)
            return false;

        // If any section is a known lookup table (e.g. [RGBDevice], [Aspire], [Predator], [Swift])
        // and there are no model/feature/OC/PCI/override sections, classify as non-model lookup config.
        return doc.Sections.Any(s =>
            NonModelLookupSections.Contains(s.Name) ||
            s.Name.StartsWith("RGBDevice", StringComparison.OrdinalIgnoreCase));
    }

    private static Dictionary<string, string> CollectOverrideValues(IniDocument doc)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var sectionName in OverrideSectionOrder)
        {
            var section = doc.GetSection(sectionName);
            if (section == null) continue;
            foreach (var kv in section.Entries)
                result[kv.Key] = kv.Value;
        }
        return result;
    }

    private static IniDocument ParseIniDocument(string content)
    {
        var doc = new IniDocument();
        IniSection? currentSection = null;

        using var reader = new StringReader(content);
        bool firstLine = true;
        while (reader.ReadLine() is { } rawLine)
        {
            var line = rawLine;
            if (firstLine)
            {
                firstLine = false;
                if (line.Length > 0 && line[0] == '\uFEFF')
                    line = line[1..];
            }

            line = line.Trim();
            if (line.Length == 0 || line[0] == ';' || line[0] == '#')
                continue;

            if (line[0] == '[')
            {
                var closeIdx = line.IndexOf(']');
                if (closeIdx > 1)
                {
                    var sectionName = line[1..closeIdx].Trim();
                    if (sectionName.Length > 0)
                        currentSection = doc.GetOrAddSection(sectionName);
                }
                continue;
            }

            if (currentSection == null)
                continue;

            // Support both '=' and ':' delimiters (e.g., HW_Support.ini uses "Type:1").
            var sepIdx = line.IndexOfAny(['=', ':']);
            if (sepIdx <= 0)
                continue;

            var key = line[..sepIdx].Trim();
            var value = line[(sepIdx + 1)..].Trim();
            if (key.Length == 0)
                continue;

            currentSection.Set(key, value);
        }

        return doc;
    }

    private static void MergeIniDocument(IniDocument target, IniDocument source)
    {
        foreach (var srcSection in source.Sections)
        {
            var dstSection = target.GetOrAddSection(srcSection.Name);
            foreach (var kv in srcSection.Entries)
                dstSection.Set(kv.Key, kv.Value);
        }
    }

    private static string? FindSiblingFile(string folderPath, string fileName)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
            return null;

        var direct = Path.Combine(folderPath, fileName);
        if (File.Exists(direct))
            return direct;

        foreach (var candidate in Directory.EnumerateFiles(folderPath, "*.ini", SearchOption.TopDirectoryOnly))
        {
            if (Path.GetFileName(candidate).Equals(fileName, StringComparison.OrdinalIgnoreCase))
                return candidate;
        }

        return null;
    }

    private static string NormalizeModelName(string? modelName)
    {
        var trimmed = modelName?.Trim();
        return string.IsNullOrWhiteSpace(trimmed) ? "Unknown Acer Model" : trimmed;
    }

    // -------------------------------------------------------------------------
    // Primitive Parsers
    // -------------------------------------------------------------------------

    private static int? TryGetInt(IniDocument doc, string sectionName, string key) =>
        TryGetInt(doc.GetSection(sectionName), key);

    private static int? TryGetInt(IniSection? section, string key)
    {
        if (section == null || !section.Values.TryGetValue(key, out var raw))
            return null;
        return TryParseInt(raw, out var value) ? value : null;
    }

    private static bool TryGetString(Dictionary<string, string> map, out string value, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (map.TryGetValue(key, out var raw) && !string.IsNullOrWhiteSpace(raw))
            {
                value = raw.Trim();
                return true;
            }
        }
        value = string.Empty;
        return false;
    }

    private static bool? TryGetBool(Dictionary<string, string> map, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (map.TryGetValue(key, out var raw) && TryParseBool(raw, out var parsed))
                return parsed;
        }
        return null;
    }

    private static byte? TryGetByte(Dictionary<string, string> map, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (map.TryGetValue(key, out var raw) && TryParseUInt64(raw, out var parsed) && parsed <= byte.MaxValue)
                return (byte)parsed;
        }
        return null;
    }

    private static ushort? TryGetUInt16(Dictionary<string, string> map, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (map.TryGetValue(key, out var raw) && TryParseUInt64(raw, out var parsed) && parsed <= ushort.MaxValue)
                return (ushort)parsed;
        }
        return null;
    }

    private static ulong? TryGetUInt64(Dictionary<string, string> map, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (map.TryGetValue(key, out var raw) && TryParseUInt64(raw, out var parsed))
                return parsed;
        }
        return null;
    }

    private static bool TryParseInt(string raw, out int value)
    {
        var s = raw.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return int.TryParse(s[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
        return int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    private static bool TryParseUInt64(string raw, out ulong value)
    {
        var s = raw.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return ulong.TryParse(s[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
        return ulong.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    private static bool TryParseBool(string raw, out bool value)
    {
        var s = raw.Trim();
        if (s.Equals("true", StringComparison.OrdinalIgnoreCase) ||
            s.Equals("1", StringComparison.Ordinal) ||
            s.Equals("yes", StringComparison.OrdinalIgnoreCase) ||
            s.Equals("on", StringComparison.OrdinalIgnoreCase))
        {
            value = true;
            return true;
        }

        if (s.Equals("false", StringComparison.OrdinalIgnoreCase) ||
            s.Equals("0", StringComparison.Ordinal) ||
            s.Equals("no", StringComparison.OrdinalIgnoreCase) ||
            s.Equals("off", StringComparison.OrdinalIgnoreCase))
        {
            value = false;
            return true;
        }

        value = false;
        return false;
    }

    private static bool TryParseGeneration(string raw, out NitroSenseGeneration generation)
    {
        var s = raw.Trim();
        if (s.Equals("NitroSense3", StringComparison.OrdinalIgnoreCase) ||
            s.Equals("NS3", StringComparison.OrdinalIgnoreCase) ||
            s.Equals("3", StringComparison.Ordinal))
        {
            generation = NitroSenseGeneration.NitroSense3;
            return true;
        }

        if (s.Equals("NitroSense4Or5", StringComparison.OrdinalIgnoreCase) ||
            s.Equals("NS4", StringComparison.OrdinalIgnoreCase) ||
            s.Equals("NS5", StringComparison.OrdinalIgnoreCase) ||
            s.Equals("NS4Or5", StringComparison.OrdinalIgnoreCase) ||
            s.Equals("4", StringComparison.Ordinal) ||
            s.Equals("5", StringComparison.Ordinal))
        {
            generation = NitroSenseGeneration.NitroSense4Or5;
            return true;
        }

        generation = NitroSenseGeneration.NitroSense4Or5;
        return false;
    }

    internal static bool TryParseGamingInterface(string raw, out byte major, out byte minor)
    {
        major = 0;
        minor = 0;
        var match = GamingVersionRegex.Match(raw);
        if (!match.Success)
            return false;

        if (!byte.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out major))
            return false;

        var minorText = match.Groups[2].Value;
        if (minorText.Length == 1)
            minorText += "0"; // e.g., "2.8" -> 2.80

        return byte.TryParse(minorText, NumberStyles.Integer, CultureInfo.InvariantCulture, out minor);
    }

    private static bool TryParseKeyboardType(string raw, out SimulatedKeyboardBacklightType kbType)
    {
        var s = raw.Trim();
        if (Enum.TryParse(s, ignoreCase: true, out kbType))
            return true;

        var normalized = s.Replace("-", string.Empty, StringComparison.Ordinal)
                          .Replace("_", string.Empty, StringComparison.Ordinal)
                          .Replace(" ", string.Empty, StringComparison.Ordinal)
                          .ToLowerInvariant();

        switch (normalized)
        {
            case "none":
            case "disabled":
                kbType = SimulatedKeyboardBacklightType.None;
                return true;
            case "single":
            case "singlecolor":
            case "wmi":
                kbType = SimulatedKeyboardBacklightType.SingleColorWmi;
                return true;
            case "writeonly":
            case "singlewriteonly":
                kbType = SimulatedKeyboardBacklightType.SingleColorWriteOnly;
                return true;
            case "echid":
            case "singleechid":
                kbType = SimulatedKeyboardBacklightType.SingleColorEcHid;
                return true;
            case "4zone":
            case "fourzone":
            case "fourzonergb":
            case "wmirgb":
            case "rgb":
                kbType = SimulatedKeyboardBacklightType.FourZoneWmiRgb;
                return true;
            case "perkey":
            case "enek":
            case "lightinghid":
            case "hidrgb":
                kbType = SimulatedKeyboardBacklightType.LightingHidRgb;
                return true;
            default:
                kbType = SimulatedKeyboardBacklightType.SingleColorWmi;
                return false;
        }
    }

    private static int[] ParseIntList(string raw)
    {
        var list = new List<int>();
        foreach (var part in raw.Split([',', ';', ' ', '[', ']'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (int.TryParse(part.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var val))
                list.Add(val);
        }
        return list.ToArray();
    }

    private static PowerProfile[] ExtractModesFromBitmap(byte bitmap)
    {
        var list = new List<PowerProfile>();
        foreach (var profile in Enum.GetValues<PowerProfile>())
        {
            if ((bitmap & (1 << (int)profile)) != 0)
                list.Add(profile);
        }
        return list.ToArray();
    }

    // -------------------------------------------------------------------------
    // Internal INI Data Model & Parse Outcome
    // -------------------------------------------------------------------------

    private enum IniParseOutcome
    {
        Ok,
        NonModel,
        Error
    }

    private sealed class IniDocument
    {
        private readonly Dictionary<string, IniSection> _byName = new(StringComparer.OrdinalIgnoreCase);

        public List<IniSection> Sections { get; } = new();

        public IniSection? GetSection(string name) =>
            _byName.TryGetValue(name, out var section) ? section : null;

        public IniSection GetOrAddSection(string name)
        {
            if (_byName.TryGetValue(name, out var existing))
                return existing;

            var created = new IniSection(name);
            _byName[name] = created;
            Sections.Add(created);
            return created;
        }
    }

    private sealed class IniSection
    {
        public string Name { get; }
        public Dictionary<string, string> Values { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<KeyValuePair<string, string>> Entries { get; } = new();

        public IniSection(string name)
        {
            Name = name;
        }

        public void Set(string key, string value)
        {
            Values[key] = value;
            Entries.Add(new KeyValuePair<string, string>(key, value));
        }
    }
}
