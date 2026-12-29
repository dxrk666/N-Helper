using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using NHelper.Engine;
using NHelper.Enums;
using NHelper.Helpers;
using NHelper.Managers;
using NHelper.Ui;

namespace NHelper.Simulation;

/// <summary>Result of running the end-to-end headless simulation smoke workflow on a single virtual laptop model.</summary>
internal sealed record ModelSmokeResult(
    string ModelName,
    string Source,
    string ArchetypeKey,
    NitroSenseGeneration Generation,
    PowerModeChannel Channel,
    IReadOnlyList<PowerProfile> ExposedModes,
    SimulatedKeyboardBacklightType KeyboardType,
    bool BootLogoSupported,
    bool BootLogoUiEnabled,
    bool RowA1bVisible,
    bool GpuMuxSupported,
    bool Passed,
    IReadOnlyList<string> Failures,
    IReadOnlyList<string> Warnings,
    int Wmi0BWrites,
    int PowerPlanWrites,
    int FanWrites,
    int BacklightWrites,
    int RgbWrites,
    int WinLockWrites,
    bool SupportsEco = false,
    bool SupportsDds = false,
    byte GpuMuxMask = 0,
    ushort FanTopologyMask = 0x0022,
    bool LightingHidHasLid = false,
    bool LegacyWmiRgbProtocol = false,
    bool SupportedProfilesStatusOk = true,
    IReadOnlyList<int>? KeyboardBrightnessSteps = null);

/// <summary>Aggregated results of a <see cref="SimulationSmokeRunner"/> sweep across built-in archetypes and optional OEM INI directories.</summary>
internal sealed record SmokeRunReport(
    IReadOnlyList<ModelSmokeResult> Results,
    IReadOnlyList<string> SkippedFiles,
    IReadOnlyList<string> LoaderWarnings,
    int BuiltInCount,
    int IniCount,
    int ReplayZipCount = 0)
{
    public bool AllPassed => FailCount == 0;
    public int PassCount => Results.Count(r => r.Passed);
    public int FailCount => Results.Count(r => !r.Passed);
    public int WarningCount => Results.Sum(r => r.Warnings.Count) + LoaderWarnings.Count;
    public int UniqueArchetypeCount => Results.Select(r => r.ArchetypeKey).Distinct(StringComparer.Ordinal).Count();

    public string FormatMarkdown() => SimulationSmokeRunner.FormatMarkdownReport(this);
}

/// <summary>
/// Headless end-to-end smoke runner that boots real <see cref="NHelperEngine"/> plus offscreen
/// <see cref="MainPopupForm"/> and <see cref="ExtraForm"/> against every built-in archetype and optional
/// OEM NitroSense/PredatorSense INI directories inside isolated <see cref="SimulationSession"/> instances.
/// </summary>
internal static class SimulationSmokeRunner
{
    private const int AsyncOperationTimeoutMs = 15_000;
    private static readonly int[] DefaultRgbBrightnessSteps = [0, 25, 50, 75, 100];
    internal static Action? OnSmokeProfileBeforeLogCollectForTest { get; set; }

    public static int Run(IReadOnlyList<string> iniDirs, TextWriter stdout, TextWriter stderr) =>
        Run(iniDirs, Array.Empty<string>(), stdout, stderr);

    public static int Run(
        IReadOnlyList<string> iniDirs,
        IReadOnlyList<string>? replayZipPaths,
        TextWriter stdout,
        TextWriter stderr)
    {
        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentNullException.ThrowIfNull(stderr);

        var dirs = iniDirs ?? Array.Empty<string>();
        foreach (var dir in dirs)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            {
                stderr.WriteLine($"Error: INI directory not found: '{dir}'");
                stderr.Flush();
                return 1;
            }
        }

        var zipPaths = replayZipPaths ?? Array.Empty<string>();
        foreach (var zipPath in zipPaths)
        {
            if (string.IsNullOrWhiteSpace(zipPath) || !File.Exists(zipPath))
            {
                stderr.WriteLine($"Error: replay diagnostics ZIP not found: '{zipPath}'");
                stderr.Flush();
                return 1;
            }
        }

        var profiles = new List<SimulationProfile>(SimulationCatalog.All.Count + zipPaths.Count);
        profiles.AddRange(SimulationCatalog.All);
        int builtInCount = SimulationCatalog.All.Count;

        var skippedFiles = new List<string>();
        var loaderWarnings = new List<string>();
        int iniCount = 0;

        foreach (var dir in dirs)
        {
            IniDirectoryLoadResult loaded;
            try
            {
                loaded = NitroSenseIniProfileLoader.LoadDirectory(dir);
            }
            catch (Exception ex)
            {
                stderr.WriteLine($"Error: failed to load INI directory '{dir}': {ex.Message}");
                stderr.Flush();
                return 1;
            }

            profiles.AddRange(loaded.Profiles);
            iniCount += loaded.Profiles.Count;
            skippedFiles.AddRange(loaded.SkippedFiles);
            loaderWarnings.AddRange(loaded.Warnings);
        }

        int replayZipCount = 0;
        foreach (var zipPath in zipPaths)
        {
            SimulationProfile replayProfile;
            try
            {
                replayProfile = DiagnosticZipProfileLoader.LoadZip(zipPath);
            }
            catch (Exception ex)
            {
                stderr.WriteLine($"Error: failed to load replay diagnostics ZIP '{zipPath}': {ex.Message}");
                stderr.Flush();
                return 1;
            }

            profiles.Add(replayProfile);
            replayZipCount++;
        }

