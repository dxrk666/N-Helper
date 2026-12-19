using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using NHelper.Diagnostics;
using NHelper.Helpers;
using NHelper.Managers;

namespace NHelper.Engine;

internal interface IAntiCheatProcessWatcher : IDisposable
{
    event Action<string, bool, int>? ProcessChanged;
    event Action? Resynced;
    event Action? RestartFailed;
    bool Start(IReadOnlyCollection<string> executables);
    HashSet<string> RunningNames();
}

/// <summary>
/// Push-based Auto Anti-Cheat coordinator driven by <see cref="ProcessEventWatcher"/>
/// with a 4.5s polling fallback activated only when WMI watcher start or restart fails.
/// </summary>
internal sealed class AntiCheatCoordinator : IDisposable
{
    private readonly CancellationToken _stopToken;
    private readonly Action? _onStateChanged;
    private readonly Func<bool> _isEnabled;
    private readonly Func<string> _getProcessList;
    private readonly Func<bool> _isPawnPaused;
    private readonly Func<Task> _pausePawnAsync;
    private readonly Func<Task> _resumePawnAsync;
    private readonly Func<IAntiCheatProcessWatcher> _watcherFactory;
    private readonly Func<IReadOnlyCollection<string>> _snapshotProcesses;
    private readonly int _fallbackInitialDelayMs;
    private readonly int _fallbackIntervalMs;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _watcherGate = new();

    private WatcherRegistration? _watcher;
    private System.Threading.Timer? _fallbackTimer;
    private int _started;
    private int _disposed;
    private int _fallbackRunning;
    private volatile bool _fallbackPollingActive;
    private volatile bool _pausedByUs;

    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    internal bool IsFallbackPollingActive => _fallbackPollingActive;
    internal bool PausedByUs => _pausedByUs;

    public AntiCheatCoordinator(CancellationToken stopToken, Action? onStateChanged = null)
        : this(
            stopToken,
            onStateChanged,
            isEnabled: null,
            getProcessList: null,
            isPawnPaused: null,
            pausePawnAsync: null,
            resumePawnAsync: null,
            watcherFactory: null,
            snapshotProcesses: null)
    {
    }

    internal AntiCheatCoordinator(
        CancellationToken stopToken,
        Action? onStateChanged = null,
        Func<bool>? isEnabled = null,
        Func<string>? getProcessList = null,
        Func<bool>? isPawnPaused = null,
        Func<Task>? pausePawnAsync = null,
        Func<Task>? resumePawnAsync = null,
        Func<IAntiCheatProcessWatcher>? watcherFactory = null,
        Func<IReadOnlyCollection<string>>? snapshotProcesses = null,
        int fallbackInitialDelayMs = 500,
        int fallbackIntervalMs = 4500)
    {
        _stopToken = stopToken;
        _onStateChanged = onStateChanged;
        _isEnabled = isEnabled ?? (() => AutoAntiCheatManager.IsEnabled);
        _getProcessList = getProcessList ?? (() => AutoAntiCheatManager.ProcessList);
        _isPawnPaused = isPawnPaused ?? (() => PawnIo.IsAntiCheatPaused);
        _pausePawnAsync = pausePawnAsync ?? (() => PawnIoServiceController.PauseForAntiCheatAsync());
        _resumePawnAsync = resumePawnAsync ?? (() => PawnIoServiceController.ResumeDriverAsync());
        _watcherFactory = watcherFactory ?? (() => new ProcessEventWatcherAdapter());
        _snapshotProcesses = snapshotProcesses ?? CaptureRunningProcessNames;
        _fallbackInitialDelayMs = fallbackInitialDelayMs;
        _fallbackIntervalMs = fallbackIntervalMs;
    }

    internal static IReadOnlyList<string> FormatWatchExecutables(string? rawProcessList)
    {
        var parsed = AutoAntiCheatManager.ParseProcessList(rawProcessList);
        if (parsed.Count == 0)
            return Array.Empty<string>();

        var formatted = new List<string>(parsed.Count);
        foreach (var name in parsed)
        {
            formatted.Add(name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? name
                : name + ".exe");
        }
        return formatted;
    }

