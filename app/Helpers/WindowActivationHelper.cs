using System;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using NHelper.Managers;

namespace NHelper.Helpers;

internal interface IWindowActivationNative
{
    IntPtr GetForegroundWindow();
    uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
    uint GetCurrentThreadId();
    bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);
    bool IsIconic(IntPtr hWnd);
    bool ShowWindow(IntPtr hWnd, int nCmdShow);
    bool BringWindowToTop(IntPtr hWnd);
    bool SetForegroundWindow(IntPtr hWnd);
    uint SendNeutralInput();
}

internal interface IActivatableWindow
{
    bool IsDisposed { get; }
    bool Visible { get; }
    IntPtr EnsureHandle();
    void Show();
}

/// <summary>
/// Reliably brings an N-Helper window to the foreground when activated from global hooks
/// (such as the NitroSense hardware key) without triggering Windows Foreground Lock window
/// flashing or leaving the window permanently TopMost.
/// </summary>
internal static class WindowActivationHelper
{
    internal const int SwRestore = 9;
    internal const uint InputKeyboard = 1;
    internal const uint KeyEventFKeyUp = 0x0002;
    // Officially unassigned virtual-key code (WinUser.h): never triggers Alt menus,
    // never types characters, and has no game or desktop binding on key-up.
    internal const ushort NeutralVirtualKey = 0xE8;

    private static readonly IWindowActivationNative DefaultNative = new Win32WindowActivationNative();

    /// <summary>
    /// Returns false while Anti-Cheat Pause is active (Vanguard, FACEIT, EAC, BattlEye, or manual
    /// pause) so N-Helper never synthesizes Win32 <c>SendInput</c> events during protected games.
    /// </summary>
    internal static bool ShouldAllowSendInputFallback() => !PawnIo.IsAntiCheatPaused;

    /// <summary>
    /// Ensures the form handle exists, then brings the form to the foreground via legal
    /// AttachThreadInput (always detached in finally) with an optional neutral SendInput fallback
    /// (automatically disabled while Anti-Cheat Pause is active).
    /// Never modifies <see cref="Form.TopMost"/>.
    /// </summary>
    public static bool BringToForeground(Form? form) =>
        BringToForeground(form, allowSendInputFallback: ShouldAllowSendInputFallback());

    public static bool BringToForeground(Form? form, bool allowSendInputFallback)
    {
        if (form == null || form.IsDisposed)
            return false;

        return BringToForeground(new WinFormsActivatableWindow(form), DefaultNative, allowSendInputFallback);
    }

    internal static bool BringToForeground(
        IActivatableWindow? window,
        IWindowActivationNative native,
        bool allowSendInputFallback = true)
    {
        if (window == null || window.IsDisposed)
            return false;

        ArgumentNullException.ThrowIfNull(native);

        // Ensure window handle exists before attaching input threads so attachment stays minimal.
        IntPtr hWnd = window.EnsureHandle();
        if (hWnd == IntPtr.Zero)
            return false;

        IntPtr fgHwnd = native.GetForegroundWindow();
        if (window.Visible && !native.IsIconic(hWnd) && fgHwnd == hWnd)
            return true;

        uint currentThreadId = native.GetCurrentThreadId();
        uint fgThreadId = fgHwnd != IntPtr.Zero
            ? native.GetWindowThreadProcessId(fgHwnd, out _)
            : 0;

        bool attached = false;
        bool activated = false;

        try
        {
            if (fgThreadId != 0 && fgThreadId != currentThreadId)
                attached = native.AttachThreadInput(currentThreadId, fgThreadId, true);

            if (!window.Visible)
                window.Show();

            if (native.IsIconic(hWnd))
                native.ShowWindow(hWnd, SwRestore);

            native.BringWindowToTop(hWnd);
            activated = native.SetForegroundWindow(hWnd);
        }
        finally
        {
            if (attached)
                native.AttachThreadInput(currentThreadId, fgThreadId, false);
        }

        if (!activated && allowSendInputFallback)
        {
            native.SendNeutralInput();

            if (!window.Visible)
                window.Show();

            if (native.IsIconic(hWnd))
                native.ShowWindow(hWnd, SwRestore);

            native.BringWindowToTop(hWnd);
            activated = native.SetForegroundWindow(hWnd);
        }

        return activated;
    }

    internal static INPUT CreateNeutralKeyboardUpInput() => new()
    {
        Type = InputKeyboard,
        U = new InputUnion
        {
            Keyboard = new KEYBDINPUT
            {
                WVk = NeutralVirtualKey,
                WScan = 0,
                DwFlags = KeyEventFKeyUp,
                Time = 0,
                DwExtraInfo = UIntPtr.Zero
            }
        }
    };

    private sealed class WinFormsActivatableWindow : IActivatableWindow
    {
        private readonly Form _form;

        public WinFormsActivatableWindow(Form form) => _form = form;

        public bool IsDisposed => _form.IsDisposed;
        public bool Visible => _form.Visible;
        public IntPtr EnsureHandle() => _form.Handle;
        public void Show() => _form.Show();
    }

    private sealed class Win32WindowActivationNative : IWindowActivationNative
    {
        public IntPtr GetForegroundWindow() => NativeMethods.GetForegroundWindow();

        public uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId) =>
            NativeMethods.GetWindowThreadProcessId(hWnd, out processId);

        public uint GetCurrentThreadId() => NativeMethods.GetCurrentThreadId();

        public bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach) =>
            NativeMethods.AttachThreadInput(idAttach, idAttachTo, fAttach);

        public bool IsIconic(IntPtr hWnd) => NativeMethods.IsIconic(hWnd);

        public bool ShowWindow(IntPtr hWnd, int nCmdShow) => NativeMethods.ShowWindow(hWnd, nCmdShow);

        public bool BringWindowToTop(IntPtr hWnd) => NativeMethods.BringWindowToTop(hWnd);

        public bool SetForegroundWindow(IntPtr hWnd) => NativeMethods.SetForegroundWindow(hWnd);

        public uint SendNeutralInput()
        {
            var inputs = new[] { CreateNeutralKeyboardUpInput() };
            return NativeMethods.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct INPUT
    {
        public uint Type;
        public InputUnion U;
    }

    [StructLayout(LayoutKind.Explicit)]
    internal struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT Mouse;
        [FieldOffset(0)] public KEYBDINPUT Keyboard;
        [FieldOffset(0)] public HARDWAREINPUT Hardware;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MOUSEINPUT
    {
        public int Dx;
        public int Dy;
        public uint MouseData;
        public uint DwFlags;
        public uint Time;
        public UIntPtr DwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct KEYBDINPUT
    {
        public ushort WVk;
        public ushort WScan;
        public uint DwFlags;
        public uint Time;
        public UIntPtr DwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct HARDWAREINPUT
    {
        public uint UMsg;
        public ushort WParamL;
        public ushort WParamH;
    }

    private static class NativeMethods
    {
        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("kernel32.dll")]
        public static extern uint GetCurrentThreadId();

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

        [DllImport("user32.dll")]
        public static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool BringWindowToTop(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern uint SendInput(uint cInputs, INPUT[] pInputs, int cbSize);
    }
}
