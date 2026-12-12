using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Threading;
using System.Threading.Tasks;
using NHelper.Diagnostics;

namespace NHelper.Managers;

/// <summary>
/// Push-based process start/stop notifications from WMI's <c>Win32_ProcessStartTrace</c> and
/// <c>Win32_ProcessStopTrace</c>. Tracks live processes by PID (eliminating startup double-counts
/// and zombie re-adds) and accounts for Windows kernel <c>EPROCESS.ImageFileName</c> 14-character
/// truncation on long executable names (e.g. <c>Cyberpunk2077.exe</c> -> <c>Cyberpunk2077.</c>).
/// </summary>
internal sealed class ProcessEventWatcher : IDisposable
{
    private static readonly int[] RestartBackoffSeconds = [5, 10, 15];
    private const int KernelImageNameMaxChars = 14;

    private readonly object _gate = new();
    private readonly Dictionary<int, string> _pidToName = new();

    private ManagementEventWatcher? _startWatcher;
    private ManagementEventWatcher? _stopWatcher;
    private string[] _executables = [];
    private volatile bool _stopping;
    private volatile bool _isRunning;
    private int _restarting;

    /// <summary>Raised for every watched process start/stop with (matchName, started, pid).</summary>
    public event Action<string, bool, int>? ProcessChanged;

    /// <summary>Raised after a fresh snapshot, so the consumer can reconcile missed events.</summary>
    public event Action? Resynced;

    /// <summary>Raised if WMI event subscription cannot recover after retries so caller can enable polling.</summary>
    public event Action? RestartFailed;

    public bool IsRunning => _isRunning;

    /// <summary>
    /// Watches only the named executables (file names with extension). Includes 14-character
    /// prefixes for names longer than 14 characters because kernel trace events truncate
    /// <c>ProcessName</c> to <c>EPROCESS.ImageFileName</c>.
    /// </summary>
    public bool Start(IReadOnlyCollection<string> executables)
    {
        lock (_gate)
        {
            if (_stopping) return false;
            if (_isRunning) return true;
            if (executables.Count == 0) return false;

            _executables = [.. executables];

            try
            {
                _startWatcher = Create("Win32_ProcessStartTrace", OnProcessStarted);
                _stopWatcher = Create("Win32_ProcessStopTrace", OnProcessStopped);
                _startWatcher.Start();
                _stopWatcher.Start();
                SnapshotLocked(excludePid: -1);
                _isRunning = true;
                Logger.Info($"App profiles: process events active for {_executables.Length} app(s) " +
                            $"({_pidToName.Count} processes tracked).");
                return true;
            }
            catch (Exception ex)
            {
                Logger.Warn("App profiles: process event subscription failed.", ex);
                DisposeWatchersLocked();
                _isRunning = false;
                return false;
            }
        }
    }

