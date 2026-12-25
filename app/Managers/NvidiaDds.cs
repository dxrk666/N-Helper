using System;
using System.IO;
using System.Runtime.InteropServices;
using NHelper.Diagnostics;
using NHelper.Helpers;

namespace NHelper.Managers;

/// <summary>
/// Read-only NVIDIA Advanced Optimus (Dynamic Display Switching) probe.
///
/// Loads nvcpl.dll and asks for the DDS status (info 0x17). It never reads or writes a display
/// setting, so it cannot change the panel. Where this answers supported the display mode is switched
/// live by the NVIDIA app, and N-Helper hides the reboot-based BIOS MUX: two controls for one panel
/// would disagree, and the BIOS one needs a restart for a change the app makes immediately.
///
/// The same surface is used by PreySense-Nitro (§TGP notes); the exports and the 16-byte status
/// record are its published findings.
/// </summary>
internal static class NvidiaDds
{
    private const uint InfoTypeDdsStatus = 0x17;

    private static readonly object Gate = new();
    private static bool _probed;
    private static bool? _supported;
    private static bool _sleepSkipLogged;
    private static bool _transientFailureLogged;

    internal static Func<bool>? IsGpuAsleepOverrideForTest { get; set; }
    internal static Func<string?>? ResolveNvCplPathOverrideForTest { get; set; }
    internal static Func<string, bool, bool?>? ProbeOverrideForTest { get; set; }

    /// <summary>
    /// True once a definitive probe result has been latched (DDS confirmed true/false, or
    /// <c>nvcpl.dll</c> absent on disk). False before probing or after a retryable D3-sleep
    /// or transient driver failure.
    /// </summary>
    internal static bool HasDefinitiveResult
    {
        get
        {
            lock (Gate)
                return _probed;
        }
    }

    internal static void ResetForTest()
    {
        lock (Gate)
        {
            _probed = false;
            _supported = null;
            _sleepSkipLogged = false;
            _transientFailureLogged = false;
        }
    }

    /// <summary>
    /// true = DDS confirmed; false = nvcpl answered but has no DDS; null = it could not be asked
    /// (no nvcpl.dll, no exports, GPU asleep in D3, or the call failed). Only <c>true</c> hides the BIOS MUX.
    /// </summary>
    public static bool? IsSupported()
    {
        lock (Gate)
        {
            if (_probed) return _supported;
            bool gpuAsleep = IsGpuAsleepOverrideForTest != null
                ? IsGpuAsleepOverrideForTest()
                : GpuPowerState.IsAsleep;
            if (gpuAsleep)
            {
                if (!_sleepSkipLogged)
                {
                    _sleepSkipLogged = true;
                    Logger.Info("NVIDIA DDS: skipped probe while dGPU is asleep (D3).");
                }
                return null;
            }

            var path = ResolveNvCplPathOverrideForTest != null
                ? ResolveNvCplPathOverrideForTest()
                : ResolveNvCplPath();
            if (path is null)
            {
                Logger.Info("NVIDIA DDS: nvcpl.dll was not found.");
                _supported = null;
                _probed = true;
                return null;
            }

            bool logDetails = !_transientFailureLogged;
            bool? result;
            try
            {
                result = ProbeOverrideForTest != null
                    ? ProbeOverrideForTest(path, logDetails)
                    : Probe(path, logDetails);
            }
            catch (Exception ex)
            {
                if (logDetails)
                    Logger.Warn("NVIDIA DDS: the probe failed.", ex);
                result = null;
            }

            if (result.HasValue)
            {
                _supported = result.Value;
                _probed = true;
                _transientFailureLogged = false;
                Logger.Info($"NVIDIA DDS: {(result.Value ? "supported" : "not supported")}.");
                return _supported;
            }

            // nvcpl.dll exists on disk, so a null result may be transient (e.g. driver update/reset).
            // Leave _probed = false to allow later retries without spamming logs on repeated failures.
            if (!_transientFailureLogged)
            {
                _transientFailureLogged = true;
                Logger.Info("NVIDIA DDS: probe returned no definitive answer; will allow retry later.");
            }
            return null;
        }
    }

    private static bool? Probe(string path, bool logFailures)
    {
        var module = LoadLibraryA(path);
        if (module == IntPtr.Zero)
        {
            if (logFailures)
                Logger.Info($"NVIDIA DDS: nvcpl.dll could not be loaded from {path}.");
            return null;
        }

        try
        {
            var initPtr = GetProcAddress(module, "NvCplApiInit");
            var getInfoPtr = GetProcAddress(module, "NvCplApiGetInfo");
            if (initPtr == IntPtr.Zero || getInfoPtr == IntPtr.Zero)
            {
                if (logFailures)
                    Logger.Info("NVIDIA DDS: the NvCplApi exports are not present.");
                return null;
            }

            var init = Marshal.GetDelegateForFunctionPointer<NvCplApiInitDelegate>(initPtr);
            var closePtr = GetProcAddress(module, "NvCplApiClose");
            var close = closePtr == IntPtr.Zero
                ? null
                : Marshal.GetDelegateForFunctionPointer<NvCplApiCloseDelegate>(closePtr);
            var getInfo = Marshal.GetDelegateForFunctionPointer<NvCplApiGetInfoDelegate>(getInfoPtr);

            if (init() != 0)
            {
                if (logFailures)
                    Logger.Info("NVIDIA DDS: NvCplApiInit was refused.");
                return null;
            }

            try
            {
                ulong size = 16;
                var data = Marshal.AllocHGlobal(16);
                try
                {
                    for (var i = 0; i < 16; i++) Marshal.WriteByte(data, i, 0);

                    if (getInfo(InfoTypeDdsStatus, 0, data, ref size) != 0)
                    {
                        if (logFailures)
                            Logger.Info("NVIDIA DDS: NvCplApiGetInfo(0x17) did not answer.");
                        return null;
                    }

                    var status = Marshal.PtrToStructure<NativeDdsStatusInfo>(data);
                    Logger.Info($"NVIDIA DDS: supported={status.IsSupported != 0}, automatic={status.IsAutomatic != 0}, mux={status.MuxState}, kmd={status.KmdResponse}.");
                    return status.IsSupported != 0;
                }
                finally
                {
                    Marshal.FreeHGlobal(data);
                }
            }
            finally
            {
                try { close?.Invoke(); } catch { }
            }
        }
        finally
        {
            FreeLibrary(module);
        }
    }

    private static string? ResolveNvCplPath()
    {
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string[] paths =
        [
            Path.Combine(programFiles, "NVIDIA Corporation", "NVIDIA App", "NvCpl", "nvcpl.dll"),
            Path.Combine(programFiles, "NVIDIA Corporation", "Control Panel Client", "nvcpl.dll"),
            Path.Combine(Environment.SystemDirectory, "nvcpl.dll"),
        ];

        foreach (var path in paths)
            if (File.Exists(path))
                return path;

        return null;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct NativeDdsStatusInfo
    {
        public byte IsSupported;
        public byte IsAutomatic;
        public byte Reserved1;
        public byte Reserved2;
        public uint MuxState;
        public uint KmdResponse;
        public uint SrType;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvCplApiInitDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvCplApiCloseDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvCplApiGetInfoDelegate(uint infoType, uint param, IntPtr data, ref ulong size);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern IntPtr LoadLibraryA(string path);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FreeLibrary(IntPtr module);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern IntPtr GetProcAddress(IntPtr module, string name);
}
