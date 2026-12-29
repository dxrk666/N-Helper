using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Security;
using System.Text;
using System.Xml.Linq;
using NHelper.Diagnostics;
using NHelper.Simulation;

namespace NHelper.Managers;

public static class StartupManager
{
    private const string TaskName = AppIdentity.StartupTaskName;
    internal const string MinimizedArgument = "--minimized";

    public static bool CheckStartupTask()
    {
        if (SimulationRuntime.IsActive)
            return false;

        var result = RunSchtasks($"/query /tn \"{TaskName}\"");
        return result.ExitCode == 0;
    }

    /// <summary>
    /// Parses the Exec/Command path from schtasks /query /xml output (namespace-agnostic).
    /// </summary>
    internal static string? ExtractCommandFromTaskXml(string? xml)
    {
        if (string.IsNullOrWhiteSpace(xml)) return null;

        try
        {
            var cleaned = xml.Replace("\0", "");
            var doc = XDocument.Parse(cleaned);
            foreach (var elem in doc.Descendants())
            {
                if (string.Equals(elem.Name.LocalName, "Command", StringComparison.OrdinalIgnoreCase))
                {
                    var val = elem.Value?.Trim().Trim('"');
                    return string.IsNullOrWhiteSpace(val) ? null : val;
                }
            }
        }
        catch { }

        return null;
    }

    /// <summary>
    /// Parses the Exec/Arguments value from schtasks /query /xml output (namespace-agnostic).
    /// </summary>
    internal static string? ExtractArgumentsFromTaskXml(string? xml)
    {
        if (string.IsNullOrWhiteSpace(xml)) return null;

        try
        {
            var cleaned = xml.Replace("\0", "");
            var doc = XDocument.Parse(cleaned);
            foreach (var elem in doc.Descendants())
            {
                if (string.Equals(elem.Name.LocalName, "Arguments", StringComparison.OrdinalIgnoreCase))
                {
                    var val = elem.Value?.Trim();
                    return string.IsNullOrWhiteSpace(val) ? null : val;
                }
            }
        }
        catch { }

        return null;
    }

