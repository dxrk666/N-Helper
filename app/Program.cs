using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using NHelper.Diagnostics;
using NHelper.Engine;
using NHelper.Localization;
using NHelper.Managers;
using NHelper.Ui;

namespace NHelper;

internal static class Program
{
    private static Mutex? _instanceMutex;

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

        Logger.Initialize("nhelper");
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

        bool startMinimized = ShouldStartMinimized(args);

        // 5. Single-instance enforcement: wake existing popup if already running (unless launched minimized)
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

        // 6. Keep scheduled task executable path and arguments in sync if startup is enabled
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
