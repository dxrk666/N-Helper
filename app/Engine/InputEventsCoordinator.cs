using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;
using NHelper.Diagnostics;
using NHelper.Helpers;
using NHelper.Hooks;
using NHelper.Localization;
using NHelper.Managers;
using NHelper.Managers.Acer;

namespace NHelper.Engine;

public enum OsdBadgeKind
{
    Default = 0,
    MicOn = 1,
    MicOff = 2,
    TouchpadOn = 3,
    TouchpadOff = 4
}

internal interface IInputEventsHost
{
    bool IsPreviewMode { get; }
    bool OverlayEnabled { get; }
    bool WinKeyLocked { get; }
    bool OsdToastsEnabled { get; }
    bool FnOsdEnabled { get; }

    Task CyclePowerModeAsync();
    void SetOverlayEnabled(bool enabled);
    void SetWinKeyLock(bool locked, bool showOsd);
    void RequestToggleMainPopup();
    void RequestToggleMainPopup(string source) => RequestToggleMainPopup();
    void RequestStatusOsd(string title, string? subtitle);
    void RequestStatusOsd(string title, string? subtitle, OsdBadgeKind badge);
    void HandleSystemResume();
    void HandlePowerSourceChanged(bool acOnline);
    void HandleDynamicPowerLimitChanged(string source);
    void HandleBatteryCalibrationEvent(byte behavior);
    void HandleBacklightHardwareEvent(string source);
    void HandleBacklightHotkeyEvent(byte levelByte) { }
    void HandleExternalPowerSchemeChanged(string source) { }
    void HandleHardwareWinLockSyncRequested(string source) { }
}

internal sealed class InputEventsCoordinator : IDisposable
{
    internal const long NitroKeyDebounceMs = 350;
    internal const long ModeKeyDebounceMs = 400;
    internal const long FnOsdDebounceMs = 180;
    internal const string TouchpadDeviceKey = "touchpad";
    private const uint DeviceNotifyCallback = 2;
    private const uint PbtPowerSettingChange = 0x8013;
    private static readonly Guid GuidActivePowerScheme = new("31f9f286-5084-42fe-b720-2b0264993763");
    private static readonly Guid GuidPowerSchemePersonality = new("245d8541-3943-4422-b025-13a784f679b7");

    private readonly IInputEventsHost _host;
    private readonly CancellationToken _stopToken;
    private readonly KeyEventDebouncer _nitroKeyDebouncer;
    private readonly KeyEventDebouncer _modeKeyDebouncer;
    private readonly FnToggleStateTracker _micOsdTracker;
    private readonly FnToggleStateTracker _touchpadOsdTracker;
    private readonly Func<string> _getNitroKeyAction;