    /// <summary>The current running names; a copy, so the caller can evaluate without the lock.</summary>
    public HashSet<string> RunningNames()
    {
        lock (_gate)
            return new HashSet<string>(_pidToName.Values, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Replaces the tracked PIDs with a fresh live process snapshot (skipping exited/excluded PIDs).</summary>
    public void Resync(int excludePid = -1)
    {
        lock (_gate)
        {
            if (_stopping || !_isRunning) return;
            SnapshotLocked(excludePid);
        }

        RaiseResynced();
    }

    public void Dispose()
    {
        _stopping = true;
        lock (_gate)
        {
            DisposeWatchersLocked();
            _isRunning = false;
            _pidToName.Clear();
        }
    }

    private ManagementEventWatcher Create(string eventClass, EventArrivedEventHandler handler)
    {
        var watcher = new ManagementEventWatcher(
            new ManagementScope(@"\\.\root\cimv2"),
            new WqlEventQuery(BuildWqlQuery(eventClass, _executables)));
        watcher.EventArrived += handler;
        watcher.Stopped += OnWatcherStopped;
        return watcher;
    }

    /// <summary>
    /// Builds WQL filtering both exact executable names and their 14/15-character kernel trace
    /// truncations so WMI delivers start/stop traces for long game executable names.
    /// </summary>
    internal static string BuildWqlQuery(string eventClass, IReadOnlyList<string> executables)
    {
        if (executables.Count == 0) return $"SELECT * FROM {eventClass}";

        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in executables)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var name = raw.Trim();
            candidates.Add(name);
            if (name.Length > KernelImageNameMaxChars)
                candidates.Add(name[..KernelImageNameMaxChars]);
            if (name.Length > KernelImageNameMaxChars + 1)
                candidates.Add(name[..(KernelImageNameMaxChars + 1)]);
        }

        if (candidates.Count == 0) return $"SELECT * FROM {eventClass}";

        var predicate = string.Join(" OR ",
            candidates.Select(name => $"ProcessName = '{name.Replace("'", "''")}'"));
        return $"SELECT * FROM {eventClass} WHERE {predicate}";
    }

    /// <summary>
    /// Maps a WMI trace <c>ProcessName</c> (possibly truncated at 14 characters) back to the
    /// watched rule's <c>MatchName</c> (filename without extension).
    /// </summary>
    internal static string ResolveWatchedName(string? rawProcessName, IReadOnlyCollection<string> watchedExecutables)
    {
        if (string.IsNullOrWhiteSpace(rawProcessName)) return "";
        var raw = rawProcessName.Trim();

        // 1. Exact executable or match-name hit.
        foreach (var exe in watchedExecutables)
        {
            if (string.Equals(exe, raw, StringComparison.OrdinalIgnoreCase))
                return Path.GetFileNameWithoutExtension(exe).Trim();
        }

        // 2. Kernel 14/15-char truncation match against watched executables.
        if (raw.Length >= KernelImageNameMaxChars)
        {
            string? uniqueMatch = null;
            foreach (var exe in watchedExecutables)
            {
                if (exe.Length > raw.Length && exe.StartsWith(raw, StringComparison.OrdinalIgnoreCase))
                {
                    var matchName = Path.GetFileNameWithoutExtension(exe).Trim();
                    if (uniqueMatch is not null && !string.Equals(uniqueMatch, matchName, StringComparison.OrdinalIgnoreCase))
                        return ""; // Ambiguous prefix — caller will resolve via PID or Resync.
                    uniqueMatch = matchName;
                }
            }

            if (uniqueMatch is not null)
                return uniqueMatch;
        }

        return Path.GetFileNameWithoutExtension(raw).Trim();
    }

    private void OnProcessStarted(object sender, EventArrivedEventArgs e)
    {
        try
        {
            if (_stopping) return;

            var pid = TryReadPid(e.NewEvent);
            var rawName = e.NewEvent["ProcessName"]?.ToString();
            var name = "";

            if (pid > 0 && rawName is { Length: >= KernelImageNameMaxChars })
                name = TryReadLiveProcessName(pid) ?? "";

            if (name.Length == 0)
                name = ResolveWatchedName(rawName, _executables);

            if (name.Length == 0)
            {
                // Ambiguous 14-char prefix: fall back to a live snapshot.
                Resync();
                return;
            }

            lock (_gate)
            {
                if (_stopping) return;
                if (pid > 0)
                    _pidToName[pid] = name;
            }

            RaiseChanged(name, started: true, pid);
        }
        finally
        {
            // Release the event's COM object now instead of leaving it to the finalizer.
            try { e.NewEvent?.Dispose(); } catch { }
        }
    }

    private void OnProcessStopped(object sender, EventArrivedEventArgs e)
    {
        try
        {
            if (_stopping) return;

            var pid = TryReadPid(e.NewEvent);
            var rawName = e.NewEvent["ProcessName"]?.ToString();
            string name = "";

            lock (_gate)
            {
                if (_stopping) return;

                if (pid > 0 && _pidToName.Remove(pid, out var tracked))
                {
                    name = tracked;
                }
                else
                {
                    name = ResolveWatchedName(rawName, _executables);
                    // Only evict by name when the event carried no usable PID; when a positive PID
                    // wasn't tracked (e.g. a short-lived helper/child exiting), never evict another
                    // live PID sharing the same executable name.
                    if (pid <= 0 && name.Length > 0)
                    {
                        var stalePid = _pidToName.FirstOrDefault(kv =>
                            string.Equals(kv.Value, name, StringComparison.OrdinalIgnoreCase)).Key;
                        if (stalePid > 0) _pidToName.Remove(stalePid);
                    }
                }
            }

            if (name.Length == 0)
            {
                Resync(excludePid: pid);
                return;
            }

            RaiseChanged(name, started: false, pid);
        }
        finally
        {
            try { e.NewEvent?.Dispose(); } catch { }
        }
    }

    private void OnWatcherStopped(object? sender, StoppedEventArgs e)
    {
        if (_stopping) return;
        if (Interlocked.Exchange(ref _restarting, 1) != 0) return;

        Logger.Warn("App profiles: the process event subscription stopped; resubscribing.");
        _ = Task.Run(async () =>
        {
            try
            {
                foreach (var delaySec in RestartBackoffSeconds)
                {
                    await Task.Delay(TimeSpan.FromSeconds(delaySec)).ConfigureAwait(false);
                    if (_stopping) return;

                    string[] targets;
                    lock (_gate)
                    {
                        if (_stopping) return;
                        DisposeWatchersLocked();
                        _isRunning = false;
                        targets = _executables;
                    }

                    if (Start(targets))
                    {
                        RaiseResynced();
                        return;
                    }
                }

                if (!_stopping)
                {
                    Logger.Warn("App profiles: could not re-establish WMI process events; falling back to polling.");
                    try { RestartFailed?.Invoke(); }
                    catch (Exception ex) { Logger.Warn("App profiles: RestartFailed handler threw.", ex); }
                }
            }
            catch (Exception ex)
            {
                Logger.Warn("App profiles: watcher recovery loop failed.", ex);
            }
            finally
            {
                Interlocked.Exchange(ref _restarting, 0);
            }
        });
    }

    private void SnapshotLocked(int excludePid)
    {
        _pidToName.Clear();

        foreach (var process in Process.GetProcesses())
        {
            try
            {
                var pid = process.Id;
                if (pid <= 0 || pid == excludePid) continue;

                // Skip zombie/terminating EPROCESS entries whose stop trace already fired.
                try
                {
                    if (process.HasExited) continue;
                }
                catch (Win32Exception)
                {
                    // Protected / elevated system process — still alive.
                }
                catch (InvalidOperationException)
                {
                    continue;
                }

                var name = process.ProcessName;
                if (string.IsNullOrWhiteSpace(name)) continue;

                _pidToName[pid] = name;
            }
            catch (InvalidOperationException) { }
            catch (Win32Exception) { }
            finally
            {
                process.Dispose();
            }
        }
    }

    private static int TryReadPid(ManagementBaseObject? evt)
    {
        try
        {
            var raw = evt?["ProcessID"];
            return raw is null ? -1 : Convert.ToInt32(raw);
        }
        catch
        {
            return -1;
        }
    }

    private static string? TryReadLiveProcessName(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return string.IsNullOrWhiteSpace(p.ProcessName) ? null : p.ProcessName;
        }
        catch
        {
            return null;
        }
    }

    private void RaiseChanged(string name, bool started, int pid)
    {
        try
        {
            ProcessChanged?.Invoke(name, started, pid);
        }
        catch (Exception ex)
        {
            Logger.Warn("App profiles: a process-event handler failed.", ex);
        }
    }

    private void RaiseResynced()
    {
        try
        {
            Resynced?.Invoke();
        }
        catch (Exception ex)
        {
            Logger.Warn("App profiles: a resync handler failed.", ex);
        }
    }

    private void DisposeWatchersLocked()
    {
        if (_startWatcher != null)
        {
            _startWatcher.EventArrived -= OnProcessStarted;
            _startWatcher.Stopped -= OnWatcherStopped;
            try { _startWatcher.Stop(); } catch { }
            try { _startWatcher.Dispose(); } catch { }
            _startWatcher = null;
        }

        if (_stopWatcher != null)
        {
            _stopWatcher.EventArrived -= OnProcessStopped;
            _stopWatcher.Stopped -= OnWatcherStopped;
            try { _stopWatcher.Stop(); } catch { }
            try { _stopWatcher.Dispose(); } catch { }
            _stopWatcher = null;
        }
    }
}
