using System;
using System.Buffers.Binary;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using NHelper.Diagnostics;
using NHelper.Helpers;
using NHelper.Simulation;

namespace NHelper.Hooks;

internal enum AcerRawHidEventKind
{
    None = 0,
    NitroKey,
    ModeKey,
    BacklightBrightnessUp,
    BacklightBrightnessDown,
    BacklightAutoOffDisabled,
    BacklightAutoOffEnabled
}

/// <summary>
/// The laptop's Nitro (NitroSense) key, on both transports Acer uses for it:
///
/// <list type="bullet">
/// <item>as a keystroke - scan code <c>E0 75</c> with no virtual key - read with a low-level
/// keyboard hook, which is what earlier models send;</item>
/// <item>as a report on the Acer gaming HID collection (usage page <c>0x88</c>, usage 1) whose
/// bytes 1-2 are <c>81 FF</c>, read with raw input. Models that send the key this way never raise
/// a keystroke, so the hook alone never sees them.</item>
/// </list>
///
/// Both arrive while another app has focus: the hook is global, and the raw-input registration uses
/// <c>RIDEV_INPUTSINK</c>.
///
/// The power-mode key rides the same collection with bytes 1-2 <c>85 FF</c> (report id <c>04</c>,
/// measured on the AN16S-61 with every Acer service stopped). The firmware applies nothing itself
/// on that model, so the key is only useful where the mode is stepped in software.
/// </summary>
public partial class NitroKeyHook : IDisposable
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_KEYUP = 0x0101;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_SYSKEYUP = 0x0105;

    private const uint VkLWin = 0x5B;
    private const uint VkRWin = 0x5C;
    private const uint VkApps = 0x5D;

    private const int WM_INPUT = 0x00FF;
    private const uint RidInput = 0x10000003;
    internal const uint RimTypeKeyboard = 1;
    private const uint RimTypeHid = 2;
    internal const ushort RiKeyBreak = 0x0001;
    internal const ushort RiKeyE0 = 0x0002;
    internal const ushort LegacyBacklightUpMakeCode = 0x6F;
    internal const ushort LegacyBacklightDownMakeCode = 0x70;
    internal const ushort NitroKeyMakeCode = 0x75;
    private const uint WM_QUIT = 0x0012;
    private const uint PmNoRemove = 0x0000;
    private const uint RidevInputSink = 0x00000100;
    private const uint RidevRemove = 0x00000001;
    private const ushort GenericDesktopPage = 0x01;
    private const ushort GenericKeyboardUsage = 0x0006;
    private const ushort AcerGamingPage = 0x88;
    private const ushort AcerGamingUsage = 0x0001;

    /// <summary>The window handle Acer's HID reports are delivered to (HWND_MESSAGE).</summary>
    private static readonly IntPtr MessageOnlyParent = new(-3);

    internal const long HookDebounceMs = 300;

    private IntPtr _hookID;
    private readonly LowLevelKeyboardProc _proc;
    private readonly HidReportWindow? _window;
    private readonly bool _rawKeyboardRegistered;
    private readonly byte[] _rawInputBuffer = new byte[4096];
    private readonly KeyEventDebouncer _nitroKeyDebouncer;
    private readonly HashSet<uint> _suppressedWinKeys = new();
    private readonly HashSet<uint> _passedDownWinKeys = new();
    private Thread? _hookThread;
    private uint _hookThreadId;
    private ManualResetEventSlim? _hookReady;
    private int _disposedState;

    private bool IsDisposed => Volatile.Read(ref _disposedState) != 0;

    internal bool IsHookThreadAliveForTest => _hookThread?.IsAlive ?? false;
    internal uint HookThreadIdForTest => Volatile.Read(ref _hookThreadId);
    internal bool IsHookInstalledForTest => Volatile.Read(ref _hookID) != IntPtr.Zero;

    public event EventHandler? NitroKeyPressed;
    public event EventHandler? ModeKeyPressed;
    internal event Action<AcerRawHidEventKind>? BacklightHidEvent;

    /// <summary>
    /// When true, the low-level keyboard hook suppresses Left Win, Right Win, and Context Menu
    /// keys globally (gaming Win Key Lock without touching undocumented firmware bits).
    /// </summary>
    public volatile bool WinKeyLocked;

    /// <summary>
    /// When true, swallows the Nitro hardware scan code so Windows/OEM does not also react.
    /// </summary>
    public volatile bool SwallowNitroKey = true;

    internal static bool ShouldSuppressWinKey(bool locked, int message, uint vkCode) =>
        locked &&
        message is WM_KEYDOWN or WM_KEYUP or WM_SYSKEYDOWN or WM_SYSKEYUP &&
        vkCode is VkLWin or VkRWin or VkApps;

    /// <summary>
    /// Stateful Win-key suppression that pairs KEYUP with suppressed KEYDOWN so a Win key held
    /// before locking (including auto-repeat KEYDOWN events) never gets stuck down and a Win key
    /// held across unlock never opens Start.
    /// </summary>
    internal static bool ShouldSuppressWinKey(
        bool locked,
        int message,
        uint vkCode,
        HashSet<uint> suppressedDown,
        HashSet<uint>? passedDown = null)
    {
        if (vkCode is not (VkLWin or VkRWin or VkApps))
            return false;

        if (message is WM_KEYDOWN or WM_SYSKEYDOWN)
        {
            if (!locked)
            {
                // Clear any stale suppressed state (e.g. if WM_KEYUP was lost across UAC/Lock Screen)
                // so the matching WM_KEYUP for this new unlocked key-down is never swallowed.
                suppressedDown.Remove(vkCode);
                passedDown?.Add(vkCode);
                return false;
            }

            // If this key was already pressed BEFORE locking engaged, suppress auto-repeat without
            // adding to suppressedDown so the eventual WM_KEYUP still reaches Windows.
            if (passedDown is not null && passedDown.Contains(vkCode))
                return true;

            suppressedDown.Add(vkCode);
            return true;
        }

        if (message is WM_KEYUP or WM_SYSKEYUP)
        {
            passedDown?.Remove(vkCode);
            return suppressedDown.Remove(vkCode);
        }

        return false;
    }

    private static readonly FrozenSet<uint> NitroScanCodes = new[] { 117u, 175u, 236u }.ToFrozenSet();

    public NitroKeyHook()
        : this(installOsHooks: !SimulationRuntime.IsActive, clockMs: null)
    {
    }

    internal NitroKeyHook(bool installOsHooks, Func<long>? clockMs = null)
    {
        _nitroKeyDebouncer = new KeyEventDebouncer(HookDebounceMs, clockMs);
        _proc = HookCallback;

        if (!installOsHooks)
            return;

        StartHookThread();

        // Raw input needs a window to deliver to; a message-only one costs nothing and never shows.
        // Created on the caller's thread, which is where the messages are then pumped.
        try
        {
            _window = new HidReportWindow(this);
            var rawInputSize = (uint)Marshal.SizeOf<RawInputDevice>();

            var gamingDevices = new[]
            {
                new RawInputDevice
                {
                    UsagePage = AcerGamingPage,
                    Usage = AcerGamingUsage,
                    Flags = RidevInputSink,
                    Target = _window.Handle
                }
            };

            if (!RegisterRawInputDevices(gamingDevices, 1, rawInputSize))
                Logger.Warn($"Nitro key: the Acer HID collection could not be registered (error {Marshal.GetLastWin32Error()}).");

            var keyboardDevices = new[]
            {
                new RawInputDevice
                {
                    UsagePage = GenericDesktopPage,
                    Usage = GenericKeyboardUsage,
                    Flags = RidevInputSink,
                    Target = _window.Handle
                }
            };

            if (RegisterRawInputDevices(keyboardDevices, 1, rawInputSize))
                _rawKeyboardRegistered = true;
            else
                Logger.Warn($"Nitro key: raw keyboard input could not be registered (error {Marshal.GetLastWin32Error()}).");
        }
        catch (Exception ex)
        {
            Logger.Warn("Nitro key: raw-input registration failed.", ex);
        }
    }

    private void StartHookThread()
    {
        _hookReady = new ManualResetEventSlim(false);
        _hookThread = new Thread(HookThreadMain)
        {
            Name = "NHelper.NitroKeyHook",
            IsBackground = true
        };
        _hookThread.Start();
        try
        {
            _hookReady.Wait(TimeSpan.FromSeconds(2));
        }
        catch (ObjectDisposedException) { }
    }

    private void HookThreadMain()
    {
        try
        {
            // Force Win32 message queue creation before exposing _hookThreadId so
            // PostThreadMessage(..., WM_QUIT) from Dispose() cannot race queue setup.
            PeekMessage(out _, IntPtr.Zero, 0, 0, PmNoRemove);
            Volatile.Write(ref _hookThreadId, GetCurrentThreadId());

            try
            {
                if (!IsDisposed)
                {
                    IntPtr hookId = SetHook(_proc);
                    Interlocked.Exchange(ref _hookID, hookId);
                    if (hookId == IntPtr.Zero)
                        Logger.Warn($"Nitro key: SetWindowsHookEx failed (error {Marshal.GetLastWin32Error()}).");
                }
            }
            finally
            {
                try
                {
                    _hookReady?.Set();
                }
                catch (ObjectDisposedException) { }
            }

            if (Volatile.Read(ref _hookID) != IntPtr.Zero && !IsDisposed)
            {
                while (!IsDisposed && GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
                {
                    TranslateMessage(ref msg);
                    DispatchMessage(ref msg);
                }
            }
        }
        finally
        {
            var h = Interlocked.Exchange(ref _hookID, IntPtr.Zero);
            if (h != IntPtr.Zero)
                UnhookWindowsHookEx(h);

            Volatile.Write(ref _hookThreadId, 0);
            GC.KeepAlive(_proc);
        }
    }

    private static IntPtr SetHook(LowLevelKeyboardProc proc)
    {
        try
        {
            IntPtr hMod;
            using (var curProcess = Process.GetCurrentProcess())
            using (var curModule = curProcess.MainModule)
            {
                hMod = curModule?.ModuleName is { } moduleName
                    ? GetModuleHandle(moduleName)
                    : GetModuleHandle(null);
            }

            return SetWindowsHookEx(WH_KEYBOARD_LL, proc, hMod, 0);
        }
        catch (Exception ex)
        {
            Logger.Warn("Nitro key: hook installation failed.", ex);
            return IntPtr.Zero;
        }
    }

    internal bool HandleLowLevelNitroScanCode(int msg, uint scanCode, bool dispatchAsync = false)
    {
        if (!NitroScanCodes.Contains(scanCode))
            return false;

        if (msg is WM_KEYDOWN or WM_SYSKEYDOWN && _nitroKeyDebouncer.TryAcquire())
        {
            if (dispatchAsync)
            {
                // Dispatch asynchronously so WH_KEYBOARD_LL always returns in microseconds
                // and Windows never silently detaches the low-level keyboard hook.
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    Logger.Info($"Nitro key: pressed (scanCode={scanCode}).");
                    Raise();
                });
            }
            else
            {
                Logger.Info($"Nitro key: pressed (scanCode={scanCode}).");
                Raise();
            }
        }

        return SwallowNitroKey;
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var msg = wParam.ToInt32();
            if (msg is WM_KEYDOWN or WM_KEYUP or WM_SYSKEYDOWN or WM_SYSKEYUP)
            {
                var kbd = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);

                if (ShouldSuppressWinKey(WinKeyLocked, msg, kbd.vkCode, _suppressedWinKeys, _passedDownWinKeys))
                    return (IntPtr)1;

                if (HandleLowLevelNitroScanCode(msg, kbd.scanCode, dispatchAsync: true))
                    return (IntPtr)1;
            }
        }

        return CallNextHookEx(Volatile.Read(ref _hookID), nCode, wParam, lParam);
    }

    /// <summary>
    /// Decodes a single HID report from Acer's gaming collection (<c>UsagePage 0x88</c>).
    /// Recognizes Nitro (<c>[*, 0x81, 0xFF]</c>), Mode (<c>[0x04, 0x85, 0xFF]</c>), and keyboard
    /// backlight Fn events (<c>0x7C 0xFF</c>, <c>0x7D 0xFF</c>, <c>0x89 0xFF</c>, <c>0x8A 0xFF</c>)
    /// without false positives across event kinds.
    /// </summary>
    internal static AcerRawHidEventKind ParseAcerGamingHidReport(ReadOnlySpan<byte> report)
    {
        if (report.Length < 2)
            return AcerRawHidEventKind.None;

        if (report.Length >= 3)
        {
            var b0 = report[0];
            var b1 = report[1];
            var b2 = report[2];

            if (b1 == 0x81 && b2 == 0xFF)
                return AcerRawHidEventKind.NitroKey;

            if (b0 == 0x04 && b1 == 0x85 && b2 == 0xFF)
                return AcerRawHidEventKind.ModeKey;

            if (b2 == 0xFF)
                return ParseBacklightCode(b1);

            return AcerRawHidEventKind.None;
        }

        // Exact 2-byte report without leading report ID byte
        return report[1] == 0xFF ? ParseBacklightCode(report[0]) : AcerRawHidEventKind.None;
    }

    private static AcerRawHidEventKind ParseBacklightCode(byte code) => code switch
    {
        0x7C => AcerRawHidEventKind.BacklightBrightnessUp,
        0x7D => AcerRawHidEventKind.BacklightBrightnessDown,
        0x89 => AcerRawHidEventKind.BacklightAutoOffDisabled,
        0x8A => AcerRawHidEventKind.BacklightAutoOffEnabled,
        _ => AcerRawHidEventKind.None
    };

    /// <summary>
    /// Decodes legacy NitroSense 3.1 keyboard backlight Fn raw-input scan codes
    /// (<c>E0 6F</c> = Brightness Up, <c>E0 70</c> = Brightness Down). Requires <c>RI_KEY_E0</c>
    /// key-down (<c>(flags &amp; RI_KEY_BREAK) == 0</c>) and leaves <c>0x75</c> (Nitro key) untouched.
    /// </summary>
    internal static AcerRawHidEventKind ParseLegacyBacklightKeyboardInput(ushort makeCode, ushort flags)
    {
        if ((flags & RiKeyE0) == 0 || (flags & RiKeyBreak) != 0)
            return AcerRawHidEventKind.None;

        return makeCode switch
        {
            LegacyBacklightUpMakeCode => AcerRawHidEventKind.BacklightBrightnessUp,
            LegacyBacklightDownMakeCode => AcerRawHidEventKind.BacklightBrightnessDown,
            _ => AcerRawHidEventKind.None
        };
    }

    /// <summary>
    /// Decodes raw-input keyboard scan codes requiring <c>RI_KEY_E0</c> key-down
    /// (<c>(flags &amp; RI_KEY_BREAK) == 0</c>), recognizing the Nitro hardware key
    /// (<c>E0 75</c>, <c>175</c>, <c>236</c>) and delegating legacy backlight keys to
    /// <see cref="ParseLegacyBacklightKeyboardInput"/>.
    /// </summary>
    internal static AcerRawHidEventKind ParseRawKeyboardInput(ushort makeCode, ushort flags)
    {
        if ((flags & RiKeyE0) == 0 || (flags & RiKeyBreak) != 0)
            return AcerRawHidEventKind.None;

        if (NitroScanCodes.Contains(makeCode))
            return AcerRawHidEventKind.NitroKey;

        return ParseLegacyBacklightKeyboardInput(makeCode, flags);
    }

    /// <summary>
    /// Parses a complete <c>RAWINPUT</c> buffer (<c>RAWINPUTHEADER</c> followed by <c>RAWKEYBOARD</c>)
    /// for Nitro key (<c>E0 75</c>) and legacy NitroSense 3.1 Fn backlight keys (<c>E0 6F</c> / <c>E0 70</c>).
    /// </summary>
    internal static AcerRawHidEventKind ParseRawKeyboardBuffer(ReadOnlySpan<byte> buffer, uint headerSize) =>
        ParseRawKeyboardBuffer(buffer, headerSize, out _);

    internal static AcerRawHidEventKind ParseRawKeyboardBuffer(
        ReadOnlySpan<byte> buffer,
        uint headerSize,
        out ushort makeCode)
    {
        makeCode = 0;
        const ulong RawKeyboardMinSize = 4; // MakeCode (u16) + Flags (u16)
        ulong bufferLength = (ulong)buffer.Length;
        if (headerSize < 4 || bufferLength < 4)
            return AcerRawHidEventKind.None;

        if (BinaryPrimitives.ReadUInt32LittleEndian(buffer) != RimTypeKeyboard)
            return AcerRawHidEventKind.None;

        ulong kbdOffset = headerSize;
        if (bufferLength < kbdOffset || bufferLength - kbdOffset < RawKeyboardMinSize)
            return AcerRawHidEventKind.None;

        makeCode = BinaryPrimitives.ReadUInt16LittleEndian(buffer.Slice((int)kbdOffset, 2));
        ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(buffer.Slice((int)kbdOffset + 2, 2));
        return ParseRawKeyboardInput(makeCode, flags);
    }

    internal delegate void RawHidReportVisitor(ReadOnlySpan<byte> report);

    /// <summary>
    /// Parses a complete <c>RAWINPUT</c> buffer (<c>RAWINPUTHEADER</c> followed by <c>RAWHID</c>)
    /// using unsigned 64-bit bounds arithmetic so malformed or huge <c>dwSizeHid</c>, <c>dwCount</c>,
    /// or <c>headerSize</c> values cannot overflow signed <c>int</c> indexing.
    /// </summary>
    internal static void EnumerateRawHidReports(
        ReadOnlySpan<byte> buffer,
        uint headerSize,
        RawHidReportVisitor onReport)
    {
        ArgumentNullException.ThrowIfNull(onReport);

        // RAWHID is two DWORDs (dwSizeHid, dwCount), then bRawData.
        const ulong DataOffset = 8;
        ulong bufferLength = (ulong)buffer.Length;
        if (headerSize < 4 || bufferLength < 4)
            return;

        if (BinaryPrimitives.ReadUInt32LittleEndian(buffer) != RimTypeHid)
            return;

        ulong reportOffset = (ulong)headerSize + DataOffset;
        if (bufferLength < reportOffset || bufferLength - reportOffset < 2UL)
            return;

        uint dwSizeHid = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice((int)headerSize, 4));
        uint dwCount = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice((int)headerSize + 4, 4));

        if (dwSizeHid >= 2 && dwCount >= 1)
        {
            ulong sizeHid = dwSizeHid;
            ulong available = bufferLength - reportOffset;
            if (sizeHid > available)
                return;

            for (ulong i = 0; i < dwCount; i++)
            {
                ulong byteOffset = i * sizeHid;
                if (byteOffset > available - sizeHid)
                    break;

                ulong offset = reportOffset + byteOffset;
                if (offset > bufferLength || sizeHid > bufferLength - offset)
                    break;

                onReport(buffer.Slice((int)offset, (int)sizeHid));
            }
        }
        else
        {
            onReport(buffer.Slice((int)reportOffset, (int)(bufferLength - reportOffset)));
        }
    }

    /// <summary>
    /// A raw-input buffer is the header followed by either RAWHID (UsagePage 0x88) or RAWKEYBOARD (legacy Fn E0 6F/70).
    /// </summary>
    private void OnRawInput(IntPtr handle)
    {
        var headerSize = (uint)Marshal.SizeOf<RawInputHeader>();
        uint size = 0;
        if (GetRawInputData(handle, RidInput, null, ref size, headerSize) != 0 || size == 0 || size > (uint)_rawInputBuffer.Length)
            return;

        if (GetRawInputData(handle, RidInput, _rawInputBuffer, ref size, headerSize) != size || size > (uint)_rawInputBuffer.Length)
            return;

        var span = _rawInputBuffer.AsSpan(0, (int)size);
        if (span.Length < 4)
            return;

        uint dwType = BinaryPrimitives.ReadUInt32LittleEndian(span);
        if (dwType == RimTypeHid)
        {
            EnumerateRawHidReports(span, headerSize, DispatchGamingHidReport);
        }
        else if (dwType == RimTypeKeyboard)
        {
            DispatchRawKeyboardBuffer(span, headerSize);
        }
    }

    internal void DispatchRawKeyboardBuffer(ReadOnlySpan<byte> span, uint headerSize)
    {
        var kind = ParseRawKeyboardBuffer(span, headerSize, out ushort makeCode);
        switch (kind)
        {
            case AcerRawHidEventKind.NitroKey:
                if (_nitroKeyDebouncer.TryAcquire())
                {
                    Logger.Info($"Nitro key: pressed (raw keyboard scanCode={makeCode}).");
                    Raise();
                }
                break;

            case AcerRawHidEventKind.BacklightBrightnessUp:
            case AcerRawHidEventKind.BacklightBrightnessDown:
                Logger.Info($"Backlight raw keyboard: observed {kind}.");
                try { BacklightHidEvent?.Invoke(kind); }
                catch (Exception ex) { Logger.Warn("Backlight raw keyboard: handler failed.", ex); }
                break;
        }
    }

    private void DispatchGamingHidReport(ReadOnlySpan<byte> report)
    {
        var kind = ParseAcerGamingHidReport(report);
        switch (kind)
        {
            case AcerRawHidEventKind.NitroKey:
                if (_nitroKeyDebouncer.TryAcquire())
                {
                    Logger.Info("Nitro key: pressed (Acer HID report).");
                    Raise();
                }
                break;

            case AcerRawHidEventKind.ModeKey:
                Logger.Info("Mode key: pressed (Acer HID report).");
                try { ModeKeyPressed?.Invoke(this, EventArgs.Empty); }
                catch (Exception ex) { Logger.Warn("Mode key: handler failed.", ex); }
                break;

            case AcerRawHidEventKind.BacklightBrightnessUp:
            case AcerRawHidEventKind.BacklightBrightnessDown:
            case AcerRawHidEventKind.BacklightAutoOffDisabled:
            case AcerRawHidEventKind.BacklightAutoOffEnabled:
                Logger.Info($"Backlight HID: observed {kind}.");
                try { BacklightHidEvent?.Invoke(kind); }
                catch (Exception ex) { Logger.Warn("Backlight HID: handler failed.", ex); }
                break;
        }
    }

    private void Raise()
    {
        if (IsDisposed) return;
        try { NitroKeyPressed?.Invoke(this, EventArgs.Empty); }
        catch (Exception ex) { Logger.Warn("Nitro key: handler failed.", ex); }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposedState, 1) != 0)
            return;

        if (_window != null)
        {
            try
            {
                var rawInputSize = (uint)Marshal.SizeOf<RawInputDevice>();
                var gamingRemove = new[]
                {
                    new RawInputDevice { UsagePage = AcerGamingPage, Usage = AcerGamingUsage, Flags = RidevRemove }
                };
                RegisterRawInputDevices(gamingRemove, 1, rawInputSize);

                if (_rawKeyboardRegistered)
                {
                    var keyboardRemove = new[]
                    {
                        new RawInputDevice { UsagePage = GenericDesktopPage, Usage = GenericKeyboardUsage, Flags = RidevRemove }
                    };
                    RegisterRawInputDevices(keyboardRemove, 1, rawInputSize);
                }

                _window.DestroyHandle();
            }
            catch (Exception ex)
            {
                Logger.Warn("Nitro key: raw-input cleanup failed.", ex);
            }
        }

        var hookThread = _hookThread;
        if (hookThread != null)
        {
            try
            {
                _hookReady?.Wait(TimeSpan.FromMilliseconds(500));
            }
            catch (ObjectDisposedException) { }

            uint tid = Volatile.Read(ref _hookThreadId);
            if (tid != 0)
                PostThreadMessage(tid, WM_QUIT, IntPtr.Zero, IntPtr.Zero);

            bool joined = Thread.CurrentThread == hookThread || hookThread.Join(TimeSpan.FromSeconds(2));
            if (!joined)
            {
                Logger.Warn("Nitro key: hook thread did not exit within timeout; best-effort unhooking.");
                var h = Interlocked.Exchange(ref _hookID, IntPtr.Zero);
                if (h != IntPtr.Zero)
                    UnhookWindowsHookEx(h);
            }
            else
            {
                _hookReady?.Dispose();
            }
        }
        else
        {
            _hookReady?.Dispose();
        }
    }

    /// <summary>A message-only window whose only job is to receive WM_INPUT.</summary>
    private sealed class HidReportWindow : NativeWindow
    {
        private readonly NitroKeyHook _owner;

        public HidReportWindow(NitroKeyHook owner)
        {
            _owner = owner;
            CreateHandle(new CreateParams { Parent = MessageOnlyParent });
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_INPUT) _owner.OnRawInput(m.LParam);
            base.WndProc(ref m);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT { public uint vkCode; public uint scanCode; public uint flags; public uint time; public IntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawInputDevice
    {
        public ushort UsagePage;
        public ushort Usage;
        public uint Flags;
        public IntPtr Target;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawInputHeader
    {
        public uint Type;
        public uint Size;
        public IntPtr Device;
        public IntPtr WParam;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public POINT pt;
    }

    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern bool PeekMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage(ref MSG lpMsg);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostThreadMessage(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterRawInputDevices(
        RawInputDevice[] devices, uint count, uint size);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetRawInputData(
        IntPtr rawInput, uint command, byte[]? data, ref uint size, uint headerSize);
}
