using System;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using NHelper.Diagnostics;
using NHelper.Managers.Acer;

namespace NHelper.Managers;

/// <summary>
/// Event-driven watcher for the Windows Precision TouchPad enabled/disabled toggle
/// (<c>HKCU\Software\Microsoft\Windows\CurrentVersion\PrecisionTouchPad\Status\Enabled</c>)
/// using Win32 <c>RegNotifyChangeKeyValue</c> with zero polling.
/// </summary>
internal sealed class TouchpadWatcher : IDisposable
{
    internal const string PrecisionTouchPadKeyPath = @"Software\Microsoft\Windows\CurrentVersion\PrecisionTouchPad";
    internal const string StatusSubKeyName = "Status";
    internal const string StatusFullKeyPath = @"Software\Microsoft\Windows\CurrentVersion\PrecisionTouchPad\Status";
    internal const string EnabledValueName = "Enabled";

    private const uint RegNotifyChangeName = 0x00000001u;
    private const uint RegNotifyChangeLastSet = 0x00000004u;
    internal const uint NotifyFilter = RegNotifyChangeName | RegNotifyChangeLastSet;

    [DllImport("advapi32.dll", SetLastError = false)]
    private static extern int RegNotifyChangeKeyValue(
        SafeRegistryHandle hKey,
        [MarshalAs(UnmanagedType.Bool)] bool bWatchSubtree,
        uint dwNotifyFilter,
        SafeWaitHandle hEvent,
        [MarshalAs(UnmanagedType.Bool)] bool fAsynchronous);

    private readonly object _lifecycleGate = new();
    private readonly string _statusSubKeyName;
    private RegistryKey? _watchKey;
    private ManualResetEvent? _stopEvent;
    private ManualResetEvent? _changeEvent;
    private Thread? _thread;
    private bool _started;
    private int _disposed;

    public TouchpadWatcher()
        : this(Registry.CurrentUser, PrecisionTouchPadKeyPath, StatusSubKeyName)
    {
    }

    internal TouchpadWatcher(RegistryKey rootKey, string watchKeyPath, string statusSubKeyName = StatusSubKeyName)
    {
        ArgumentNullException.ThrowIfNull(rootKey);
        _statusSubKeyName = statusSubKeyName ?? "";

        try
        {
            _watchKey = rootKey.OpenSubKey(watchKeyPath, writable: false);
        }
        catch (Exception ex)
        {
            Logger.Warn($"TouchpadWatcher: could not open registry key '{watchKeyPath}'.", ex);
            _watchKey = null;
        }

        if (_watchKey is null)
        {
            Logger.Info($"TouchpadWatcher: registry key '{watchKeyPath}' not found; touchpad Fn OSD disabled.");
            IsSupported = false;
            InitialState = null;
            return;
        }

        IsSupported = true;
        InitialState = ReadTouchpadEnabled(_watchKey, _statusSubKeyName);
        _stopEvent = new ManualResetEvent(false);
        _changeEvent = new ManualResetEvent(false);
    }

    /// <summary>True when the PrecisionTouchPad registry subtree exists and can be watched.</summary>
    public bool IsSupported { get; }

    /// <summary>Touchpad enabled state captured before starting the watch loop, or null if absent/invalid.</summary>
    public bool? InitialState { get; }

    /// <summary>Raised when <c>Status\Enabled</c> changes to a new boolean value after startup.</summary>
    public event Action<bool>? StateChanged;

    /// <summary>Raised when <c>Status\Enabled</c> disappears or becomes unreadable so callers can reset baseline.</summary>
    public event Action<bool?>? BaselineReset;

    /// <summary>
    /// Parses a raw registry value for <c>Enabled</c> (<c>REG_DWORD</c>): non-zero =&gt; true, 0 =&gt; false,
    /// missing or non-int =&gt; null.
    /// </summary>
    internal static bool? ParseEnabledValue(object? raw) => raw is int dword ? dword != 0 : null;

    /// <summary>
    /// Safely reads the touchpad enabled flag from <paramref name="rootKey"/> / <paramref name="subKeyPath"/>.
    /// Returns <see langword="null"/> if the key, subkey, or value is missing or not a <c>REG_DWORD</c>.
    /// </summary>
    internal static bool? ReadTouchpadEnabled(RegistryKey? rootKey, string? subKeyPath = StatusFullKeyPath)
    {
        if (rootKey is null)
            return null;

        try
        {
            if (string.IsNullOrEmpty(subKeyPath))
                return ParseEnabledValue(rootKey.GetValue(EnabledValueName));

            using var subKey = rootKey.OpenSubKey(subKeyPath, writable: false);
            if (subKey is null)
                return null;

            return ParseEnabledValue(subKey.GetValue(EnabledValueName));
        }
        catch (Exception ex)
        {
            Logger.Warn($"TouchpadWatcher: failed to read '{subKeyPath}\\{EnabledValueName}'.", ex);
            return null;
        }
    }

