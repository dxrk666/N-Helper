using System;
using System.Management;
using System.Threading;
using System.Threading.Tasks;
using NHelper.Diagnostics;

namespace NHelper.Managers;

/// <summary>
/// Acer's firmware events, which carry the Mode (power-mode) key and Fn hotkey notifications such as
/// the hardware touchpad toggle on models whose firmware reports them over WMI.
///
/// The class is <c>APGeEvent</c> in root\WMI, and each event's <c>EventDetail</c> starts with the
/// kind and its value. Kind 7 with value 4 or 5 is the Mode key - the AN515 family sends
/// <c>07 04 01</c> - and switching the mode is left to software, which is why the key does nothing
/// on such a machine with no Acer app running. Kind 1 with the SMBIOS type <c>0xAA</c> touchpad
/// hotkey function byte (e.g. <c>0x83</c> on Nitro ANV16-41) reports the new touchpad enabled state
/// in the following little-endian 16-bit word. The AN16S-61 does not raise the Mode-key event at
/// all: its key arrives as a raw HID report (<c>04 85 FF</c> on the Acer gaming collection), which
/// <see cref="NHelper.Hooks.NitroKeyHook"/> carries, so this watcher stays idle rather than
/// reporting a press that did not happen.
///
/// WMI ends the subscription when its service restarts, so it is re-established.
/// </summary>
internal static class FirmwareEvents
{
    private const string Namespace = @"\\.\root\WMI";
    private const string EventClass = "APGeEvent";
    internal const byte HotKeyEventKind = 1;
    internal const byte ModeKeyKind = 7;
    internal const byte AdapterStatusKind = 8;
    internal const byte BatteryBoostKind = 9;
    internal const byte BatteryCalibrationKind = 0x0B;
    private static readonly TimeSpan RestartDelay = TimeSpan.FromSeconds(5);

    private static readonly object Gate = new();
    private static ManagementEventWatcher? _watcher;
    private static bool _stopping;
    private static int _touchpadHotkey = -1;
    private static int _backlightHotkey = -1;

    /// <summary>Raised on a worker thread for each Mode-key press.</summary>
    public static event Action? ModeKeyPressed;

    /// <summary>Raised on a worker thread when the firmware reports a hardware Fn+Touchpad toggle.</summary>
    public static event Action<bool>? TouchpadToggled;

    /// <summary>Raised on a worker thread when the firmware reports a hardware Fn backlight hotkey event (<c>APGeEvent</c> kind 1 with <c>BK_Hotkey_Number</c>).</summary>
    public static event Action<byte>? BacklightHotkeyChanged;

    /// <summary>Raised on a worker thread when the firmware reports an AC/adapter status change (<c>APGeEvent</c> kind 8).</summary>
    public static event Action<byte>? AdapterStatusChanged;

    /// <summary>Raised on a worker thread when the firmware reports a Battery Boost status change (<c>APGeEvent</c> kind 9).</summary>
    public static event Action<byte>? BatteryBoostChanged;

    /// <summary>Raised on a worker thread when the firmware reports a Battery Calibration status change (<c>APGeEvent</c> kind 0x0B; 0 = completed, 1 = stopped/aborted).</summary>
    public static event Action<byte>? BatteryCalibrationChanged;

    private static byte? CurrentTouchpadHotkey
    {
        get
        {
            int raw = Volatile.Read(ref _touchpadHotkey);
            return raw is >= 0 and <= byte.MaxValue ? (byte)raw : null;
        }
    }

    private static byte? CurrentBacklightHotkey
    {
        get
        {
            int raw = Volatile.Read(ref _backlightHotkey);
            return raw is > 0 and <= byte.MaxValue ? (byte)raw : null;
        }
    }

    internal static void ConfigureTouchpadHotkey(byte? hotkey) =>
        Volatile.Write(ref _touchpadHotkey, hotkey.HasValue ? hotkey.Value : -1);

    internal static void ConfigureBacklightHotkey(byte? hotkey) =>
        Volatile.Write(ref _backlightHotkey, hotkey is > 0 ? hotkey.Value : -1);

