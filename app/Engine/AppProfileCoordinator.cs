using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NHelper.Diagnostics;
using NHelper.Enums;
using NHelper.Helpers;
using NHelper.Managers;

namespace NHelper.Engine;

internal sealed record AppPreRuleSnapshot(
    PowerProfile Profile,
    AppFanMode FanMode,
    bool WinKeyLocked,
    bool LcdOverdriveEnabled,
    string CurrentDtsPreset,
    RefreshMode RefreshMode,
    int RefreshHz,
    string? ActiveSceneId = null);

internal interface IAppProfileHost
{
    bool IsPreviewMode { get; }
    bool IsAmdCpu { get; }
    bool IsAcPower { get; }
    bool LcdOverdriveSupported { get; }
    bool DtsAvailable { get; }
    PowerProfile CurrentProfile { get; }
    AppFanMode CurrentFanMode { get; }
    bool WinKeyLocked { get; }
    bool LcdOverdriveEnabled { get; }
    string CurrentDtsPreset { get; }
    RefreshMode CurrentRefreshMode { get; }
    int CurrentRefreshHz { get; }
    string? ActiveSceneId { get; }

    Task SetPowerModeAsync(PowerProfile requested, bool showOsd, string trigger, bool suppressAmdSmuReapply = false);
    Task SetPowerAndFanModeAsync(PowerProfile requested, AppFanMode fanMode, bool showOsd, string trigger, bool suppressAmdSmuReapply = false);
    Task SetFanModeAsync(AppFanMode mode);
    Task ApplySceneAsync(Scene scene, bool suppressAmdSmuReapply = false);
    void RestoreActiveSceneId(string? sceneId);
    Task SetDtsPresetAsync(string presetKey);
    void SetLcdOverdrive(bool enable);
    void SetWinKeyLock(bool locked, bool showOsd);
    void SetRefreshFixed(int hz);
    void ApplyTemporaryRefreshRate(int hz);
    void RestoreRefreshRate(RefreshMode mode, int hz);
    Task<bool> TryApplyAmdSmuPresetAsync(string presetKey, string trigger);
    Task ScheduleAmdSmuReapplyAsync(string trigger);
    Task RestoreDefaultAmdSmuIfUnmanagedAsync(PowerProfile profile);
    void NotifyStateChanged();
}

/// <summary>
/// Coordinates per-app profile watching, pre-rule state capture, and rollback.
/// Lock ordering invariant: always acquire <see cref="Gate"/> (<c>_appProfileGate</c>)
/// BEFORE any <see cref="IAppProfileHost"/> operation that acquires <c>_powerGate</c>.
/// </summary>
internal sealed class AppProfileCoordinator : IDisposable
{
    private readonly IAppProfileHost _host;
    private readonly CancellationToken _stopToken;
    private readonly Func<bool> _isEnabled;
    private readonly Func<List<AppProfileRule>> _loadRules;
    private readonly Func<string, Scene?> _findScene;
    private readonly Action<string?> _persistActiveRule;

    private readonly SemaphoreSlim _appProfileGate = new(1, 1);
    private readonly object _watcherGate = new();
    private ProcessEventWatcher? _processWatcher;
    private string? _activeAppRuleExe;
    private AppPreRuleSnapshot? _preAppSnapshot;
    private bool _appRuleTouchedRefresh;
    private bool _appRuleAppliedSmu;
    private int _subscribed;
    private int _disposed;

    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    internal SemaphoreSlim Gate => _appProfileGate;
    public string? ActiveAppRuleExe => Volatile.Read(ref _activeAppRuleExe);
    internal AppPreRuleSnapshot? PreRuleSnapshot => _preAppSnapshot;

    public AppProfileCoordinator(IAppProfileHost host, CancellationToken stopToken)
        : this(host, stopToken, isEnabled: null, loadRules: null, findScene: null, persistActiveRule: null)
    {
    }