    /// <summary>
    /// Reads the initial hardware touchpad enabled state via Acer <c>APGeAction.GetFunction</c>
    /// using the SMBIOS type <c>0xAA</c> touchpad hotkey function ID.
    /// Returns <see langword="null"/> when unsupported, unavailable, or if the WMI query fails.
    /// </summary>
    internal static bool? ReadFirmwareEnabled(byte? touchpadHotkey, IAcerWmiTransport? transport)
    {
        if (touchpadHotkey is not byte fn || transport is null)
            return null;

        try
        {
            return transport.TryReadActionFunction(AcerWmiProtocol.DeviceStateQuery(fn), out ulong raw)
                ? AcerWmiProtocol.DeviceStateEnabled(raw)
                : null;
        }
        catch (Exception ex)
        {
            Logger.Warn($"TouchpadWatcher: APGeAction touchpad status read failed for 0x{fn:X2}.", ex);
            return null;
        }
    }

    /// <summary>Starts the background event-driven registry watcher thread if supported.</summary>
    public void Start()
    {
        lock (_lifecycleGate)
        {
            if (!IsSupported || Volatile.Read(ref _disposed) != 0 || _started)
                return;

            _started = true;
            _thread = new Thread(WatchLoop)
            {
                IsBackground = true,
                Name = "NHelper.TouchpadWatcher"
            };
            _thread.Start();
        }
    }

    private void WatchLoop()
    {
        var watchKey = _watchKey;
        var stopEvent = _stopEvent;
        var changeEvent = _changeEvent;
        if (watchKey is null || stopEvent is null || changeEvent is null)
            return;

        WaitHandle[] waitHandles = [stopEvent, changeEvent];
        bool? lastState = InitialState;

        try
        {
            while (Volatile.Read(ref _disposed) == 0)
            {
                changeEvent.Reset();

                int rc = RegNotifyChangeKeyValue(
                    watchKey.Handle,
                    bWatchSubtree: true,
                    NotifyFilter,
                    changeEvent.SafeWaitHandle,
                    fAsynchronous: true);

                if (rc != 0)
                {
                    if (Volatile.Read(ref _disposed) == 0)
                        Logger.Warn($"TouchpadWatcher: RegNotifyChangeKeyValue failed (win32={rc}).");
                    return;
                }

                // Arm-before-read ensures changes arriving between wake and re-arm are never missed.
                bool? current = ReadTouchpadEnabled(watchKey, _statusSubKeyName);
                if (current != lastState)
                {
                    lastState = current;
                    if (current.HasValue)
                        RaiseStateChanged(current.Value);
                    else
                        RaiseBaselineReset(null);
                }

                int signaled = WaitHandle.WaitAny(waitHandles);
                if (signaled == 0) // stopEvent
                    return;
            }
        }
        catch (ObjectDisposedException)
        {
            // Expected if disposed concurrently.
        }
        catch (Exception ex)
        {
            if (Volatile.Read(ref _disposed) == 0)
                Logger.Warn("TouchpadWatcher: watch loop terminated unexpectedly.", ex);
        }
    }

    private void RaiseStateChanged(bool enabled)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        try
        {
            StateChanged?.Invoke(enabled);
        }
        catch (Exception ex)
        {
            Logger.Warn("TouchpadWatcher: state change handler failed.", ex);
        }
    }

    private void RaiseBaselineReset(bool? state)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        try
        {
            BaselineReset?.Invoke(state);
        }
        catch (Exception ex)
        {
            Logger.Warn("TouchpadWatcher: baseline reset handler failed.", ex);
        }
    }

    public void Dispose()
    {
        Thread? thread;
        ManualResetEvent? stopEvent;

        lock (_lifecycleGate)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            thread = _thread;
            stopEvent = _stopEvent;
        }

        if (stopEvent is not null)
        {
            try { stopEvent.Set(); }
            catch (ObjectDisposedException) { }
        }

        bool exited = true;
        if (thread is not null && thread.IsAlive && thread != Thread.CurrentThread)
            exited = thread.Join(500);

        if (exited)
        {
            DisposeHandles();
        }
        else
        {
            Logger.Warn("TouchpadWatcher: background thread did not exit within 500ms during Dispose.");
        }
    }

    private void DisposeHandles()
    {
        try { _watchKey?.Dispose(); } catch { }
        _watchKey = null;

        try { _changeEvent?.Dispose(); } catch { }
        _changeEvent = null;

        try { _stopEvent?.Dispose(); } catch { }
        _stopEvent = null;
    }
}