    private NitroKeyHook? _nitroHook;
    private GlobalHotkeyManager? _hotkeyManager;
    private MicrophoneWatcher? _micWatcher;
    private TouchpadWatcher? _touchpadWatcher;
    private readonly object _powerSchemeNotifyGate = new();
    private DeviceNotifyCallbackRoutine? _powerSettingCallback;
    private IntPtr _activeSchemeNotifyHandle;
    private IntPtr _personalityNotifyHandle;
    private volatile bool _lastAcOnline = true;
    private int _started;
    private int _unhooked;
    private int _disposed;

    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public InputEventsCoordinator(
        IInputEventsHost host,
        CancellationToken stopToken,
        Func<long>? clockMs = null,
        Func<string>? getNitroKeyAction = null)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _stopToken = stopToken;
        _nitroKeyDebouncer = new KeyEventDebouncer(NitroKeyDebounceMs, clockMs);
        _modeKeyDebouncer = new KeyEventDebouncer(ModeKeyDebounceMs, clockMs);
        _micOsdTracker = new FnToggleStateTracker(FnOsdDebounceMs, clockMs);
        _touchpadOsdTracker = new FnToggleStateTracker(FnOsdDebounceMs, clockMs);
        _getNitroKeyAction = getNitroKeyAction ?? (() => SettingsManager.Get(NHelperEngine.NitroKeyActionKey, "open"));
    }

    public void Start(bool initialAcOnline, bool initialWinKeyLocked)
    {
        if (_host.IsPreviewMode || IsDisposed || _stopToken.IsCancellationRequested || Interlocked.Exchange(ref _started, 1) != 0)
            return;

        _lastAcOnline = initialAcOnline;

        // Install hardware key hook (Nitro key + HID Mode key + WinKeyLock)
        try
        {
            _nitroHook = new NitroKeyHook();
            _nitroHook.NitroKeyPressed += OnNitroKeyPressed;
            _nitroHook.ModeKeyPressed += OnHidModeKeyPressed;
            _nitroHook.BacklightHidEvent += OnBacklightHidEvent;
            _nitroHook.WinKeyLocked = initialWinKeyLocked;
            _nitroHook.SwallowNitroKey = ShouldSwallowNitroKey();
        }
        catch (Exception ex)
        {
            Logger.Warn("Engine: NitroKeyHook initialization failed.", ex);
        }

        byte? touchpadHotkey = null;
        byte? backlightHotkey = null;
        try
        {
            var caps = AcerCapabilitiesProvider.Current;
            touchpadHotkey = caps.Smbios.TouchpadHotkey;
            backlightHotkey = caps.Smbios.BacklightHotkey
                ?? (byte?)AcerKeyboardBacklightService.ReadRegistryBacklightHotkey(AcerKeyboardBacklightService.AcerAgentServiceRegPath)
                ?? (byte?)AcerKeyboardBacklightService.ReadRegistryBacklightHotkey(AcerKeyboardBacklightService.NitroSense3RegPath);
        }
        catch (Exception ex)
        {
            Logger.Warn("Engine: could not resolve SMBIOS/registry hotkeys.", ex);
        }

        // Seed touchpad baseline from authoritative EC firmware (APGeAction) when available,
        // falling back to Windows Precision TouchPad registry state before watchers start.
        bool? firmwareTouchpadInitial = TouchpadWatcher.ReadFirmwareEnabled(touchpadHotkey, AcerWmiManager.Transport);
        bool? registryTouchpadInitial = null;
        try
        {
            _touchpadWatcher = new TouchpadWatcher();
            registryTouchpadInitial = _touchpadWatcher.InitialState;
            if (!_touchpadWatcher.IsSupported)
            {
                _touchpadWatcher.Dispose();
                _touchpadWatcher = null;
            }
        }
        catch (Exception ex)
        {
            Logger.Warn("Engine: TouchpadWatcher initialization failed.", ex);
            _touchpadWatcher = null;
        }

        _touchpadOsdTracker.ResetBaseline(TouchpadDeviceKey, firmwareTouchpadInitial ?? registryTouchpadInitial);

        // Watch Acer WMI APGeEvent for the physical Mode key, Fn+Touchpad, Fn+Backlight, AC status (8), Battery Boost (9), and Battery Calibration (0x0B)
        try
        {
            FirmwareEvents.ModeKeyPressed += OnFirmwareModeKeyPressed;
            FirmwareEvents.TouchpadToggled += HandleFirmwareTouchpadToggled;
            FirmwareEvents.BacklightHotkeyChanged += OnFirmwareBacklightHotkeyChanged;
            FirmwareEvents.AdapterStatusChanged += OnFirmwareAdapterStatusChanged;
            FirmwareEvents.BatteryBoostChanged += OnFirmwareBatteryBoostChanged;
            FirmwareEvents.BatteryCalibrationChanged += OnFirmwareBatteryCalibrationChanged;
            FirmwareEvents.Start(touchpadHotkey, backlightHotkey);
        }
        catch (Exception ex)
        {
            Logger.Warn("Engine: FirmwareEvents initialization failed.", ex);
        }

        // On legacy WindowsPowerPlan models, register for OS power scheme / personality changes
        // so external plan switches (Windows Settings / NitroSense 3.1) sync read-only to the UI.
        TryRegisterPowerSchemeNotifications();

        // Install global Win32 hotkeys
        try
        {
            _hotkeyManager = new GlobalHotkeyManager();
            _hotkeyManager.HotkeyPressed += OnGlobalHotkeyPressed;
            RegisterHotkeys();
        }
        catch (Exception ex)
        {
            Logger.Warn("Engine: GlobalHotkeyManager initialization failed.", ex);
        }

        // Listen for AC/Battery transitions and hotkey changes
        SystemEvents.PowerModeChanged += OnSystemPowerModeChanged;
        AppEvents.HotkeysChanged += RegisterHotkeys;

        // Start push-based microphone pin guard & built-in Fn mute OSD watcher
        try
        {
            MicrophoneManager.MigrateLegacyPin();
            _micWatcher = new MicrophoneWatcher();
            _micWatcher.Changed += EnforceMicPins;
            _micWatcher.DefaultDeviceBaselineChanged += HandleMicBaseline;
            _micWatcher.MuteNotification += HandleMicMuteNotification;
            _micWatcher.Sync();
            EnforceMicPins();
        }
        catch (Exception ex)
        {
            Logger.Warn("Engine: MicrophoneWatcher initialization failed.", ex);
        }

        // Start event-driven Windows Precision TouchPad Fn OSD watcher
        if (_touchpadWatcher != null)
        {
            try
            {
                _touchpadWatcher.BaselineReset += HandleTouchpadBaseline;
                _touchpadWatcher.StateChanged += HandleTouchpadStateChanged;
                _touchpadWatcher.Start();
            }
            catch (Exception ex)
            {
                Logger.Warn("Engine: TouchpadWatcher start failed.", ex);
                DisposeTouchpadWatcher();
            }
        }
    }

    public void SyncAcOnline(bool acOnline)
    {
        _lastAcOnline = acOnline;
    }

    public void SetWinKeyLocked(bool locked)
    {
        if (_nitroHook != null)
            _nitroHook.WinKeyLocked = locked;
    }

    public void RefreshNitroKeyInterception()
    {
        if (_nitroHook != null)
            _nitroHook.SwallowNitroKey = ShouldSwallowNitroKey();
    }

    private static bool ShouldSwallowNitroKey() =>
        !string.Equals(SettingsManager.Get(NHelperEngine.NitroKeyActionKey, "open"), "off", StringComparison.OrdinalIgnoreCase);

    public void RegisterHotkeys()
    {
        if (_hotkeyManager == null) return;
        int[] ids =
        {
            NHelperEngine.HotkeyIdDashboard,
            NHelperEngine.HotkeyIdOverlay,
            NHelperEngine.HotkeyIdMuteMic,
            NHelperEngine.HotkeyIdWinLock,
            NHelperEngine.HotkeyIdCycleMode,
            NHelperEngine.HotkeyIdNvidiaApp,
        };
        _hotkeyManager.UnregisterAll(ids);

        TryReg(NHelperEngine.HotkeyIdDashboard, "Hotkey_Dashboard");
        TryReg(NHelperEngine.HotkeyIdOverlay, "Hotkey_Overlay");
        TryReg(NHelperEngine.HotkeyIdMuteMic, "Hotkey_MuteMic");
        TryReg(NHelperEngine.HotkeyIdWinLock, "Hotkey_WinLock");
        TryReg(NHelperEngine.HotkeyIdCycleMode, "Hotkey_CycleMode");
        TryReg(NHelperEngine.HotkeyIdNvidiaApp, "Hotkey_NvidiaApp");
    }

    private void TryReg(int id, string regKey)
    {
        var val = SettingsManager.Get(regKey, "");
        if (HotkeyBinding.TryParse(val, out var mod, out var vk))
            _hotkeyManager?.Register(id, mod, vk);
    }

    public void EnforceMicPins()
    {
        if (_host.IsPreviewMode) return;
        try
        {
            var pins = MicrophoneManager.Pins;
            if (pins.Count == 0) return;

            var devices = MicrophoneManager.Enumerate();
            foreach (var pin in pins)
            {
                var dev = devices.FirstOrDefault(d => string.Equals(d.Id, pin.Id, StringComparison.OrdinalIgnoreCase));
                if (dev != null && Math.Abs(dev.Level - pin.Level) > MicrophoneManager.KeepTolerance)
                {
                    MicrophoneManager.SetLevel(dev.Id, pin.Level);
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Warn("Microphone: EnforceMicPins failed.", ex);
        }
    }

    public void RefreshMicWatcher()
    {
        if (_host.IsPreviewMode) return;
        try
        {
            _micWatcher?.Sync();
            EnforceMicPins();
        }
        catch { }
    }

    private void OnSystemPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        bool acOnline = e.Mode == PowerModes.StatusChange &&
            SystemInformation.PowerStatus.PowerLineStatus == PowerLineStatus.Online;
        HandleSystemPowerModeChange(e.Mode, acOnline);
    }

    internal void HandleSystemPowerModeChange(PowerModes mode, bool acOnline)
    {
        if (IsDisposed || _stopToken.IsCancellationRequested) return;

        if (mode == PowerModes.Resume)
        {
            _host.HandleSystemResume();
            return;
        }

        if (mode != PowerModes.StatusChange) return;
        if (acOnline == _lastAcOnline)
        {
            // Switching between USB-C PD and barrel AC keeps PowerLineStatus == Online, and
            // charging across the Battery Boost threshold on AC also fires StatusChange.
            // Refresh dynamic power limits without re-firing Auto-Switch scenes.
            if (acOnline)
                _host.HandleDynamicPowerLimitChanged("power-status-change");
            _host.HandleExternalPowerSchemeChanged("power-status-change");
            return;
        }

        _lastAcOnline = acOnline;
        _host.HandlePowerSourceChanged(acOnline);
    }

    private void OnFirmwareBacklightHotkeyChanged(byte levelByte) =>
        HandleFirmwareBacklightHotkeyChanged(levelByte);

    internal void HandleFirmwareBacklightHotkeyChanged(byte levelByte)
    {
        if (IsDisposed || _stopToken.IsCancellationRequested)
            return;

        _host.HandleBacklightHotkeyEvent(levelByte);
        _host.HandleHardwareWinLockSyncRequested($"wmi-backlight-hotkey:0x{levelByte:X2}");
    }

    private void OnFirmwareAdapterStatusChanged(byte status) =>
        HandleFirmwareDynamicPowerEvent($"wmi-ac-status:0x{status:X2}");

    private void OnFirmwareBatteryBoostChanged(byte status) =>
        HandleFirmwareDynamicPowerEvent($"wmi-battery-boost:0x{status:X2}");

    private void OnFirmwareBatteryCalibrationChanged(byte behavior) =>
        HandleFirmwareBatteryCalibrationEvent(behavior);

    internal void HandleFirmwareBatteryCalibrationEvent(byte behavior)
    {
        if (IsDisposed || _stopToken.IsCancellationRequested)
            return;

        _host.HandleBatteryCalibrationEvent(behavior);
    }

    internal void HandleFirmwareDynamicPowerEvent(string source)
    {
        if (IsDisposed || _stopToken.IsCancellationRequested)
            return;

        _host.HandleDynamicPowerLimitChanged(source);
    }

    private void OnNitroKeyPressed(object? sender, EventArgs e) => HandleNitroKeyPress();

    internal bool HandleNitroKeyPress()
    {
        if (IsDisposed || _stopToken.IsCancellationRequested)
            return false;

        if (!_nitroKeyDebouncer.TryAcquire())
            return false;

        var action = (_getNitroKeyAction() ?? "open").Trim().ToLowerInvariant();
        if (action == "off")
            return false;

        Logger.Info($"Nitro key: executing action '{action}'.");
        if (action == "cycle")
        {
            _ = _host.CyclePowerModeAsync();
            return true;
        }

        _host.RequestToggleMainPopup("nitro-key");
        return true;
    }

    private void OnHidModeKeyPressed(object? sender, EventArgs e) => HandlePhysicalModeKey("hid");

    private void OnBacklightHidEvent(AcerRawHidEventKind kind) => HandleBacklightHidEvent(kind);

    internal void HandleBacklightHidEvent(AcerRawHidEventKind kind)
    {
        if (IsDisposed || _stopToken.IsCancellationRequested)
            return;

        if (kind is not (AcerRawHidEventKind.BacklightBrightnessUp
            or AcerRawHidEventKind.BacklightBrightnessDown
            or AcerRawHidEventKind.BacklightAutoOffDisabled
            or AcerRawHidEventKind.BacklightAutoOffEnabled))
        {
            return;
        }

        _host.HandleBacklightHardwareEvent(kind.ToString());
        _host.HandleHardwareWinLockSyncRequested($"hid-backlight:{kind}");
    }

    private void OnFirmwareModeKeyPressed() => HandlePhysicalModeKey("wmi");

    private void HandlePhysicalModeKey(string source)
    {
        if (IsDisposed || _stopToken.IsCancellationRequested)
            return;

        if (!_modeKeyDebouncer.TryAcquire())
            return;

        Logger.Info($"Mode key: stepping power mode (source={source}).");
        _ = _host.CyclePowerModeAsync();
        _host.HandleHardwareWinLockSyncRequested($"mode-key:{source}");
    }

    internal void HandleMicBaseline(string? deviceId, bool? muted)
    {
        if (IsDisposed || _stopToken.IsCancellationRequested)
            return;

        _micOsdTracker.ResetBaseline(deviceId, muted);
    }

    internal void HandleMicMuteNotification(string deviceId, bool muted, bool isSelfContext)
    {
        if (IsDisposed || _stopToken.IsCancellationRequested)
            return;

        if (string.IsNullOrWhiteSpace(deviceId))
            return;

        if (isSelfContext)
        {
            _micOsdTracker.SyncStateSilently(muted, deviceId);
            return;
        }

        if (!_host.OsdToastsEnabled || !_host.FnOsdEnabled)
        {
            _micOsdTracker.SyncStateSilently(muted, deviceId);
            return;
        }

        if (!_micOsdTracker.TryProcessTransition(muted, deviceId))
            return;

        EmitMicOsd(muted);
    }

    internal void HandleTouchpadBaseline(bool? initialState)
    {
        if (IsDisposed || _stopToken.IsCancellationRequested)
            return;

        _touchpadOsdTracker.ResetBaseline(TouchpadDeviceKey, initialState);
    }

    internal void HandleTouchpadStateChanged(bool enabled)
    {
        if (IsDisposed || _stopToken.IsCancellationRequested)
            return;

        if (!_host.OsdToastsEnabled || !_host.FnOsdEnabled)
        {
            _touchpadOsdTracker.SyncStateSilently(enabled, TouchpadDeviceKey);
            return;
        }

        if (!_touchpadOsdTracker.TryProcessTransition(enabled, TouchpadDeviceKey))
            return;

        EmitTouchpadOsd(enabled);
    }

    internal void HandleFirmwareTouchpadToggled(bool enabled)
    {
        if (IsDisposed || _stopToken.IsCancellationRequested)
            return;

        _host.HandleHardwareWinLockSyncRequested("wmi-touchpad");

        if (!_host.OsdToastsEnabled || !_host.FnOsdEnabled)
        {
            _touchpadOsdTracker.SyncStateSilently(enabled, TouchpadDeviceKey);
            return;
        }

        if (!_touchpadOsdTracker.TryProcessTransition(enabled, TouchpadDeviceKey, emitIfUnseeded: true))
            return;

        EmitTouchpadOsd(enabled);
    }

    private void EmitTouchpadOsd(bool enabled)
    {
        _host.RequestStatusOsd(
            Loc.Get("NH_OsdTouchpadTitle"),
            enabled ? Loc.Get("NH_OsdTouchpadOn") : Loc.Get("NH_OsdTouchpadOff"),
            enabled ? OsdBadgeKind.TouchpadOn : OsdBadgeKind.TouchpadOff);
    }

    private void EmitMicOsd(bool muted)
    {
        _host.RequestStatusOsd(
            Loc.Get("NH_OsdMicTitle"),
            muted ? Loc.Get("NH_OsdMicOff") : Loc.Get("NH_OsdMicOn"),
            muted ? OsdBadgeKind.MicOff : OsdBadgeKind.MicOn);
    }

    private void OnGlobalHotkeyPressed(int id)
    {
        switch (id)
        {
            case NHelperEngine.HotkeyIdDashboard:
                _host.RequestToggleMainPopup("hotkey");
                break;
            case NHelperEngine.HotkeyIdOverlay:
                _host.SetOverlayEnabled(!_host.OverlayEnabled);
                break;
            case NHelperEngine.HotkeyIdMuteMic:
                _ = Task.Run(() =>
                {
                    try
                    {
                        var mics = MicrophoneManager.Enumerate();
                        if (mics.Count == 0) return;

                        bool muteTarget = mics.Any(m => !m.Muted);
                        _micOsdTracker.SyncStateSilently(muteTarget);

                        bool anySucceeded = false;
                        foreach (var m in mics)
                        {
                            if (MicrophoneManager.SetMute(m.Id, muteTarget, MicrophoneManager.InternalMuteEventContext))
                                anySucceeded = true;
                        }

                        if (!anySucceeded)
                        {
                            var fallback = MicrophoneManager.ReadDefaultCaptureState();
                            _micOsdTracker.ResetBaseline(fallback?.Id, fallback?.Muted);
                            return;
                        }

                        if (_host.OsdToastsEnabled)
                            EmitMicOsd(muteTarget);
                    }
                    catch (Exception ex)
                    {
                        Logger.Warn("Microphone: hotkey mute toggle failed.", ex);
                    }
                });
                break;
            case NHelperEngine.HotkeyIdWinLock:
                _ = Task.Run(() =>
                {
                    try
                    {
                        if (IsDisposed || _stopToken.IsCancellationRequested)
                            return;
                        _host.SetWinKeyLock(!_host.WinKeyLocked, showOsd: true);
                        _host.HandleHardwareWinLockSyncRequested("hotkey:winlock");
                    }
                    catch (Exception ex)
                    {
                        Logger.Warn("WinLock: hotkey toggle failed.", ex);
                    }
                });
                break;
            case NHelperEngine.HotkeyIdCycleMode:
                _ = _host.CyclePowerModeAsync();
                break;
            case NHelperEngine.HotkeyIdNvidiaApp:
                NvidiaTools.Open();
                break;
        }
    }

    public void UnhookEvents()
    {
        if (Volatile.Read(ref _started) == 0 || Interlocked.Exchange(ref _unhooked, 1) != 0)
            return;

        FirmwareEvents.ModeKeyPressed -= OnFirmwareModeKeyPressed;
        FirmwareEvents.TouchpadToggled -= HandleFirmwareTouchpadToggled;
        FirmwareEvents.BacklightHotkeyChanged -= OnFirmwareBacklightHotkeyChanged;
        FirmwareEvents.AdapterStatusChanged -= OnFirmwareAdapterStatusChanged;
        FirmwareEvents.BatteryBoostChanged -= OnFirmwareBatteryBoostChanged;
        FirmwareEvents.BatteryCalibrationChanged -= OnFirmwareBatteryCalibrationChanged;
        FirmwareEvents.Stop();
        UnregisterPowerSchemeNotifications();
        SystemEvents.PowerModeChanged -= OnSystemPowerModeChanged;
        AppEvents.HotkeysChanged -= RegisterHotkeys;
        DisposeTouchpadWatcher();
    }

    private void TryRegisterPowerSchemeNotifications()
    {
        try
        {
            if (AcerCapabilitiesProvider.Current.PowerModeChannel != PowerModeChannel.WindowsPowerPlan)
                return;

            DeviceNotifyCallbackRoutine callback;
            lock (_powerSchemeNotifyGate)
            {
                if (IsDisposed || Volatile.Read(ref _unhooked) != 0)
                    return;

                callback = OnPowerSettingNotification;
                _powerSettingCallback = callback;
            }

            var recipient = new DeviceNotifySubscribeParameters
            {
                Callback = callback,
                Context = IntPtr.Zero
            };

            var activeGuid = GuidActivePowerScheme;
            uint err1 = PowerSettingRegisterNotification(ref activeGuid, DeviceNotifyCallback, ref recipient, out var handle1);
            if (err1 == 0)
            {
                bool abort;
                lock (_powerSchemeNotifyGate)
                {
                    abort = IsDisposed || Volatile.Read(ref _unhooked) != 0;
                    if (!abort)
                        _activeSchemeNotifyHandle = handle1;
                }

                if (abort)
                {
                    PowerSettingUnregisterNotification(handle1);
                    ClearPowerSettingCallbackIfIdle();
                    return;
                }
            }
            else
            {
                Logger.Warn($"Power scheme notification: PowerSettingRegisterNotification(GUID_ACTIVE_POWERSCHEME) failed (error {err1} / 0x{err1:X8}).");
            }

            lock (_powerSchemeNotifyGate)
            {
                if (IsDisposed || Volatile.Read(ref _unhooked) != 0)
                    return;
            }

            var personalityGuid = GuidPowerSchemePersonality;
            uint err2 = PowerSettingRegisterNotification(ref personalityGuid, DeviceNotifyCallback, ref recipient, out var handle2);
            if (err2 == 0)
            {
                bool abort;
                lock (_powerSchemeNotifyGate)
                {
                    abort = IsDisposed || Volatile.Read(ref _unhooked) != 0;
                    if (!abort)
                        _personalityNotifyHandle = handle2;
                }

                if (abort)
                {
                    PowerSettingUnregisterNotification(handle2);
                    ClearPowerSettingCallbackIfIdle();
                    return;
                }
            }
            else
            {
                Logger.Warn($"Power scheme notification: PowerSettingRegisterNotification(GUID_POWERSCHEME_PERSONALITY) failed (error {err2} / 0x{err2:X8}).");
            }

            ClearPowerSettingCallbackIfIdle();
        }
        catch (Exception ex)
        {
            Logger.Warn("Power scheme notification: registration failed; relying on SystemEvents.PowerModeChanged.", ex);
        }
    }

    private uint OnPowerSettingNotification(IntPtr context, uint type, IntPtr setting)
    {
        if (type == PbtPowerSettingChange && !IsDisposed && !_stopToken.IsCancellationRequested)
        {
            try
            {
                _host.HandleExternalPowerSchemeChanged("power-setting-notification");
            }
            catch (Exception ex)
            {
                Logger.Warn("Power scheme notification: handler failed.", ex);
            }
        }

        return 0;
    }

    private void ClearPowerSettingCallbackIfIdle()
    {
        lock (_powerSchemeNotifyGate)
        {
            if (_activeSchemeNotifyHandle == IntPtr.Zero && _personalityNotifyHandle == IntPtr.Zero)
                _powerSettingCallback = null;
        }
    }

    private void UnregisterPowerSchemeNotifications()
    {
        IntPtr h1;
        IntPtr h2;
        lock (_powerSchemeNotifyGate)
        {
            h1 = _activeSchemeNotifyHandle;
            h2 = _personalityNotifyHandle;
            _activeSchemeNotifyHandle = IntPtr.Zero;
            _personalityNotifyHandle = IntPtr.Zero;
        }

        if (h1 != IntPtr.Zero)
        {
            try
            {
                uint err = PowerSettingUnregisterNotification(h1);
                if (err != 0)
                    Logger.Warn($"Power scheme notification: unregister active scheme failed (error {err} / 0x{err:X8}).");
            }
            catch { }
        }

        if (h2 != IntPtr.Zero)
        {
            try
            {
                uint err = PowerSettingUnregisterNotification(h2);
                if (err != 0)
                    Logger.Warn($"Power scheme notification: unregister personality failed (error {err} / 0x{err:X8}).");
            }
            catch { }
        }

        ClearPowerSettingCallbackIfIdle();
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint DeviceNotifyCallbackRoutine(IntPtr context, uint type, IntPtr setting);

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceNotifySubscribeParameters
    {
        public DeviceNotifyCallbackRoutine Callback;
        public IntPtr Context;
    }

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerSettingRegisterNotification(
        ref Guid settingGuid,
        uint flags,
        ref DeviceNotifySubscribeParameters recipient,
        out IntPtr registrationHandle);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerSettingUnregisterNotification(IntPtr registrationHandle);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        UnhookEvents();
        DisposeTouchpadWatcher();

        if (_micWatcher != null)
        {
            _micWatcher.Changed -= EnforceMicPins;
            _micWatcher.DefaultDeviceBaselineChanged -= HandleMicBaseline;
            _micWatcher.MuteNotification -= HandleMicMuteNotification;
            try { _micWatcher.Dispose(); } catch { }
            _micWatcher = null;
        }

        if (_hotkeyManager != null)
        {
            _hotkeyManager.HotkeyPressed -= OnGlobalHotkeyPressed;
            try { _hotkeyManager.Dispose(); } catch { }
            _hotkeyManager = null;
        }

        if (_nitroHook != null)
        {
            _nitroHook.NitroKeyPressed -= OnNitroKeyPressed;
            _nitroHook.ModeKeyPressed -= OnHidModeKeyPressed;
            _nitroHook.BacklightHidEvent -= OnBacklightHidEvent;
            try { _nitroHook.Dispose(); } catch { }
            _nitroHook = null;
        }
    }

    private void DisposeTouchpadWatcher()
    {
        var watcher = Interlocked.Exchange(ref _touchpadWatcher, null);
        if (watcher != null)
        {
            watcher.BaselineReset -= HandleTouchpadBaseline;
            watcher.StateChanged -= HandleTouchpadStateChanged;
            try { watcher.Dispose(); } catch { }
        }
    }
}