    internal AppProfileCoordinator(
        IAppProfileHost host,
        CancellationToken stopToken,
        Func<bool>? isEnabled = null,
        Func<List<AppProfileRule>>? loadRules = null,
        Func<string, Scene?>? findScene = null,
        Action<string?>? persistActiveRule = null)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _stopToken = stopToken;
        _isEnabled = isEnabled ?? (() => AppProfileStore.Enabled);
        _loadRules = loadRules ?? AppProfileStore.Load;
        _findScene = findScene ?? (id => SceneStore.Load().FirstOrDefault(s => s.Id == id));
        _persistActiveRule = persistActiveRule ?? (name =>
        {
            if (name != null)
                SettingsManager.Save(AppProfileStore.ActiveKey, name);
            else
                SettingsManager.Delete(AppProfileStore.ActiveKey);
        });
    }

    public void Start()
    {
        if (_host.IsPreviewMode || IsDisposed || _stopToken.IsCancellationRequested)
            return;

        lock (_watcherGate)
        {
            if (IsDisposed || _stopToken.IsCancellationRequested)
                return;
            if (Interlocked.CompareExchange(ref _subscribed, 1, 0) == 0)
                AppEvents.AppProfilesChanged += RestartWatcher;
        }

        RestartWatcher();
    }

    public void UnhookEvents()
    {
        lock (_watcherGate)
        {
            if (Interlocked.Exchange(ref _subscribed, 0) != 0)
                AppEvents.AppProfilesChanged -= RestartWatcher;
        }
    }

    public void RestartWatcher()
    {
        if (_host.IsPreviewMode)
            return;

        ProcessEventWatcher? oldWatcher;
        lock (_watcherGate)
        {
            oldWatcher = _processWatcher;
            _processWatcher = null;
        }
        DisposeWatcher(oldWatcher);

        if (IsDisposed || _stopToken.IsCancellationRequested || !_isEnabled())
            return;

        ProcessEventWatcher? newWatcher = null;
        try
        {
            var rules = _loadRules()
                .Where(r => r.Enabled && !string.IsNullOrWhiteSpace(r.Executable))
                .ToList();
            if (rules.Count == 0)
                return;

            newWatcher = new ProcessEventWatcher();
            newWatcher.ProcessChanged += OnProcessChanged;
            newWatcher.Resynced += OnWatchedProcessesChanged;

            ProcessEventWatcher? supersededWatcher = null;
            bool shouldKeep = false;
            lock (_watcherGate)
            {
                if (!IsDisposed && !_stopToken.IsCancellationRequested && _isEnabled())
                {
                    supersededWatcher = _processWatcher;
                    _processWatcher = newWatcher;
                    shouldKeep = true;
                }
            }

            DisposeWatcher(supersededWatcher);

            if (!shouldKeep)
            {
                DisposeWatcher(newWatcher);
                return;
            }

            newWatcher.Start(rules.Select(r => r.Executable).ToList());

            bool stillActive;
            lock (_watcherGate)
            {
                stillActive = ReferenceEquals(_processWatcher, newWatcher)
                    && !IsDisposed
                    && !_stopToken.IsCancellationRequested;
            }

            if (stillActive)
                OnWatchedProcessesChanged();
            else
                DisposeWatcher(newWatcher);
        }
        catch (Exception ex)
        {
            if (newWatcher != null)
            {
                lock (_watcherGate)
                {
                    if (ReferenceEquals(_processWatcher, newWatcher))
                        _processWatcher = null;
                }
                DisposeWatcher(newWatcher);
            }
            Logger.Warn("AppProfiles: watcher restart failed.", ex);
        }
    }

    public AppPreRuleSnapshot CapturePreRuleSnapshot() => new(
        Profile: _host.CurrentProfile,
        FanMode: _host.CurrentFanMode,
        WinKeyLocked: _host.WinKeyLocked,
        LcdOverdriveEnabled: _host.LcdOverdriveEnabled,
        CurrentDtsPreset: _host.CurrentDtsPreset,
        RefreshMode: _host.CurrentRefreshMode,
        RefreshHz: _host.CurrentRefreshHz,
        ActiveSceneId: string.IsNullOrWhiteSpace(_host.ActiveSceneId) ? null : _host.ActiveSceneId);

    public async Task RestorePreRuleSnapshotAsync(AppPreRuleSnapshot snap, bool restoreRefresh, bool restoreSmu)
    {
        await _host.SetPowerAndFanModeAsync(snap.Profile, snap.FanMode, showOsd: true, trigger: "app:restore").ConfigureAwait(false);

        if (restoreSmu && _host.IsAmdCpu)
            await _host.RestoreDefaultAmdSmuIfUnmanagedAsync(snap.Profile).ConfigureAwait(false);

        if (restoreRefresh)
        {
            if (snap.RefreshMode == RefreshMode.Fixed && snap.RefreshHz > 0)
                _host.SetRefreshFixed(snap.RefreshHz);
            else
                _host.RestoreRefreshRate(snap.RefreshMode, snap.RefreshHz);
        }

        if (_host.LcdOverdriveSupported && _host.LcdOverdriveEnabled != snap.LcdOverdriveEnabled)
            _host.SetLcdOverdrive(snap.LcdOverdriveEnabled);

        if (_host.DtsAvailable && !string.Equals(_host.CurrentDtsPreset, snap.CurrentDtsPreset, StringComparison.OrdinalIgnoreCase))
            await _host.SetDtsPresetAsync(snap.CurrentDtsPreset).ConfigureAwait(false);

        if (_host.WinKeyLocked != snap.WinKeyLocked)
            _host.SetWinKeyLock(snap.WinKeyLocked, showOsd: false);

        _host.RestoreActiveSceneId(snap.ActiveSceneId);
    }

    internal async Task EvaluateRunningProcessesAsync(
        IReadOnlySet<string> running,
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
            // Strict lock ordering: ALWAYS _appProfileGate -> _powerGate
            await _appProfileGate.WaitAsync(effectiveToken).ConfigureAwait(false);
            try
            {
                if (IsDisposed || _stopToken.IsCancellationRequested || cancellationToken.IsCancellationRequested || !_isEnabled())
                    return;

                await EvaluateCoreLockedAsync(running).ConfigureAwait(false);
            }
            finally
            {
                _appProfileGate.Release();
            }
        }
        finally
        {
            linkedCts?.Dispose();
        }
    }

    private void OnProcessChanged(string _, bool __, int ___) => OnWatchedProcessesChanged();

    private void OnWatchedProcessesChanged()
    {
        if (IsDisposed || _stopToken.IsCancellationRequested)
            return;

        _ = Task.Run(async () =>
        {
            // Strict lock ordering: ALWAYS _appProfileGate -> _powerGate
            try
            {
                await _appProfileGate.WaitAsync(_stopToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                if (IsDisposed || _stopToken.IsCancellationRequested || !_isEnabled())
                    return;

                ProcessEventWatcher? watcher;
                lock (_watcherGate)
                {
                    watcher = _processWatcher;
                }
                if (watcher == null)
                    return;

                var running = watcher.RunningNames();
                await EvaluateCoreLockedAsync(running).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Logger.Warn("AppProfiles: evaluation error.", ex);
            }
            finally
            {
                _appProfileGate.Release();
            }
        });
    }

    private async Task EvaluateCoreLockedAsync(IReadOnlySet<string> running)
    {
        var rules = _loadRules().Where(r => r.Enabled).ToList();
        var matched = rules.FirstOrDefault(r => running.Contains(r.MatchName));

        if (matched != null)
        {
            if (string.Equals(_activeAppRuleExe, matched.Executable, StringComparison.OrdinalIgnoreCase))
                return;

            if (_activeAppRuleExe == null)
            {
                _preAppSnapshot = CapturePreRuleSnapshot();
                _appRuleTouchedRefresh = false;
                _appRuleAppliedSmu = false;
            }

            Volatile.Write(ref _activeAppRuleExe, matched.Executable);
            _persistActiveRule(matched.DisplayName);
            Logger.Info($"AppProfiles: activating rule '{matched.DisplayName}' ({matched.Executable}).");

            var hasSmuPreset = !string.IsNullOrWhiteSpace(matched.AmdSmuPreset);

            if (!string.IsNullOrWhiteSpace(matched.SceneId))
            {
                var scene = _findScene(matched.SceneId);
                if (scene != null)
                    await _host.ApplySceneAsync(scene, suppressAmdSmuReapply: hasSmuPreset).ConfigureAwait(false);
            }
            else
            {
                await _host.SetPowerModeAsync(
                    matched.Profile,
                    showOsd: true,
                    trigger: $"app:{matched.MatchName}",
                    suppressAmdSmuReapply: hasSmuPreset).ConfigureAwait(false);
            }

            if (matched.RefreshHz > 0)
            {
                _appRuleTouchedRefresh = true;
                _host.ApplyTemporaryRefreshRate(matched.RefreshHz);
            }
            if (matched.LcdOverdrive.HasValue && _host.LcdOverdriveSupported)
                _host.SetLcdOverdrive(matched.LcdOverdrive.Value);
            if (matched.WinKeyLock)
                _host.SetWinKeyLock(true, showOsd: false);
            if (hasSmuPreset)
            {
                if (await _host.TryApplyAmdSmuPresetAsync(matched.AmdSmuPreset!, $"app:{matched.MatchName}").ConfigureAwait(false))
                    _appRuleAppliedSmu = true;
                else
                    await _host.ScheduleAmdSmuReapplyAsync($"app:{matched.MatchName}").ConfigureAwait(false);
            }

            _host.NotifyStateChanged();
        }
        else if (_activeAppRuleExe != null)
        {
            Logger.Info($"AppProfiles: restoring previous state after '{_activeAppRuleExe}' exited.");
            Volatile.Write(ref _activeAppRuleExe, null);
            _persistActiveRule(null);

            var snap = _preAppSnapshot;
            _preAppSnapshot = null;
            bool restoreRefresh = _appRuleTouchedRefresh;
            _appRuleTouchedRefresh = false;
            bool restoreSmu = _appRuleAppliedSmu;
            _appRuleAppliedSmu = false;

            if (snap != null)
                await RestorePreRuleSnapshotAsync(snap, restoreRefresh, restoreSmu).ConfigureAwait(false);

            _host.NotifyStateChanged();
        }
    }

    private void DisposeWatcher(ProcessEventWatcher? watcher)
    {
        if (watcher == null)
            return;

        watcher.ProcessChanged -= OnProcessChanged;
        watcher.Resynced -= OnWatchedProcessesChanged;
        try { watcher.Dispose(); } catch { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        UnhookEvents();

        ProcessEventWatcher? watcher;
        lock (_watcherGate)
        {
            watcher = _processWatcher;
            _processWatcher = null;
        }
        DisposeWatcher(watcher);
    }
}