    /// <summary>
    /// Returns true if the scheduled-task argument string contains the <c>--minimized</c> token.
    /// </summary>
    internal static bool HasMinimizedArgument(string? arguments)
    {
        if (string.IsNullOrWhiteSpace(arguments))
            return false;

        foreach (var rawToken in arguments.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            var token = rawToken.Trim('"');
            if (string.Equals(token, MinimizedArgument, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Returns true when an existing scheduled task XML needs to be refreshed because either
    /// its <c>&lt;Command&gt;</c> path differs from <paramref name="currentExePath"/> or its
    /// <c>&lt;Arguments&gt;</c> does not include <c>--minimized</c>.
    /// </summary>
    internal static bool NeedsStartupTaskUpdate(string? xml, string currentExePath)
    {
        if (string.IsNullOrWhiteSpace(currentExePath))
            return false;

        var configured = ExtractCommandFromTaskXml(xml);
        if (string.IsNullOrWhiteSpace(configured))
            return false;

        string normalizedConfigured;
        string normalizedCurrent;
        try
        {
            normalizedConfigured = Path.GetFullPath(configured);
            normalizedCurrent = Path.GetFullPath(currentExePath);
        }
        catch
        {
            return false;
        }

        if (!string.Equals(normalizedConfigured, normalizedCurrent, StringComparison.OrdinalIgnoreCase))
            return true;

        var configuredArgs = ExtractArgumentsFromTaskXml(xml);
        return !HasMinimizedArgument(configuredArgs);
    }

    /// <summary>
    /// Builds the Windows Task Scheduler XML with <c>&lt;Command&gt;</c>, <c>&lt;Arguments&gt;</c>,
    /// and optional <c>&lt;WorkingDirectory&gt;</c> in strict schema sequence order.
    /// </summary>
    internal static string BuildStartupTaskXml(string exePath, string workingDirectory)
    {
        var escapedPath = SecurityElement.Escape(exePath) ?? string.Empty;
        var escapedArgs = SecurityElement.Escape(MinimizedArgument) ?? MinimizedArgument;
        var workDirElement = string.IsNullOrWhiteSpace(workingDirectory)
            ? ""
            : $"\n      <WorkingDirectory>{SecurityElement.Escape(workingDirectory)}</WorkingDirectory>";

        return $@"<?xml version=""1.0"" encoding=""UTF-16""?>
<Task version=""1.2"" xmlns=""http://schemas.microsoft.com/windows/2004/02/mit/task"">
  <Triggers>
    <LogonTrigger>
      <Enabled>true</Enabled>
      <Delay>PT5S</Delay>
    </LogonTrigger>
  </Triggers>
  <Principals>
    <Principal id=""Author"">
      <LogonType>InteractiveToken</LogonType>
      <RunLevel>HighestAvailable</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <AllowStartOnDemand>true</AllowStartOnDemand>
    <Enabled>true</Enabled>
    <RunOnlyIfIdle>false</RunOnlyIfIdle>
  </Settings>
  <Actions Context=""Author"">
    <Exec>
      <Command>{escapedPath}</Command>
      <Arguments>{escapedArgs}</Arguments>{workDirElement}
    </Exec>
  </Actions>
</Task>";
    }

    /// <summary>Alias matching upstream 0.22.0 call sites.</summary>
    public static void EnsureStartupPath(string exePath) => SyncStartupTaskPathIfEnabled(exePath);

    /// <summary>
    /// If the startup scheduled task exists but points to a moved/renamed executable path
    /// or lacks <c>--minimized</c> (e.g. upgrading from v1.1.0), silently updates the task
    /// so the next Windows logon starts cleanly into the system tray.
    /// </summary>
    public static void SyncStartupTaskPathIfEnabled(string currentExePath)
    {
        if (SimulationRuntime.IsActive)
            return;

        try
        {
            if (string.IsNullOrWhiteSpace(currentExePath) || !File.Exists(currentExePath))
                return;

            var query = RunSchtasks($"/query /tn \"{TaskName}\" /xml");
            if (query.ExitCode != 0)
                return;

            if (!NeedsStartupTaskUpdate(query.Output, currentExePath))
                return;

            var configured = ExtractCommandFromTaskXml(query.Output);
            var configuredArgs = ExtractArgumentsFromTaskXml(query.Output);
            var normalizedCurrent = Path.GetFullPath(currentExePath);

            if (ToggleStartupTask(true, normalizedCurrent))
                Logger.Info($"Startup: updated scheduled task (command='{configured}' -> '{normalizedCurrent}', args='{configuredArgs ?? ""}' -> '{MinimizedArgument}').");
            else
                Logger.Warn($"Startup: scheduled task needed update (command='{configured}', args='{configuredArgs ?? ""}') and could not be updated.");
        }
        catch (Exception ex)
        {
            Logger.Warn("Startup: path sync check failed.", ex);
        }
    }
    public static Dictionary<string, object?> GetDiagnosticsSnapshot()
    {
        var result = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        if (SimulationRuntime.IsActive)
        {
            result["taskExists"] = false;
            result["simulated"] = true;
            return result;
        }
        try
        {
            var query = RunSchtasks($"/query /tn \"{TaskName}\" /v /fo LIST");
            result["taskExists"] = query.ExitCode == 0;
            result["exitCode"] = query.ExitCode;
            result["query"] = query.Output.Trim();
        }
        catch (Exception ex)
        {
            Logger.Warn("Startup: diagnostics query failed.", ex);
            result["error"] = ex.Message;
        }

        return result;
    }

    public static bool ToggleStartupTask(bool enable, string exePath)
    {
        if (SimulationRuntime.IsActive)
            return false;

        try
        {
            if (enable)
            {
                if (!File.Exists(exePath))
                {
                    Logger.Warn($"Startup: executable not found at '{exePath}'.");
                    return false;
                }

                var workDir = Path.GetDirectoryName(exePath) ?? "";
                var xml = BuildStartupTaskXml(exePath, workDir);

                var tempFile = Path.Combine(Path.GetTempPath(), $"nhelper-task-{Guid.NewGuid():N}.xml");
                try
                {
                    // The task XML declaration says UTF-16; schtasks rejects a mismatched file.
                    File.WriteAllText(tempFile, xml, Encoding.Unicode);
                    var result = RunSchtasks($"/create /tn \"{TaskName}\" /xml \"{tempFile}\" /f");
                    if (result.ExitCode != 0)
                        Logger.Warn($"Startup: task creation failed (exit {result.ExitCode}): {result.Output.Trim()}");
                    return result.ExitCode == 0;
                }
                finally
                {
                    try { File.Delete(tempFile); } catch { }
                }
            }
            else
            {
                var result = RunSchtasks($"/delete /tn \"{TaskName}\" /f");
                if (result.ExitCode == 0) return true;

                // Deleting a task that does not exist is not a failure.
                if (!CheckStartupTask()) return true;

                Logger.Warn($"Startup: task deletion failed (exit {result.ExitCode}): {result.Output.Trim()}");
                return false;
            }
        }
        catch (Exception ex)
        {
            Logger.Error("Startup: failed to update the startup task.", ex);
            return false;
        }
    }

    private static (int ExitCode, string Output) RunSchtasks(string arguments)
    {
        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo("schtasks.exe", arguments)
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                }
            };

            process.Start();

            // Read both pipes concurrently; reading one to completion while the other fills
            // its buffer can deadlock.
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();

            if (!process.WaitForExit(15_000))
            {
                try { process.Kill(); } catch { }
                return (-1, "schtasks timed out");
            }

            var output = stdout.GetAwaiter().GetResult() + stderr.GetAwaiter().GetResult();
            return (process.ExitCode, output);
        }
        catch (Exception ex)
        {
            Logger.Warn($"Startup: could not run schtasks {arguments}.", ex);
            return (-1, ex.Message);
        }
    }
}
