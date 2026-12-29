using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace NHelper.Diagnostics;

/// <summary>
/// Minimal, dependency-free file logger. Hardware and power-plan failures used to be
/// swallowed silently; this gives users and maintainers a breadcrumb trail without
/// introducing a logging framework.
/// </summary>
public static class Logger
{
    private static readonly object Gate = new();
    private static readonly string DefaultLogDirectoryPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppIdentity.DataFolderName, "logs");
    private static readonly Lazy<Mutex?> CrossProcessGate = new(CreateCrossProcessGate);
    private const long MaxBytes = 1024 * 1024;
    private const int MaxFiles = 3;

    private static int _initialized;
    private static volatile string _role = "app";
    private static volatile bool _suppressFileOutput;
    private static volatile string? _logDirectoryOverride;
    private static volatile string? _simulationTag;
    private static volatile Action<string>? _simulationLogSink;

    internal static bool SuppressFileOutput
    {
        get => _suppressFileOutput;
        set => _suppressFileOutput = value;
    }

    internal static string? SimulationTag
    {
        get => _simulationTag;
        set => _simulationTag = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    internal static Action<string>? SimulationLogSink
    {
        get => _simulationLogSink;
        set => _simulationLogSink = value;
    }

    internal static string? LogDirectoryOverride
    {
        get => _logDirectoryOverride;
        set => _logDirectoryOverride = string.IsNullOrWhiteSpace(value) ? null : value;
    }

    public static string LogDirectory => _logDirectoryOverride ?? DefaultLogDirectoryPath;
    public static string Role => _role;

    /// <summary>
    /// Initializes the log once per process. The tray and dashboard are separate processes
    /// writing to the same file, so the role is recorded on every line and cross-process
    /// writes are serialized with a named mutex.
    /// </summary>
    public static void Initialize(string role = "app")
    {
        if (!string.IsNullOrWhiteSpace(role)) _role = role;
        if (_suppressFileOutput) return;
        if (Interlocked.Exchange(ref _initialized, 1) != 0) return;

        try
        {
            Directory.CreateDirectory(LogDirectory);
            Info($"{AppIdentity.ProductName} {NHelper.Helpers.AppVersion.Display} starting " +
                 $"(pid={Environment.ProcessId}, role={_role}, os={Environment.OSVersion.Version}, " +
                 $"runtime={RuntimeInformation.FrameworkDescription})");
        }
        catch
        {
            // Logging must never prevent the app from starting.
        }
    }

    public static void Info(string message) => Write("INFO", message, null);
    public static void Warn(string message, Exception? exception = null) => Write("WARN", message, exception);
    public static void Error(string message, Exception? exception = null) => Write("ERROR", message, exception);

    /// <summary>Current log first, then rotated logs oldest-last.</summary>
    public static IReadOnlyList<string> GetLogFiles()
    {
        if (_suppressFileOutput && _logDirectoryOverride == null)
            return Array.Empty<string>();

        var logDir = LogDirectory;
        var logPath = Path.Combine(logDir, "nhelper.log");
        var files = new List<string>();
        if (File.Exists(logPath)) files.Add(logPath);

        for (var i = 1; i <= MaxFiles; i++)
        {
            var path = Path.Combine(logDir, $"nhelper.{i}.log");
            if (File.Exists(path)) files.Add(path);
        }

        return files;
    }

    private static void Write(string level, string message, Exception? exception)
    {
        var sink = _simulationLogSink;
        var simTag = _simulationTag;

        if (_suppressFileOutput && sink == null) return;

        var lineBuilder = new StringBuilder()
            .Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"))
            .Append(" [").Append(level).Append("] [")
            .Append(_role).Append(':').Append(Environment.ProcessId).Append("] ");

        if (!string.IsNullOrEmpty(simTag))
        {
            if (simTag.StartsWith('[') && simTag.EndsWith(']'))
                lineBuilder.Append(simTag).Append(' ');
            else
                lineBuilder.Append('[').Append(simTag).Append("] ");
        }

        lineBuilder.Append(message);

        if (exception != null)
        {
            lineBuilder.AppendLine();
            lineBuilder.Append(exception);
        }

        var formatted = lineBuilder.ToString();

        if (sink != null)
        {
            try { sink(formatted); }
            catch { }
        }

        if (_suppressFileOutput) return;

        try
        {
            lock (Gate)
            {
                if (_suppressFileOutput) return;

                var logDir = LogDirectory;
                var logPath = Path.Combine(logDir, "nhelper.log");
                Directory.CreateDirectory(logDir);

                var ownsCrossProcessGate = EnterCrossProcessGate();
                try
                {
                    RotateIfNeeded(logDir, logPath);
                    File.AppendAllText(logPath, formatted + Environment.NewLine, new UTF8Encoding(false));
                }
                finally
                {
                    ExitCrossProcessGate(ownsCrossProcessGate);
                }
            }
        }
        catch
        {
            // Never throw from diagnostics.
        }
    }

    private static void RotateIfNeeded(string logDir, string logPath)
    {
        if (!File.Exists(logPath) || new FileInfo(logPath).Length < MaxBytes) return;

        for (var i = MaxFiles - 1; i >= 1; i--)
        {
            var source = Path.Combine(logDir, $"nhelper.{i}.log");
            var destination = Path.Combine(logDir, $"nhelper.{i + 1}.log");
            if (!File.Exists(source)) continue;
            if (File.Exists(destination)) File.Delete(destination);
            File.Move(source, destination);
        }

        File.Move(logPath, Path.Combine(logDir, "nhelper.1.log"), overwrite: true);
    }

    private static Mutex? CreateCrossProcessGate()
    {
        try
        {
            // Local\ is scoped to the current logon session, which is exactly the scope the
            // tray and dashboard share. Global\ would need additional privileges.
            return new Mutex(false, AppIdentity.LogMutex);
        }
        catch
        {
            return null;
        }
    }

    private static bool EnterCrossProcessGate()
    {
        if (_logDirectoryOverride != null) return false;
        var gate = CrossProcessGate.Value;
        if (gate == null) return false;

        try
        {
            return gate.WaitOne(TimeSpan.FromSeconds(2));
        }
        catch (AbandonedMutexException)
        {
            // The previous owner died while holding it; we now own it.
            return true;
        }
        catch
        {
            // If the mutex cannot be used, still attempt the write. The append is best-effort.
            return false;
        }
    }

    private static void ExitCrossProcessGate(bool owned)
    {
        if (!owned) return;
        var gate = CrossProcessGate.Value;
        if (gate == null) return;

        try
        {
            gate.ReleaseMutex();
        }
        catch
        {
            // Not owned (or already released); never throw from diagnostics.
        }
    }
}
