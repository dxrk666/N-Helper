using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using NHelper.Diagnostics;
using NHelper.Engine;
using NHelper.Localization;
using NHelper.Managers;
using NHelper.Simulation;
using NHelper.Ui;

namespace NHelper;

internal static class Program
{
    private const int AttachParentProcess = -1;
    private const int StdOutputHandle = -11;
    private const int StdErrorHandle = -12;

    private static Mutex? _instanceMutex;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int nStdHandle);

    internal static bool ShouldStartMinimized(string[]? args)
    {
        if (args == null || args.Length == 0)
            return false;

        foreach (var arg in args)
        {
            if (string.Equals(arg, StartupManager.MinimizedArgument, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(arg, "--tray", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool TryParseOptionValue(string[]? args, string flagName, out bool flagPresent, out string? value)
    {
        flagPresent = false;
        value = null;
        if (args == null || args.Length == 0)
            return false;

        var prefix = flagName + "=";
        for (int i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (string.Equals(arg, flagName, StringComparison.OrdinalIgnoreCase))
            {
                flagPresent = true;
                if (i + 1 < args.Length && !string.IsNullOrWhiteSpace(args[i + 1]))
                {
                    value = args[i + 1];
                    return true;
                }
                return false;
            }

            if (arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                flagPresent = true;
                var inlineVal = arg.Substring(prefix.Length);
                if (!string.IsNullOrWhiteSpace(inlineVal))
                {
                    value = inlineVal;
                    return true;
                }
                return false;
            }
        }

        return false;
    }

    internal static bool TryParseSmokeIniDirs(string[]? args, out List<string> iniDirs, out string? error) =>
        TryParseRepeatablePathOption(args, "--ini-dir", "Missing directory path after", out iniDirs, out error);

    internal static bool TryParseSmokeReplayZips(string[]? args, out List<string> replayZips, out string? error) =>
        TryParseRepeatablePathOption(args, "--replay-zip", "Missing ZIP path after", out replayZips, out error);

    private static bool TryParseRepeatablePathOption(
        string[]? args,
        string flag,
        string missingPrefixError,
        out List<string> values,
        out string? error)
    {
        values = new List<string>();
        error = null;
        if (args == null || args.Length == 0)
            return true;

        var prefix = flag + "=";

        for (int i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (string.Equals(arg, flag, StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
                {
                    error = $"{missingPrefixError} {flag}.";
                    return false;
                }
                values.Add(args[++i]);
            }
            else if (arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                var path = arg.Substring(prefix.Length);
                if (string.IsNullOrWhiteSpace(path))
                {
                    error = $"{missingPrefixError} {prefix}.";
                    return false;
                }
                values.Add(path);
            }
        }

        return true;
    }

    private static void EnsureConsoleAttachedIfInteractive()
    {
        var stdOut = GetStdHandle(StdOutputHandle);
        var stdErr = GetStdHandle(StdErrorHandle);
        bool hasValidStdOut = stdOut != IntPtr.Zero && stdOut != new IntPtr(-1);
        bool hasValidStdErr = stdErr != IntPtr.Zero && stdErr != new IntPtr(-1);

        if ((!hasValidStdOut && !hasValidStdErr) || !Console.IsOutputRedirected)
            AttachConsole(AttachParentProcess);

        try { Console.OutputEncoding = Encoding.UTF8; }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void WireUnhandledExceptionHandlers()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            Logger.Error("Unhandled exception.", e.ExceptionObject as Exception);
        Application.ThreadException += (_, e) =>
            Logger.Error("UI thread exception.", e.Exception);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            try { Logger.Error("Unobserved task exception.", e.Exception); }
            catch { }
            e.SetObserved();
        };
    }

    private static void RunInteractiveSimulation(SimulationProfile profile, bool startMinimized)
    {
        using var session = new SimulationSession(profile);
        Logger.Initialize("nhelper");
        WireUnhandledExceptionHandlers();

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        using var engine = new NHelperEngine(previewMode: false);
        using var context = new TrayApplicationContext(engine, startMinimized);
        Application.Run(context);
    }

    [STAThread]
    private static void Main(string[] args)
    {
        try { Application.SetHighDpiMode(HighDpiMode.PerMonitorV2); }
        catch (InvalidOperationException) { }

        // 1. Short-lived DTS APO4 COM helper subprocess (isolates 22 MB COM retention)
        if (args.Any(a => string.Equals(a, DtsHost.Argument, StringComparison.OrdinalIgnoreCase)))
        {
            Logger.Initialize("dts");
            Environment.ExitCode = DtsHost.Run(args);
            return;
        }

        // 2. Build-time / asset icon generator (--generate-icon <path.ico>)
        int genIdx = Array.FindIndex(args, a => string.Equals(a, "--generate-icon", StringComparison.OrdinalIgnoreCase));
        if (genIdx >= 0 && genIdx + 1 < args.Length)
        {
            NLogoRenderer.WriteMultiSizeIco(args[genIdx + 1]);
            Environment.ExitCode = 0;
            return;
        }

        // 3. Offscreen visual UI screenshot capture (--capture <target> <output.png> [dark|light] [ru|en] [orange|red|blue|emerald] [amd|intel-rgb|predator|igpu] [services|services-disabled])
        int capIdx = Array.FindIndex(args, a => string.Equals(a, "--capture", StringComparison.OrdinalIgnoreCase));
        if (capIdx >= 0 && capIdx + 2 < args.Length)
        {
            string? theme = capIdx + 3 < args.Length ? args[capIdx + 3] : null;
            string? lang = capIdx + 4 < args.Length ? args[capIdx + 4] : null;
            string? accent = capIdx + 5 < args.Length ? args[capIdx + 5] : null;
            string? profile = capIdx + 6 < args.Length ? args[capIdx + 6] : null;
            string? services = capIdx + 7 < args.Length ? args[capIdx + 7] : null;
            Environment.ExitCode = UiCapture.Run(args[capIdx + 1], args[capIdx + 2], theme, lang, accent, profile, services);
            return;
        }

        // 4. Hardware diagnostics CLI probes
        if (args.Any(a => string.Equals(a, "--probe-gpu-clock", StringComparison.OrdinalIgnoreCase)))
        {
            Logger.Initialize("probe");
            bool wake = args.Any(a => string.Equals(a, "--wake", StringComparison.OrdinalIgnoreCase));
            Environment.ExitCode = GpuClockProbe.Read(wake);
            return;
        }

        if (args.Any(a => string.Equals(a, "--probe-gpu-thermal", StringComparison.OrdinalIgnoreCase)))
        {
            Logger.Initialize("probe");
            bool wake = args.Any(a => string.Equals(a, "--wake", StringComparison.OrdinalIgnoreCase));
            Environment.ExitCode = GpuThermalProbe.Read(wake);
            return;
        }

        // 5. Simulation CLI modes (isolated in-memory hardware emulation; skips host mutex & startup task sync)
        if (args.Any(a => string.Equals(a, "--simulate-smoke", StringComparison.OrdinalIgnoreCase)))
        {
            EnsureConsoleAttachedIfInteractive();
            if (!TryParseSmokeIniDirs(args, out var iniDirs, out var parseError) ||
                !TryParseSmokeReplayZips(args, out var replayZips, out parseError))
            {
                Console.Error.WriteLine($"Error: {parseError}");
                Console.Error.Flush();
                Environment.ExitCode = 2;
                return;
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            Environment.ExitCode = SimulationSmokeRunner.Run(iniDirs, replayZips, Console.Out, Console.Error);
            Console.Out.Flush();
            Console.Error.Flush();
            return;
        }

        bool startMinimized = ShouldStartMinimized(args);

        if (TryParseOptionValue(args, "--simulate", out bool simFlag, out var simModelId) || simFlag)
        {
            if (string.IsNullOrWhiteSpace(simModelId) || !SimulationCatalog.TryGet(simModelId, out var simProfile) || simProfile == null)
            {
                EnsureConsoleAttachedIfInteractive();
                var label = string.IsNullOrWhiteSpace(simModelId) ? "<missing>" : simModelId;
                Console.Error.WriteLine($"Error: unknown simulation model '{label}'.");
                Console.Error.WriteLine($"Available model IDs: {string.Join(", ", SimulationCatalog.GetIds())}");
                Console.Error.Flush();
                Environment.ExitCode = 2;
                return;
            }

            RunInteractiveSimulation(simProfile, startMinimized);
            return;
        }

        if (TryParseOptionValue(args, "--simulate-ini", out bool simIniFlag, out var simIniPath) || simIniFlag)
        {
            if (string.IsNullOrWhiteSpace(simIniPath))
            {
                EnsureConsoleAttachedIfInteractive();
                Console.Error.WriteLine("Error: --simulate-ini requires a path to an Acer NitroSense/PredatorSense .ini file.");
                Console.Error.Flush();
                Environment.ExitCode = 2;
                return;
            }

            SimulationProfile iniProfile;
            try
            {
                iniProfile = NitroSenseIniProfileLoader.LoadFile(simIniPath);
            }
            catch (Exception ex)
            {
                EnsureConsoleAttachedIfInteractive();
                Console.Error.WriteLine($"Error: failed to load simulation INI '{simIniPath}': {ex.Message}");
                Console.Error.Flush();
                Environment.ExitCode = 2;
                return;
            }

            RunInteractiveSimulation(iniProfile, startMinimized);
            return;
        }

        if (TryParseOptionValue(args, "--replay", out bool replayFlag, out var replayZipPath) || replayFlag)
        {
            if (string.IsNullOrWhiteSpace(replayZipPath))
            {
                EnsureConsoleAttachedIfInteractive();
                Console.Error.WriteLine("Error: --replay requires a path to an N-Helper diagnostics .zip archive.");
                Console.Error.Flush();
                Environment.ExitCode = 2;
                return;
            }

            SimulationProfile replayProfile;
            try
            {
                replayProfile = DiagnosticZipProfileLoader.LoadZip(replayZipPath);
            }
            catch (Exception ex)
            {
                EnsureConsoleAttachedIfInteractive();
                Console.Error.WriteLine($"Error: failed to load replay diagnostics ZIP '{replayZipPath}': {ex.Message}");
                Console.Error.Flush();
                Environment.ExitCode = 2;
                return;
            }

            RunInteractiveSimulation(replayProfile, startMinimized);
            return;
        }

        Logger.Initialize("nhelper");
        WireUnhandledExceptionHandlers();

        // 6. Single-instance enforcement: wake existing popup if already running (unless launched minimized)
        _instanceMutex = new Mutex(true, AppIdentity.SingleInstanceMutex, out bool createdNew);
        if (!createdNew)
        {
            if (!startMinimized)
            {
                try
                {
                    using var ev = EventWaitHandle.OpenExisting(AppIdentity.ShowWindowEvent);
                    ev.Set();
                }
                catch (Exception ex)
                {
                    Logger.Warn("Single-instance wakeup signal failed.", ex);
                }
            }
            return;
        }

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        // 7. Keep scheduled task executable path and arguments in sync if startup is enabled
        try
        {
            var exePath = Environment.ProcessPath ?? Application.ExecutablePath;
            if (!string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath))
                StartupManager.SyncStartupTaskPathIfEnabled(exePath);
        }
        catch (Exception ex)
        {
            Logger.Warn("Startup task path sync failed.", ex);
        }

        using var engine = new NHelperEngine(previewMode: false);
        using var context = new TrayApplicationContext(engine, startMinimized);
        Application.Run(context);
    }
}