    /// <summary>Starts watching; false when this model has no event class. Safe to call twice.</summary>
    public static bool Start(byte? touchpadHotkey = null, byte? backlightHotkey = null)
    {
        lock (Gate)
        {
            if (touchpadHotkey.HasValue)
            {
                Volatile.Write(ref _touchpadHotkey, touchpadHotkey.Value);
            }
            else if (Volatile.Read(ref _touchpadHotkey) < 0)
            {
                try
                {
                    if (AcerCapabilitiesProvider.Current.Smbios.TouchpadHotkey is byte detected)
                        Volatile.Write(ref _touchpadHotkey, detected);
                }
                catch
                {
                    // Capability probe failed; keep touchpad hotkey unset (-1).
                }
            }

            if (backlightHotkey is > 0)
            {
                Volatile.Write(ref _backlightHotkey, backlightHotkey.Value);
            }
            else if (Volatile.Read(ref _backlightHotkey) <= 0)
            {
                try
                {
                    var detectedBk = AcerCapabilitiesProvider.Current.Smbios.BacklightHotkey
                        ?? (byte?)Acer.AcerKeyboardBacklightService.ReadRegistryBacklightHotkey(
                            Acer.AcerKeyboardBacklightService.AcerAgentServiceRegPath)
                        ?? (byte?)Acer.AcerKeyboardBacklightService.ReadRegistryBacklightHotkey(
                            Acer.AcerKeyboardBacklightService.NitroSense3RegPath);
                    if (detectedBk is > 0)
                        Volatile.Write(ref _backlightHotkey, detectedBk.Value);
                }
                catch
                {
                    // Capability/registry probe failed; keep backlight hotkey unset (-1).
                }
            }

            if (_watcher != null) return true;

            var watcher = new ManagementEventWatcher(
                new ManagementScope(Namespace),
                new WqlEventQuery($"SELECT * FROM {EventClass}"));

            watcher.EventArrived += OnEventArrived;
            watcher.Stopped += OnStopped;

            try
            {
                watcher.Start();
            }
            catch (Exception ex)
            {
                // A diagnostic watcher must never take the tray down: a model without the class,
                // or a WMI that refuses the subscription, simply leaves the key unread.
                watcher.Dispose();
                Logger.Info($"Firmware events: not watched ({ex.GetType().Name}), so the mode key cannot be read here.");
                return false;
            }

            _watcher = watcher;
            _stopping = false;
            var activeTouchpadHotkey = CurrentTouchpadHotkey;
            var activeBacklightHotkey = CurrentBacklightHotkey;
            var hotkeyInfo = (activeTouchpadHotkey, activeBacklightHotkey) switch
            {
                (byte tp, byte bk) => $" (touchpad=0x{tp:X2}, backlight=0x{bk:X2})",
                (byte tp, null) => $" (touchpad=0x{tp:X2})",
                (null, byte bk) => $" (backlight=0x{bk:X2})",
                _ => string.Empty
            };
            Logger.Info($"Firmware events: watching APGeEvent{hotkeyInfo}.");
            return true;
        }
    }

    public static void Stop()
    {
        ManagementEventWatcher? watcher;
        lock (Gate)
        {
            _stopping = true;
            watcher = _watcher;
            _watcher = null;
        }

        if (watcher is null) return;
        watcher.EventArrived -= OnEventArrived;
        watcher.Stopped -= OnStopped;
        try
        {
            watcher.Stop();
        }
        catch (ManagementException)
        {
            // Already gone.
        }

        watcher.Dispose();
    }

    private static void OnEventArrived(object sender, EventArrivedEventArgs e)
    {
        try
        {
            var detail = e.NewEvent?["EventDetail"] as byte[];
            DispatchEventDetail(
                detail,
                CurrentTouchpadHotkey,
                () => ModeKeyPressed?.Invoke(),
                enabled => TouchpadToggled?.Invoke(enabled),
                status => AdapterStatusChanged?.Invoke(status),
                status => BatteryBoostChanged?.Invoke(status),
                behavior => BatteryCalibrationChanged?.Invoke(behavior),
                CurrentBacklightHotkey,
                levelByte => BacklightHotkeyChanged?.Invoke(levelByte));
        }
        catch (Exception ex)
        {
            Logger.Warn("Firmware event: failed to process APGeEvent payload.", ex);
        }
        finally
        {
            // Release the event's COM object now instead of leaving it to the finalizer.
            try { e.NewEvent?.Dispose(); } catch { }
        }
    }

    internal enum FirmwareEventKind
    {
        None = 0,
        ModeKey = 1,
        Touchpad = 2,
        AdapterStatus = 3,
        BatteryBoost = 4,
        BatteryCalibration = 5,
        BacklightHotkey = 6
    }