    internal bool TryAcquireAndReleaseGateAfterDispose()
    {
        bool cancelled = _stopToken.IsCancellationRequested;
        _gate.Wait();
        try
        {
            return cancelled;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Start()
    {
        lock (_watcherGate)
        {
            if (IsDisposed || _stopToken.IsCancellationRequested)
                return;
            if (Interlocked.Exchange(ref _started, 1) != 0)
                return;

            AppEvents.AutoAntiCheatChanged += Refresh;
            AppEvents.SettingsImported += Refresh;
            AppEvents.PawnIoStateChanged += OnPawnIoStateChanged;
        }

        Refresh();
    }

    public void Refresh()
    {
        WatcherRegistration? oldWatcher;
        System.Threading.Timer? oldTimer;

        lock (_watcherGate)
        {
            oldWatcher = _watcher;
            _watcher = null;
            oldTimer = _fallbackTimer;
            _fallbackTimer = null;
            _fallbackPollingActive = false;
        }

        DisposeRegistration(oldWatcher);
        try { oldTimer?.Dispose(); } catch { }

        if (IsDisposed || _stopToken.IsCancellationRequested || !_isEnabled())
            return;

        var executables = FormatWatchExecutables(_getProcessList());
        if (executables.Count == 0)
            return;

        WatcherRegistration? reg = null;
        WatcherRegistration? supersededWatcher = null;
        System.Threading.Timer? supersededTimer = null;
        bool startSucceeded = false;

        lock (_watcherGate)
        {
            if (IsDisposed || _stopToken.IsCancellationRequested || !_isEnabled())
                return;

            var watcher = _watcherFactory();
            reg = CreateRegistration(watcher);

            supersededWatcher = _watcher;
            _watcher = null;
            supersededTimer = _fallbackTimer;
            _fallbackTimer = null;
            _fallbackPollingActive = false;

            _watcher = reg;

            try
            {
                startSucceeded = watcher.Start(executables);
            }
            catch (Exception ex)
            {
                Logger.Warn("AutoAntiCheat: process event watcher start threw.", ex);
                startSucceeded = false;
            }

            if (!startSucceeded)
            {
                if (ReferenceEquals(_watcher, reg))
                    _watcher = null;
                if (!IsDisposed && !_stopToken.IsCancellationRequested && _isEnabled())
                    EnableFallbackTimerLocked();
            }
        }

        DisposeRegistration(supersededWatcher);
        try { supersededTimer?.Dispose(); } catch { }

        if (!startSucceeded)
        {
            DisposeRegistration(reg);
            return;
        }

        bool stillActive;
        lock (_watcherGate)
        {
            stillActive = ReferenceEquals(_watcher, reg) && !IsDisposed && !_stopToken.IsCancellationRequested;
        }
        if (stillActive)
            QueueWatcherEvaluation(reg);
    }

    internal async Task EvaluateRunningProcessesAsync(
        IEnumerable<string> runningProcessNames,
        CancellationToken cancellationToken = default)
    {
        CancellationTokenSource? linkedCts = null;
        var effectiveToken = _stopToken;
        if (cancellationToken.CanBeCanceled)
        {
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_stopToken, cancellationToken);
            effectiveToken = linkedCts.Token;
        }

        try
        {
            await _gate.WaitAsync(effectiveToken).ConfigureAwait(false);
            try
            {
                if (IsDisposed || _stopToken.IsCancellationRequested || cancellationToken.IsCancellationRequested || !_isEnabled())
                    return;

                await EvaluateCoreLockedAsync(runningProcessNames).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }
        finally
        {
            linkedCts?.Dispose();
        }
    }

    private async Task EvaluateCoreLockedAsync(IEnumerable<string> runningProcessNames)
    {
        var matched = AutoAntiCheatManager.FindActiveProcess(runningProcessNames, _getProcessList());
        if (!string.IsNullOrEmpty(matched))
        {
            if (!_isPawnPaused())
            {
                await _pausePawnAsync().ConfigureAwait(false);
                _pausedByUs = true;
                Logger.Info($"AutoAntiCheat: paused PawnIO because '{matched}' is running.");
                _onStateChanged?.Invoke();
            }
        }
        else if (_pausedByUs)
        {
            if (_isPawnPaused())
            {
                _pausedByUs = false;
                await _resumePawnAsync().ConfigureAwait(false);
                Logger.Info("AutoAntiCheat: resumed PawnIO after anti-cheat process exited.");
                _onStateChanged?.Invoke();
            }
            else
            {
                _pausedByUs = false;
            }
        }
    }

    private void OnPawnIoStateChanged()
    {
        if (IsDisposed || _stopToken.IsCancellationRequested || !_isEnabled() || _isPawnPaused())
            return;

        WatcherRegistration? active;
        lock (_watcherGate)
        {
            active = _watcher;
        }

        if (active != null)
        {
            QueueWatcherEvaluation(active);
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                if (IsDisposed || _stopToken.IsCancellationRequested || !_isEnabled() || _isPawnPaused())
                    return;

                var names = _snapshotProcesses();
                await EvaluateRunningProcessesAsync(names, _stopToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Logger.Warn("AutoAntiCheat: PawnIO state re-evaluation failed.", ex);
            }
        });
    }

    private void QueueWatcherEvaluation(WatcherRegistration reg)
    {
        if (IsDisposed || _stopToken.IsCancellationRequested)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                await _gate.WaitAsync(_stopToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                if (IsDisposed || _stopToken.IsCancellationRequested || !_isEnabled())
                    return;

                WatcherRegistration? active;
                lock (_watcherGate)
                {
                    active = _watcher;
                }
                if (!ReferenceEquals(active, reg))
                    return;

                var names = active.Watcher.RunningNames();
                await EvaluateCoreLockedAsync(names).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Logger.Warn("AutoAntiCheat: watcher evaluation failed.", ex);
            }
            finally
            {
                _gate.Release();
            }
        });
    }

    private void OnRestartFailed(WatcherRegistration failedReg)
    {
        WatcherRegistration? toDispose = null;
        bool activatedFallback = false;

        lock (_watcherGate)
        {
            if (!ReferenceEquals(_watcher, failedReg))
                return;

            toDispose = _watcher;
            _watcher = null;

            if (!IsDisposed && !_stopToken.IsCancellationRequested && _isEnabled())
            {
                EnableFallbackTimerLocked();
                activatedFallback = true;
            }
        }

        DisposeRegistration(toDispose);
        if (activatedFallback)
            Logger.Warn("AutoAntiCheat: WMI process watcher failed; fallback polling active.");
    }

    private void EnableFallbackTimerLocked()
    {
        if (_fallbackTimer != null)
            return;

        _fallbackPollingActive = true;
        _fallbackTimer = new System.Threading.Timer(OnFallbackTick, null, _fallbackInitialDelayMs, _fallbackIntervalMs);
    }

    private void OnFallbackTick(object? _)
    {
        if (IsDisposed || _stopToken.IsCancellationRequested)
            return;
        if (Interlocked.Exchange(ref _fallbackRunning, 1) == 1)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                if (IsDisposed || _stopToken.IsCancellationRequested || !_isEnabled())
                    return;

                var names = _snapshotProcesses();
                await EvaluateRunningProcessesAsync(names, _stopToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Logger.Warn("AutoAntiCheat: fallback poll check failed.", ex);
            }
            finally
            {
                Interlocked.Exchange(ref _fallbackRunning, 0);
            }
        });
    }

    private WatcherRegistration CreateRegistration(IAntiCheatProcessWatcher watcher)
    {
        WatcherRegistration? reg = null;
        Action<string, bool, int> onChanged = (_, _, _) =>
        {
            if (reg != null) QueueWatcherEvaluation(reg);
        };
        Action onResynced = () =>
        {
            if (reg != null) QueueWatcherEvaluation(reg);
        };
        Action onRestartFailed = () =>
        {
            if (reg != null) OnRestartFailed(reg);
        };

        reg = new WatcherRegistration(watcher, onChanged, onResynced, onRestartFailed);
        watcher.ProcessChanged += onChanged;
        watcher.Resynced += onResynced;
        watcher.RestartFailed += onRestartFailed;
        return reg;
    }

    private static void DisposeRegistration(WatcherRegistration? reg)
    {
        if (reg == null) return;
        reg.Watcher.ProcessChanged -= reg.OnProcessChanged;
        reg.Watcher.Resynced -= reg.OnResynced;
        reg.Watcher.RestartFailed -= reg.OnRestartFailed;
        try { reg.Watcher.Dispose(); } catch { }
    }

    private static IReadOnlyCollection<string> CaptureRunningProcessNames()
    {
        var procs = Process.GetProcesses();
        var names = new List<string>(procs.Length);
        foreach (var p in procs)
        {
            try
            {
                var name = p.ProcessName;
                if (!string.IsNullOrWhiteSpace(name))
                    names.Add(name);
            }
            catch { }
            finally { p.Dispose(); }
        }
        return names;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        WatcherRegistration? oldWatcher;
        System.Threading.Timer? oldTimer;

        lock (_watcherGate)
        {
            if (Volatile.Read(ref _started) != 0)
            {
                AppEvents.AutoAntiCheatChanged -= Refresh;
                AppEvents.SettingsImported -= Refresh;
                AppEvents.PawnIoStateChanged -= OnPawnIoStateChanged;
            }

            oldWatcher = _watcher;
            _watcher = null;
            oldTimer = _fallbackTimer;
            _fallbackTimer = null;
            _fallbackPollingActive = false;
        }

        DisposeRegistration(oldWatcher);
        try { oldTimer?.Dispose(); } catch { }
    }

    private sealed class WatcherRegistration
    {
        public readonly IAntiCheatProcessWatcher Watcher;
        public readonly Action<string, bool, int> OnProcessChanged;
        public readonly Action OnResynced;
        public readonly Action OnRestartFailed;

        public WatcherRegistration(
            IAntiCheatProcessWatcher watcher,
            Action<string, bool, int> onProcessChanged,
            Action onResynced,
            Action onRestartFailed)
        {
            Watcher = watcher;
            OnProcessChanged = onProcessChanged;
            OnResynced = onResynced;
            OnRestartFailed = onRestartFailed;
        }
    }

    private sealed class ProcessEventWatcherAdapter : IAntiCheatProcessWatcher
    {
        private readonly ProcessEventWatcher _inner = new();

        public event Action<string, bool, int>? ProcessChanged
        {
            add => _inner.ProcessChanged += value;
            remove => _inner.ProcessChanged -= value;
        }

        public event Action? Resynced
        {
            add => _inner.Resynced += value;
            remove => _inner.Resynced -= value;
        }

        public event Action? RestartFailed
        {
            add => _inner.RestartFailed += value;
            remove => _inner.RestartFailed -= value;
        }

        public bool Start(IReadOnlyCollection<string> executables) => _inner.Start(executables);
        public HashSet<string> RunningNames() => _inner.RunningNames();
        public void Dispose() => _inner.Dispose();
    }
}
