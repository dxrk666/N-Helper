using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Security;
using System.Text;
using System.Xml.Linq;
using NHelper.Diagnostics;

namespace NHelper.Managers;

public static class StartupManager
{
    private const string TaskName = AppIdentity.StartupTaskName;

    public static bool CheckStartupTask()
    {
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

    /// <summary>Alias matching upstream 0.22.0 call sites.</summary>
    public static void EnsureStartupPath(string exePath) => SyncStartupTaskPathIfEnabled(exePath);

    /// <summary>
    /// If the startup scheduled task exists but points to a moved/renamed executable path,
    /// silently updates the task to the current executable path so the next Windows logon succeeds.
    /// </summary>
    public static void SyncStartupTaskPathIfEnabled(string currentExePath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(currentExePath) || !File.Exists(currentExePath))
                return;

            var query = RunSchtasks($"/query /tn \"{TaskName}\" /xml");
            if (query.ExitCode != 0)
                return;

            var configured = ExtractCommandFromTaskXml(query.Output);
            if (string.IsNullOrWhiteSpace(configured))
                return;

            var normalizedConfigured = Path.GetFullPath(configured);
            var normalizedCurrent = Path.GetFullPath(currentExePath);
            if (string.Equals(normalizedConfigured, normalizedCurrent, StringComparison.OrdinalIgnoreCase))
                return;

            if (ToggleStartupTask(true, normalizedCurrent))
                Logger.Info($"Startup: updated scheduled task path from '{configured}' to '{normalizedCurrent}'.");
            else
                Logger.Warn($"Startup: scheduled task points to stale path '{configured}' and could not be updated.");
        }
        catch (Exception ex)
        {
            Logger.Warn("Startup: path sync check failed.", ex);
        }
    }
    public static Dictionary<string, object?> GetDiagnosticsSnapshot()
    {
        var result = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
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
        try
        {
            if (enable)
            {
                if (!File.Exists(exePath))
                {
                    Logger.Warn($"Startup: executable not found at '{exePath}'.");
                    return false;
                }

                var escapedPath = SecurityElement.Escape(exePath);
                var workDir = Path.GetDirectoryName(exePath) ?? "";
                var workDirElement = string.IsNullOrWhiteSpace(workDir)
                    ? ""
                    : $"\n      <WorkingDirectory>{SecurityElement.Escape(workDir)}</WorkingDirectory>";
                var xml = $@"<?xml version=""1.0"" encoding=""UTF-16""?>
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
      <Command>{escapedPath}</Command>{workDirElement}
    </Exec>
  </Actions>
</Task>";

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