    internal static FirmwareEventKind DispatchEventDetail(
        byte[]? detail,
        byte? touchpadHotkey,
        Action? onModeKey,
        Action<bool>? onTouchpad,
        Action<byte>? onAdapterStatus,
        Action<byte>? onBatteryBoost,
        Action<byte>? onBatteryCalibration = null,
        byte? backlightHotkey = null,
        Action<byte>? onBacklightHotkey = null)
    {
        if (IsModeKey(detail))
        {
            Logger.Info("Firmware event: mode key pressed.");
            try
            {
                onModeKey?.Invoke();
            }
            catch (Exception ex)
            {
                Logger.Warn("Firmware event: ModeKeyPressed handler failed.", ex);
            }
            return FirmwareEventKind.ModeKey;
        }

        if (TryParseAdapterStatusEvent(detail, out byte adapterStatus))
        {
            Logger.Info($"Firmware event: adapter status changed (payload=0x{adapterStatus:X2}).");
            try
            {
                onAdapterStatus?.Invoke(adapterStatus);
            }
            catch (Exception ex)
            {
                Logger.Warn("Firmware event: AdapterStatusChanged handler failed.", ex);
            }
            return FirmwareEventKind.AdapterStatus;
        }

        if (TryParseBatteryBoostEvent(detail, out byte boostStatus))
        {
            Logger.Info($"Firmware event: battery boost status changed (payload=0x{boostStatus:X2}).");
            try
            {
                onBatteryBoost?.Invoke(boostStatus);
            }
            catch (Exception ex)
            {
                Logger.Warn("Firmware event: BatteryBoostChanged handler failed.", ex);
            }
            return FirmwareEventKind.BatteryBoost;
        }

        if (TryParseBatteryCalibrationEvent(detail, out byte calibrationBehavior))
        {
            Logger.Info($"Firmware event: battery calibration changed (behavior=0x{calibrationBehavior:X2}).");
            try
            {
                onBatteryCalibration?.Invoke(calibrationBehavior);
            }
            catch (Exception ex)
            {
                Logger.Warn("Firmware event: BatteryCalibrationChanged handler failed.", ex);
            }
            return FirmwareEventKind.BatteryCalibration;
        }

        if (TryParseTouchpadEvent(detail, touchpadHotkey, out bool enabled))
        {
            Logger.Info($"Firmware event: touchpad {(enabled ? "enabled" : "disabled")}.");
            try
            {
                onTouchpad?.Invoke(enabled);
            }
            catch (Exception ex)
            {
                Logger.Warn("Firmware event: TouchpadToggled handler failed.", ex);
            }
            return FirmwareEventKind.Touchpad;
        }

        if (TryParseBacklightHotkeyEvent(detail, backlightHotkey, out byte levelByte))
        {
            Logger.Info($"Firmware event: backlight hotkey changed (level=0x{levelByte:X2}).");
            try
            {
                onBacklightHotkey?.Invoke(levelByte);
            }
            catch (Exception ex)
            {
                Logger.Warn("Firmware event: BacklightHotkeyChanged handler failed.", ex);
            }
            return FirmwareEventKind.BacklightHotkey;
        }

        return FirmwareEventKind.None;
    }

    /// <summary>Kind 7 with value 4 or 5 is the Mode key; anything else is another event.</summary>
    internal static bool IsModeKey(byte[]? detail) =>
        detail is { Length: >= 2 } && detail[0] == ModeKeyKind && detail[1] is 4 or 5;

    /// <summary>Kind 8 is an AC/adapter status notification (<c>WmiEvent::AC_Status</c>).</summary>
    internal static bool TryParseAdapterStatusEvent(byte[]? detail, out byte status)
    {
        status = 0;
        if (detail is not { Length: >= 1 } || detail[0] != AdapterStatusKind)
            return false;

        status = detail.Length > 1 ? detail[1] : (byte)0;
        return true;
    }

    /// <summary>Kind 9 is a Battery Boost status notification (<c>WmiEvent::Battery_Boost</c>).</summary>
    internal static bool TryParseBatteryBoostEvent(byte[]? detail, out byte status)
    {
        status = 0;
        if (detail is not { Length: >= 1 } || detail[0] != BatteryBoostKind)
            return false;

        status = detail.Length > 1 ? detail[1] : (byte)0;
        return true;
    }

    /// <summary>
    /// Kind 0x0B is a Battery Calibration notification (<c>EventDetail[1]</c>: 0 = completed, 1 = stopped/aborted).
    /// </summary>
    internal static bool TryParseBatteryCalibrationEvent(byte[]? detail, out byte behavior)
    {
        behavior = 0;
        if (detail is not { Length: >= 2 } || detail[0] != BatteryCalibrationKind)
            return false;

        behavior = detail[1];
        return true;
    }

    /// <summary>
    /// Kind 1 (hotkey event) with <c>detail[1] == touchpadHotkey</c> carries the new touchpad state
    /// in the little-endian 16-bit payload at bytes 2..3 (or byte 2 for 3-byte payloads):
    /// 0 = disabled, non-zero = enabled.
    /// </summary>
    internal static bool TryParseTouchpadEvent(byte[]? detail, byte? touchpadHotkey, out bool enabled)
    {
        enabled = false;
        if (touchpadHotkey is not byte fn || detail is not { Length: >= 3 })
            return false;
        if (detail[0] != HotKeyEventKind || detail[1] != fn)
            return false;

        ushort state = detail.Length >= 4
            ? (ushort)(detail[2] | (detail[3] << 8))
            : detail[2];
        enabled = state != 0;
        return true;
    }

    /// <summary>
    /// Kind 1 (hotkey event) with <c>detail[1] == backlightHotkey</c> carries the backlight level/state
    /// byte in <c>detail[2]</c>.
    /// </summary>
    internal static bool TryParseBacklightHotkeyEvent(byte[]? detail, byte? backlightHotkey, out byte levelByte)
    {
        levelByte = 0;
        if (backlightHotkey is not byte fn || fn == 0 || detail is not { Length: >= 3 })
            return false;
        if (detail[0] != HotKeyEventKind || detail[1] != fn)
            return false;

        levelByte = detail[2];
        return true;
    }

    private static void OnStopped(object sender, StoppedEventArgs e)
    {
        lock (Gate)
        {
            if (_stopping) return;
            _watcher = null;
        }

        _ = Task.Delay(RestartDelay).ContinueWith(_ =>
        {
            if (!_stopping) Start(CurrentTouchpadHotkey, CurrentBacklightHotkey);
        }, TaskScheduler.Default);
    }
}