        var report = RunProfiles(profiles, skippedFiles, loaderWarnings, builtInCount, iniCount, replayZipCount);
        stdout.Write(report.FormatMarkdown());
        stdout.Flush();
        stderr.Flush();
        return report.AllPassed ? 0 : 1;
    }

    internal static SmokeRunReport RunProfiles(
        IReadOnlyList<SimulationProfile> profiles,
        IReadOnlyList<string>? skippedFiles = null,
        IReadOnlyList<string>? loaderWarnings = null,
        int builtInCount = 0,
        int iniCount = 0,
        int replayZipCount = 0)
    {
        ArgumentNullException.ThrowIfNull(profiles);

        var results = new List<ModelSmokeResult>(profiles.Count);
        foreach (var profile in profiles)
            results.Add(SmokeTestProfile(profile));

        return new SmokeRunReport(
            Results: results,
            SkippedFiles: skippedFiles ?? Array.Empty<string>(),
            LoaderWarnings: loaderWarnings ?? Array.Empty<string>(),
            BuiltInCount: builtInCount,
            IniCount: iniCount,
            ReplayZipCount: replayZipCount);
    }

    public static ModelSmokeResult SmokeTestProfile(SimulationProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);

        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
            return SmokeTestProfileOnSta(profile);

        ModelSmokeResult? staResult = null;
        ExceptionDispatchInfo? staException = null;

        var thread = new Thread(() =>
        {
            try
            {
                staResult = SmokeTestProfileOnSta(profile);
            }
            catch (Exception ex)
            {
                staException = ExceptionDispatchInfo.Capture(ex);
            }
        })
        {
            IsBackground = true,
            Name = $"SimulationSmoke-{profile.Id}"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        staException?.Throw();
        return staResult ?? throw new InvalidOperationException(
            $"STA smoke thread returned no result for '{profile.ModelName}'.");
    }

    private static ModelSmokeResult SmokeTestProfileOnSta(SimulationProfile profile)
    {
        var failures = new List<string>();
        var warnings = new List<string>();
        var unhandledExceptions = new ConcurrentQueue<Exception>();

        var source = string.IsNullOrWhiteSpace(profile.SourceDescription)
            ? profile.Id
            : profile.SourceDescription;
        var archetypeKey = profile.BuildArchetypeKey();

        PowerModeChannel detectedChannel = PowerModeChannel.None;
        IReadOnlyList<PowerProfile> exposedModes = Array.Empty<PowerProfile>();
        bool bootLogoSupported = false;
        bool bootLogoUiEnabled = false;
        bool rowA1bVisible = false;
        bool gpuMuxSupported = false;

        int wmi0BWrites = 0;
        int powerPlanWrites = 0;
        int fanWrites = 0;
        int backlightWrites = 0;
        int rgbWrites = 0;
        int winLockWrites = 0;

        ThreadExceptionEventHandler threadExHandler = (_, e) =>
        {
            if (e.Exception != null)
                unhandledExceptions.Enqueue(e.Exception);
        };
        EventHandler<UnobservedTaskExceptionEventArgs> unobservedHandler = (_, e) =>
        {
            if (e.Exception != null)
                unhandledExceptions.Enqueue(e.Exception);
            e.SetObserved();
        };

        Application.ThreadException += threadExHandler;
        TaskScheduler.UnobservedTaskException += unobservedHandler;

        SimulationSession? session = null;
        NHelperEngine? engine = null;
        MainPopupForm? popup = null;
        ExtraForm? extra = null;

        try
        {
            session = new SimulationSession(profile);

            // 1. Startup
            engine = new NHelperEngine(previewMode: false);
            engine.Start();
            PumpUntilComplete(engine.WaitForStartupPipelineForTestAsync());
            PumpUntilComplete(engine.PollTelemetryOnceForTestAsync());

            if (!engine.IsSimulationMode)
                failures.Add("Engine did not enter simulation mode (IsSimulationMode=false).");

            if (string.IsNullOrWhiteSpace(engine.SimulationTag) ||
                !engine.SimulationTag.Contains("[SIMULATION:", StringComparison.Ordinal))
            {
                failures.Add($"Engine SimulationTag missing '[SIMULATION:' prefix (got '{engine.SimulationTag ?? "<null>"}').");
            }

            // 2. Capability Detection
            var caps = AcerCapabilitiesProvider.Current;
            if (!string.Equals(caps.Model, profile.ModelName, StringComparison.Ordinal))
            {
                failures.Add($"Capability model mismatch: expected '{profile.ModelName}', got '{caps.Model ?? "<null>"}'.");
            }

            detectedChannel = caps.PowerModeChannel;
            var expectedChannel = ComputeExpectedChannel(profile);
            if (detectedChannel != expectedChannel)
            {
                failures.Add($"PowerModeChannel mismatch: expected {expectedChannel}, got {detectedChannel}.");
            }

            exposedModes = AcerWmiManager.AllowedProfileChoices(isOnline: true);
            if (!exposedModes.Contains(PowerProfile.Quiet))
                failures.Add($"AllowedProfileChoices(AC) missing Quiet (got [{FormatModeList(exposedModes)}]).");
            if (!exposedModes.Contains(PowerProfile.Balanced))
                failures.Add($"AllowedProfileChoices(AC) missing Balanced (got [{FormatModeList(exposedModes)}]).");
            if (!exposedModes.Contains(PowerProfile.Performance))
            {
                if (caps.IsPowerLimitedOnAc)
                    warnings.Add($"Performance mode hidden on AC due to simulated AC power limit (got [{FormatModeList(exposedModes)}]).");
                else
                    failures.Add($"AllowedProfileChoices(AC) unexpectedly hides Performance (got [{FormatModeList(exposedModes)}]).");
            }

            gpuMuxSupported = engine.GpuMuxSupported || engine.IsAdvancedOptimus;

            // 3. Offscreen UI Checks (MainPopupForm & ExtraForm)
            popup = new MainPopupForm(engine, () => { }, () => { }, () => { }, () => false)
            {
                Pinned = true,
                StartPosition = FormStartPosition.Manual,
                Location = new Point(-32000, -32000),
                ShowInTaskbar = false
            };
            popup.Show();
            popup.PerformLayout();
            popup.Refresh();
            Application.DoEvents();

            if (!popup.Text.Contains("[SIMULATION:", StringComparison.Ordinal))
                failures.Add($"MainPopupForm.Text missing '[SIMULATION:' tag (got '{popup.Text}').");

            bool expectedRowA1b = engine.IsRgbKeyboard && engine.IsWmiRgbKeyboard && engine.RgbEffectsWritable;
            rowA1bVisible = popup.IsRgbQuickBrightnessRowVisibleForTest;
            if (rowA1bVisible != expectedRowA1b)
            {
                failures.Add(
                    $"MainPopupForm Row A1b visibility mismatch: expected {expectedRowA1b}, got {rowA1bVisible} " +
                    $"(IsRgb={engine.IsRgbKeyboard}, IsWmiRgb={engine.IsWmiRgbKeyboard}, EffectsWritable={engine.RgbEffectsWritable}).");
            }

            var expectedUiModes = engine.GetAllowedModes(engine.IsAcPower);
            var actualUiModes = popup.ExposedPowerModeTilesForTest;
            if (!actualUiModes.SequenceEqual(expectedUiModes))
            {
                failures.Add(
                    $"MainPopupForm exposed mode tiles mismatch: expected [{FormatModeList(expectedUiModes)}], " +
                    $"got [{FormatModeList(actualUiModes)}].");
            }

            extra = new ExtraForm(engine, () => { })
            {
                StartPosition = FormStartPosition.Manual,
                Location = new Point(-32000, -32000),
                ShowInTaskbar = false
            };
            extra.Show();
            extra.PerformLayout();
            extra.Refresh();
            PumpUntilComplete(extra.WaitForBootLogoProbeForTestAsync());
            Application.DoEvents();

            if (!extra.Text.Contains("[SIMULATION:", StringComparison.Ordinal))
                failures.Add($"ExtraForm.Text missing '[SIMULATION:' tag (got '{extra.Text}').");

            bool expectedBootLogo = profile.BootLogoSmbios0D == 1 || profile.BootLogoWmi08Supported;
            bootLogoSupported = BootLogo.IsSupported;
            bootLogoUiEnabled = extra.IsBootLogoButtonEnabledForTest;
            if (bootLogoSupported != expectedBootLogo)
            {
                failures.Add(
                    $"BootLogo.IsSupported mismatch: expected {expectedBootLogo} " +
                    $"(SMBIOS 0x0D={profile.BootLogoSmbios0D?.ToString(CultureInfo.InvariantCulture) ?? "null"}, " +
                    $"WMI 0x08={profile.BootLogoWmi08Supported}), got {bootLogoSupported}.");
            }

            if (bootLogoUiEnabled != bootLogoSupported)
            {
                failures.Add(
                    $"ExtraForm BootLogo button enabled state mismatch: expected {bootLogoSupported}, got {bootLogoUiEnabled}.");
            }

            // 4. Switch Every Exposed Power Mode
            foreach (var mode in exposedModes)
            {
                PumpUntilComplete(engine.SetPowerModeAsync(mode, showOsd: false, trigger: "smoke"));
                Application.DoEvents();
            }

            switch (detectedChannel)
            {
                case PowerModeChannel.WindowsPowerPlan:
                    if (session.Backend.Wmi0BWriteCount != 0)
                        failures.Add($"WindowsPowerPlan model wrote WMI 0x0B {session.Backend.Wmi0BWriteCount} time(s); expected 0.");
                    if (session.Backend.PowerPlanWriteCount <= 0)
                        failures.Add("WindowsPowerPlan model recorded 0 Windows power plan writes across mode switches.");
                    break;

                case PowerModeChannel.Wmi:
                    if (session.Backend.Wmi0BWriteCount <= 0)
                        failures.Add("WMI power mode model recorded 0 WMI 0x0B writes across mode switches.");
                    break;

                case PowerModeChannel.EcHid:
                    if (session.Backend.EcWriteCount <= 0)
                        failures.Add("EC HID power mode model recorded 0 EC writes across mode switches.");
                    break;

                default:
                    warnings.Add($"Power mode channel {detectedChannel} has no writable smoke assertion.");
                    break;
            }

            // 5. Fan Modes (Auto / Max / Custom -> Auto)
            if (engine.IsFanModeLocked && exposedModes.Contains(PowerProfile.Balanced))
            {
                PumpUntilComplete(engine.SetPowerModeAsync(PowerProfile.Balanced, showOsd: false, trigger: "smoke"));
                Application.DoEvents();
            }

            PumpUntilComplete(engine.SetFanModeAsync(AppFanMode.Auto));
            PumpUntilComplete(engine.SetFanModeAsync(AppFanMode.Max));

            var cpuCurve = new[] { new FanPoint(30, 65), new FanPoint(60, 65), new FanPoint(100, 65) };
            var gpuCurve = new[] { new FanPoint(30, 70), new FanPoint(60, 70), new FanPoint(100, 70) };
            PumpUntilComplete(engine.SaveAndApplyCurvesAsync(engine.CurrentProfile, cpuCurve, gpuCurve, activateCustom: true));

            PumpUntilComplete(engine.SetFanModeAsync(AppFanMode.Auto));
            Application.DoEvents();

            if (profile.HasGamingClass)
            {
                if (session.Backend.FanWrites <= 0)
                    failures.Add("Fan mode transitions (Auto/Max/Custom/Auto) recorded 0 fan writes.");
            }
            else if (session.Backend.FanWrites == 0)
            {
                warnings.Add("Model has no Gaming WMI class; fan writes were 0.");
            }

            // 6. Keyboard Brightness Steps
            ExerciseKeyboardBrightness(profile, engine, session.Backend, failures, warnings);

            // 7. 4-Zone WMI RGB / LightingHID RGB
            ExerciseRgbLighting(profile, engine, session.Backend, failures);

            // 8. WinLock Toggle (if supported)
            if (profile.SupportsWinLock)
                ExerciseWinLock(profile, engine, session.Backend, failures, warnings);
        }
        catch (Exception ex)
        {
            failures.Add($"Unhandled smoke exception: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            // 9. Clean Shutdown
            SafeDisposeForm(extra, failures, "ExtraForm");
            SafeDisposeForm(popup, failures, "MainPopupForm");

            if (engine != null)
            {
                try { engine.Dispose(); }
                catch (Exception ex) { failures.Add($"NHelperEngine.Dispose failed: {ex.GetType().Name}: {ex.Message}"); }
            }

            try { Application.DoEvents(); }
            catch (Exception ex) { failures.Add($"Post-dispose DoEvents failed: {ex.GetType().Name}: {ex.Message}"); }

            if (session != null)
            {
                wmi0BWrites = session.Backend.Wmi0BWriteCount;
                powerPlanWrites = session.Backend.PowerPlanWriteCount;
                fanWrites = session.Backend.FanWrites;
                backlightWrites = session.Backend.BacklightWrites;
                rgbWrites = session.Backend.RgbWrites;
                winLockWrites = session.Backend.WinLockWrites;

                OnSmokeProfileBeforeLogCollectForTest?.Invoke();
                CollectDiagnosticLogIssues(session.Backend.DiagnosticLog, failures, warnings);

                try { session.Dispose(); }
                catch (Exception ex) { failures.Add($"SimulationSession.Dispose failed: {ex.GetType().Name}: {ex.Message}"); }
            }

            try { Application.DoEvents(); }
            catch (Exception ex) { failures.Add($"Final DoEvents failed: {ex.GetType().Name}: {ex.Message}"); }

            Application.ThreadException -= threadExHandler;
            TaskScheduler.UnobservedTaskException -= unobservedHandler;

            while (unhandledExceptions.TryDequeue(out var asyncEx))
                failures.Add($"Unhandled async/UI exception: {asyncEx.GetType().Name}: {asyncEx.Message}");
        }

        bool supportsEco = (profile.HasEcHid && profile.EcHidModes.Contains(PowerProfile.Eco)) ||
                           (profile.SupportedProfiles.StatusOk &&
                            (profile.SupportedProfiles.Bitmap & (1 << (int)PowerProfile.Eco)) != 0);

        return new ModelSmokeResult(
            ModelName: profile.ModelName,
            Source: source,
            ArchetypeKey: archetypeKey,
            Generation: profile.Generation,
            Channel: detectedChannel,
            ExposedModes: exposedModes,
            KeyboardType: profile.KeyboardBacklightType,
            BootLogoSupported: bootLogoSupported,
            BootLogoUiEnabled: bootLogoUiEnabled,
            RowA1bVisible: rowA1bVisible,
            GpuMuxSupported: gpuMuxSupported,
            Passed: failures.Count == 0,
            Failures: failures,
            Warnings: warnings,
            Wmi0BWrites: wmi0BWrites,
            PowerPlanWrites: powerPlanWrites,
            FanWrites: fanWrites,
            BacklightWrites: backlightWrites,
            RgbWrites: rgbWrites,
            WinLockWrites: winLockWrites,
            SupportsEco: supportsEco,
            SupportsDds: profile.SupportsDds,
            GpuMuxMask: profile.GpuMuxMask,
            FanTopologyMask: profile.FanTopologyMask,
            LightingHidHasLid: profile.LightingHidHasLid,
            LegacyWmiRgbProtocol: profile.LegacyWmiRgbProtocol,
            SupportedProfilesStatusOk: profile.SupportedProfiles.StatusOk,
            KeyboardBrightnessSteps: profile.KeyboardBrightnessSteps);
    }

    private static void ExerciseKeyboardBrightness(
        SimulationProfile profile,
        NHelperEngine engine,
        SimulatedHardwareBackend backend,
        List<string> failures,
        List<string> warnings)
    {
        switch (profile.KeyboardBacklightType)
        {
            case SimulatedKeyboardBacklightType.None:
                return;

            case SimulatedKeyboardBacklightType.FourZoneWmiRgb:
            case SimulatedKeyboardBacklightType.LightingHidRgb:
            {
                var steps = profile.KeyboardBrightnessSteps is { Length: > 0 } configured
                    ? configured
                    : DefaultRgbBrightnessSteps;
                foreach (var step in steps)
                {
                    engine.SetRgbBrightness(step);
                    Application.DoEvents();
                }

                if (backend.RgbWrites <= 0 && backend.BacklightWrites <= 0)
                    failures.Add($"Keyboard brightness stepping ({profile.KeyboardBacklightType}) recorded 0 lighting writes.");
                return;
            }

            case SimulatedKeyboardBacklightType.SingleColorWmi:
            case SimulatedKeyboardBacklightType.SingleColorEcHid:
            case SimulatedKeyboardBacklightType.SingleColorWriteOnly:
            {
                IReadOnlyList<int> steps = AcerWmiManager.KeyboardBrightnessLevels is { Count: > 0 } activeLevels
                    ? activeLevels
                    : (profile.KeyboardBrightnessSteps is { Length: > 0 } configured
                        ? configured
                        : AcerWmiManager.DefaultKeyboardBrightnessLevels);

                foreach (var step in steps)
                {
                    engine.SetKeyboardBrightness(step);
                    Application.DoEvents();
                }

                bool canWriteBacklight =
                    (profile.KeyboardBacklightType == SimulatedKeyboardBacklightType.SingleColorEcHid &&
                     profile.HasEcHid && profile.EcHidSupportsBacklight) ||
                    profile.HasActionClass;

                if (canWriteBacklight && backend.BacklightWrites <= 0)
                    failures.Add($"Single-color keyboard brightness stepping ({profile.KeyboardBacklightType}) recorded 0 backlight writes.");
                else if (!canWriteBacklight && backend.BacklightWrites == 0)
                    warnings.Add($"Keyboard brightness ({profile.KeyboardBacklightType}) had no writable transport in profile.");
                return;
            }
        }
    }

    private static void ExerciseRgbLighting(
        SimulationProfile profile,
        NHelperEngine engine,
        SimulatedHardwareBackend backend,
        List<string> failures)
    {
        if (profile.KeyboardBacklightType == SimulatedKeyboardBacklightType.FourZoneWmiRgb)
        {
            int before = backend.RgbWrites;
            engine.SetRgbPerZoneMode(true);
            engine.SetRgbZoneColor(0, Color.Red, 75);
            engine.SetRgbZoneColor(1, Color.Lime, 75);
            engine.SetRgbZoneColor(2, Color.Blue, 75);
            engine.SetRgbZoneColor(3, NTheme.NitroOrangeAccent, 75);
            engine.SetRgbKeyboard(KeyboardEffect.Static, NTheme.NitroOrangeAccent, 100);
            Application.DoEvents();

            if (backend.RgbWrites <= before || backend.RgbWrites <= 0)
                failures.Add("4-zone WMI RGB updates recorded 0 simulated RGB writes.");
        }
        else if (profile.KeyboardBacklightType == SimulatedKeyboardBacklightType.LightingHidRgb)
        {
            int rgbBefore = backend.RgbWrites;
            int ecBefore = backend.EcWriteCount;
            engine.SetRgbKeyboard(KeyboardEffect.Static, NTheme.NitroOrangeAccent, 100);
            engine.SetRgbPerZoneMode(true);
            engine.SetRgbZoneColor(0, Color.Cyan, 80);
            engine.SetRgbKeyboard(KeyboardEffect.Breathing, NTheme.NitroOrangeAccent, 100);
            Application.DoEvents();

            if (backend.RgbWrites <= rgbBefore || backend.EcWriteCount <= ecBefore)
                failures.Add("LightingHID RGB updates recorded 0 simulated LightingHID writes.");
        }
    }

    private static void ExerciseWinLock(
        SimulationProfile profile,
        NHelperEngine engine,
        SimulatedHardwareBackend backend,
        List<string> failures,
        List<string> warnings)
    {
        if (!profile.HasGamingClass)
        {
            warnings.Add("Profile sets SupportsWinLock=true without Gaming WMI class; skipping WinLock WMI test.");
            return;
        }

        int writesBefore = backend.WinLockWrites;

        // Lock directly through engine so NHelperEngine's hardware-first WinLock path executes and writes WMI byte 3 = 0.
        engine.SetWinKeyLock(true, showOsd: false);
        bool? lockedReadback = AcerWmiManager.GetHardwareWinLock();
        Application.DoEvents();

        if (lockedReadback != true)
            failures.Add($"GetHardwareWinLock() after locking expected True, got {lockedReadback?.ToString() ?? "null"}.");
        if (!engine.WinKeyLocked)
            failures.Add("Engine.WinKeyLocked did not reflect hardware WinLock ON after SetWinKeyLock(true).");
        if (!engine.HardwareWinKeyLocked)
            failures.Add("Engine.HardwareWinKeyLocked was False after SetWinKeyLock(true) on a WinLock-capable profile.");
        if (engine.SoftwareWinKeyLocked)
            failures.Add("Engine.SoftwareWinKeyLocked was True after hardware SetWinKeyLock(true); software hook should stay OFF.");
        if (profile.WinLockInvertedByte3 && !backend.WinLock)
            failures.Add("Backend.WinLock was False after SetWinKeyLock(true) under inverted byte 3 semantics.");

        // Unlock directly through engine so NHelperEngine's hardware-unlock path executes and writes WMI byte 3 = 1.
        engine.SetWinKeyLock(false, showOsd: false);
        bool? unlockedReadback = AcerWmiManager.GetHardwareWinLock();
        Application.DoEvents();

        if (unlockedReadback != false)
            failures.Add($"GetHardwareWinLock() after unlocking expected False, got {unlockedReadback?.ToString() ?? "null"}.");
        if (engine.WinKeyLocked)
            failures.Add("Engine.WinKeyLocked remained True after SetWinKeyLock(false).");
        if (engine.HardwareWinKeyLocked)
            failures.Add("Engine.HardwareWinKeyLocked remained True after SetWinKeyLock(false).");
        if (engine.SoftwareWinKeyLocked)
            failures.Add("Engine.SoftwareWinKeyLocked was True after hardware SetWinKeyLock(false).");
        if (profile.WinLockInvertedByte3 && backend.WinLock)
            failures.Add("Backend.WinLock remained True after unlocking under inverted byte 3 semantics.");

        int writesDelta = backend.WinLockWrites - writesBefore;
        if (writesDelta < 2)
            failures.Add($"WinLock ON/OFF round-trip expected >= 2 writes, recorded {writesDelta}.");
    }

    internal static void CollectDiagnosticLogIssues(
        IReadOnlyList<string> diagnosticLog,
        List<string> failures,
        List<string> warnings)
    {
        if (diagnosticLog == null || diagnosticLog.Count == 0)
            return;

        var seenErrors = new HashSet<string>(StringComparer.Ordinal);
        var seenWarnings = new HashSet<string>(StringComparer.Ordinal);

        foreach (var entry in diagnosticLog)
        {
            if (string.IsNullOrEmpty(entry))
                continue;

            int errIdx = entry.IndexOf(" [ERROR] ", StringComparison.Ordinal);
            if (errIdx >= 0)
            {
                string body = ExtractDiagnosticLogBody(entry, errIdx + " [ERROR] ".Length);
                if (seenErrors.Add(body))
                    failures.Add($"Logger ERROR: {body}");
                continue;
            }

            int warnIdx = entry.IndexOf(" [WARN] ", StringComparison.Ordinal);
            if (warnIdx >= 0)
            {
                string body = ExtractDiagnosticLogBody(entry, warnIdx + " [WARN] ".Length);
                if (seenWarnings.Add(body))
                    warnings.Add($"Logger WARN: {body}");
            }
        }
    }

    private static string ExtractDiagnosticLogBody(string entry, int afterLevelIndex)
    {
        int cursor = afterLevelIndex;
        if (cursor < entry.Length && entry[cursor] == '[')
        {
            int closeRole = entry.IndexOf("] ", cursor, StringComparison.Ordinal);
            if (closeRole >= 0)
                cursor = closeRole + 2;
        }

        if (cursor < entry.Length &&
            entry.AsSpan(cursor).StartsWith("[SIMULATION:", StringComparison.Ordinal))
        {
            int closeSim = entry.IndexOf("] ", cursor, StringComparison.Ordinal);
            if (closeSim >= 0)
                cursor = closeSim + 2;
        }

        string rawBody = cursor < entry.Length ? entry.Substring(cursor).Trim() : entry.Trim();
        if (string.IsNullOrEmpty(rawBody))
            return entry.Trim();

        int nlIdx = rawBody.IndexOfAny(['\r', '\n']);
        if (nlIdx < 0)
            return rawBody;

        string firstLine = rawBody.Substring(0, nlIdx).TrimEnd();
        string rest = rawBody.Substring(nlIdx).TrimStart('\r', '\n', ' ');
        int secondNl = rest.IndexOfAny(['\r', '\n']);
        string secondLine = (secondNl >= 0 ? rest.Substring(0, secondNl) : rest).Trim();
        return string.IsNullOrEmpty(secondLine) ? firstLine : $"{firstLine} ({secondLine})";
    }

    private static PowerModeChannel ComputeExpectedChannel(SimulationProfile profile)
    {
        if (profile.HasEcHid && profile.EcHidModes.Length > 0)
            return PowerModeChannel.EcHid;

        if (profile.SupportsWmiPowerMode0B)
        {
            bool has0A = profile.SupportedProfiles.StatusOk && profile.SupportedProfiles.Bitmap != 0;
            bool hasMiscMethods = profile.GamingMethods != null &&
                profile.GamingMethods.Contains(AcerWmiProtocol.GetGamingMiscSetting, StringComparer.OrdinalIgnoreCase) &&
                profile.GamingMethods.Contains(AcerWmiProtocol.SetGamingMiscSetting, StringComparer.OrdinalIgnoreCase);
            if (has0A || hasMiscMethods)
                return PowerModeChannel.Wmi;
        }

        if (profile.HasActionClass && profile.ApgeAction == AcerActionFunction.OperatingMode)
            return PowerModeChannel.ActionFunction7;

        if (profile.HasGamingClass || (profile.HasActionClass && profile.ApgeAction == AcerActionFunction.CoolBoost))
            return PowerModeChannel.WindowsPowerPlan;

        return PowerModeChannel.None;
    }

    private static void PumpUntilComplete(Task task, int timeoutMs = AsyncOperationTimeoutMs)
    {
        if (task == null) return;

        var sw = Stopwatch.StartNew();
        while (!task.IsCompleted)
        {
            Application.DoEvents();
            if (task.IsCompleted)
                break;

            if (sw.ElapsedMilliseconds >= timeoutMs)
                throw new TimeoutException($"Timed out after {timeoutMs} ms waiting for async smoke operation.");

            Thread.Sleep(5);
        }

        Application.DoEvents();
        task.GetAwaiter().GetResult();
    }

    private static void SafeDisposeForm(Form? form, List<string> failures, string name)
    {
        if (form == null) return;
        try
        {
            if (!form.IsDisposed)
            {
                form.Hide();
                form.Dispose();
            }
        }
        catch (Exception ex)
        {
            failures.Add($"{name}.Dispose failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    internal static string FormatMarkdownReport(SmokeRunReport report)
    {
        var sb = new StringBuilder(2048);
        sb.AppendLine("# N-Helper Simulation Smoke Report");
        sb.AppendLine();
        string totalLine = report.ReplayZipCount > 0
            ? $"- **Total models tested:** {report.Results.Count} ({report.BuiltInCount} built-in + {report.IniCount} INI + {report.ReplayZipCount} replay ZIP)"
            : $"- **Total models tested:** {report.Results.Count} ({report.BuiltInCount} built-in + {report.IniCount} INI)";
        sb.AppendLine(totalLine);
        sb.AppendLine($"- **Unique archetypes:** {report.UniqueArchetypeCount}");
        sb.AppendLine($"- **Passed:** {report.PassCount}");
        sb.AppendLine($"- **Failed:** {report.FailCount}");
        sb.AppendLine($"- **Warnings:** {report.WarningCount}");
        sb.AppendLine($"- **Skipped non-model INIs:** {report.SkippedFiles.Count}");
        sb.AppendLine();

        sb.AppendLine("| Archetype | Gen | Channel | Modes | Keyboard | BootLogo | MUX | Models | Status | Sample Models |");
        sb.AppendLine("| --- | --- | --- | --- | --- | --- | --- | ---: | --- | --- |");

        var groups = report.Results
            .GroupBy(r => r.ArchetypeKey, StringComparer.Ordinal)
            .Select(g => new
            {
                Key = g.Key,
                Items = g.ToList(),
                First = g.First()
            })
            .OrderByDescending(g => g.Items.Count)
            .ThenBy(g => g.First.Generation)
            .ThenBy(g => g.First.Channel)
            .ThenBy(g => g.First.ModelName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        for (int i = 0; i < groups.Count; i++)
        {
            var g = groups[i];
            var rep = g.First;
            string archLabel = string.Create(CultureInfo.InvariantCulture, $"A{i + 1:D2}");
            string gen = rep.Generation == NitroSenseGeneration.NitroSense3 ? "NS3" : "NS4/5";
            if (rep.FanTopologyMask != 0x0022)
                gen = $"{gen} ({FormatFanTopology(rep.FanTopologyMask)})";

            string channel = rep.Channel == PowerModeChannel.Wmi && !rep.SupportedProfilesStatusOk
                ? "Wmi (0x0B)"
                : rep.Channel.ToString();

            string modes = FormatModeList(rep.ExposedModes);
            if (rep.SupportsEco && !rep.ExposedModes.Contains(PowerProfile.Eco))
                modes = $"{modes}, +Eco";

            string keyboard = FormatKeyboardColumn(rep);
            string bootLogo = rep.BootLogoSupported == rep.BootLogoUiEnabled
                ? (rep.BootLogoSupported ? "Yes" : "No")
                : $"MISMATCH ({(rep.BootLogoSupported ? "Sup" : "No")}/{(rep.BootLogoUiEnabled ? "UI" : "Dis")})";
            string mux = rep.GpuMuxSupported
                ? (rep.SupportsDds ? "Yes (DDS)" : $"Yes (0x{rep.GpuMuxMask:X2})")
                : "No";

            int groupFailed = g.Items.Count(r => !r.Passed);
            int groupWarnings = g.Items.Sum(r => r.Warnings.Count);
            string status = groupFailed > 0
                ? string.Create(CultureInfo.InvariantCulture, $"FAIL ({groupFailed}/{g.Items.Count})")
                : groupWarnings > 0
                    ? string.Create(CultureInfo.InvariantCulture, $"PASS ({groupWarnings} warn)")
                    : "PASS";

            var distinctSamples = g.Items
                .Select(r => r.ModelName)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            string sampleText = distinctSamples.Count <= 3
                ? string.Join(", ", distinctSamples)
                : $"{string.Join(", ", distinctSamples.Take(3))} (+{distinctSamples.Count - 3} more)";

            sb.Append("| ").Append(EscapeCell(archLabel))
              .Append(" | ").Append(EscapeCell(gen))
              .Append(" | ").Append(EscapeCell(channel))
              .Append(" | ").Append(EscapeCell(modes))
              .Append(" | ").Append(EscapeCell(keyboard))
              .Append(" | ").Append(EscapeCell(bootLogo))
              .Append(" | ").Append(EscapeCell(mux))
              .Append(" | ").Append(g.Items.Count.ToString(CultureInfo.InvariantCulture))
              .Append(" | ").Append(EscapeCell(status))
              .Append(" | ").Append(EscapeCell(sampleText))
              .AppendLine(" |");
        }

        sb.AppendLine();
        sb.AppendLine("### Failures");
        var failedModels = report.Results.Where(r => !r.Passed).ToList();
        if (failedModels.Count == 0)
        {
            sb.AppendLine("None.");
        }
        else
        {
            foreach (var f in failedModels)
            {
                sb.AppendLine($"- **{f.ModelName}** (`{f.Source}`):");
                foreach (var err in f.Failures)
                    sb.AppendLine($"  - {err}");
            }
        }

        sb.AppendLine();
        sb.AppendLine("### Warnings / Anomalies");
        var warningModels = report.Results.Where(r => r.Warnings.Count > 0).ToList();
        if (warningModels.Count == 0 && report.LoaderWarnings.Count == 0)
        {
            sb.AppendLine("None.");
        }
        else
        {
            foreach (var lw in report.LoaderWarnings)
                sb.AppendLine($"- **[Loader]** {lw}");

            foreach (var w in warningModels)
            {
                foreach (var msg in w.Warnings)
                    sb.AppendLine($"- **{w.ModelName}** (`{w.Source}`): {msg}");
            }
        }

        if (report.SkippedFiles.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"### Skipped Non-Model INI Files ({report.SkippedFiles.Count})");
            const int maxListed = 50;
            foreach (var skipped in report.SkippedFiles.Take(maxListed))
                sb.AppendLine($"- `{skipped}`");
            if (report.SkippedFiles.Count > maxListed)
                sb.AppendLine($"- ... and {report.SkippedFiles.Count - maxListed} more.");
        }

        if (report.ReplayZipCount > 0)
        {
            int replayStart = Math.Max(0, report.BuiltInCount + report.IniCount);
            var replayResults = report.Results.Skip(replayStart).Take(report.ReplayZipCount).ToList();
            if (replayResults.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine($"### Replay ZIP Resolved Details ({replayResults.Count})");
                foreach (var r in replayResults)
                {
                    string gen = r.Generation == NitroSenseGeneration.NitroSense3 ? "NS3" : "NS4/5";
                    string channel = r.Channel == PowerModeChannel.Wmi && !r.SupportedProfilesStatusOk
                        ? "Wmi (0x0B)"
                        : r.Channel.ToString();
                    string modes = FormatModeList(r.ExposedModes);
                    string keyboard = FormatKeyboardColumn(r);
                    string bootLogo = r.BootLogoSupported ? "Yes" : "No";
                    string mux = r.GpuMuxSupported
                        ? (r.SupportsDds ? "Yes (DDS)" : $"Yes (0x{r.GpuMuxMask:X2})")
                        : "No";
                    string status = r.Passed
                        ? (r.Warnings.Count > 0 ? $"PASS ({r.Warnings.Count} warn)" : "PASS")
                        : $"FAIL ({r.Failures.Count} err)";
                    sb.AppendLine(
                        $"- **{r.ModelName}** (`{r.Source}`): {status} | Gen={gen}, Channel={channel}, Modes=[{modes}], " +
                        $"Keyboard={keyboard}, BootLogo={bootLogo}, MUX={mux}, RowA1b={r.RowA1bVisible}");
                }
            }
        }

        return sb.ToString();
    }

    private static string FormatKeyboardColumn(ModelSmokeResult rep)
    {
        var label = rep.KeyboardType.ToString();
        if (rep.LegacyWmiRgbProtocol)
            label += " (legacy)";
        else if (rep.KeyboardType == SimulatedKeyboardBacklightType.LightingHidRgb && rep.LightingHidHasLid)
            label += " (+lid)";

        var steps = rep.KeyboardBrightnessSteps;
        if (steps is { Count: > 0 } &&
            !steps.SequenceEqual(DefaultRgbBrightnessSteps) &&
            !(rep.KeyboardType == SimulatedKeyboardBacklightType.SingleColorWriteOnly && steps.SequenceEqual([0, 100])))
        {
            label += $" [{string.Join("/", steps)}]";
        }

        return label;
    }

    private static string FormatFanTopology(ushort mask)
    {
        int count = 0;
        if ((mask & 0x0002) != 0) count++;
        if ((mask & 0x0020) != 0) count++;
        if ((mask & 0x0100) != 0) count++;
        if ((mask & 0x0008) != 0) count++;
        return count > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{count} fans")
            : string.Create(CultureInfo.InvariantCulture, $"0x{mask:X4}");
    }

    private static string FormatModeList(IReadOnlyList<PowerProfile> modes)
    {
        if (modes == null || modes.Count == 0)
            return "(none)";

        return string.Join(", ", modes.Select(m => m switch
        {
            PowerProfile.Performance => "Perf",
            _ => m.ToString()
        }));
    }

    private static string EscapeCell(string value) =>
        string.IsNullOrEmpty(value)
            ? string.Empty
            : value.Replace("|", "\\|", StringComparison.Ordinal)
                   .Replace("\r", " ", StringComparison.Ordinal)
                   .Replace("\n", " ", StringComparison.Ordinal);
}
