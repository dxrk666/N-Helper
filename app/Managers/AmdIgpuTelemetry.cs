using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using NHelper.Diagnostics;
using NHelper.Simulation;
using NHelper.Helpers;

namespace NHelper.Managers;

public readonly record struct AmdIgpuSample(
    string Name,
    int? LoadPercent,
    int? VramUsedMb,
    int? VramDedicatedTotalMb);

/// <summary>
/// Zero-driver integrated AMD Radeon GPU telemetry (e.g. Radeon 780M on Ryzen 7 8845HS).
/// Discovers the AMD adapter LUID via QueryDisplayConfig (never waking a sleeping NVIDIA dGPU
/// in D3) with a DXGI fallback only when the dGPU is already awake, and reads live 3D engine
/// utilization + VRAM usage through Windows GPU Engine / GPU Adapter Memory performance counters.
/// </summary>
public static class AmdIgpuTelemetry
{
    private const uint AmdVendorId = 0x1002;
    private const uint QdcOnlyActivePaths = 2;
    private const int DeviceInfoGetAdapterName = 4;
    private const int ModeInfoSize = 64;
    private const string DisplayClassRegPath = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";

    private static readonly object Gate = new();
    private static bool _probed;
    private static DateTime _probeRetryAfterUtc = DateTime.MinValue;
    private static string? _adapterName;
    private static string? _luidToken;
    private static int _dedicatedTotalMb;
    private static PerformanceCounter? _vramCounter;
    private static List<PerformanceCounter>? _engineCounters;
    private static DateTime _lastCounterRefresh = DateTime.MinValue;
    private static DateTime _countersRetryAfterUtc = DateTime.MinValue;
    private static int? _lastLoadPct;
    private static int? _lastVramUsedMb;

    public static bool IsPresent
    {
        get
        {
            if (SimulationRuntime.ActiveBackend is { } sim)
                return sim.Smu.IsAmdCpu;

            EnsureProbed();
            return !string.IsNullOrEmpty(_adapterName);
        }
    }

    public static AmdIgpuSample? ReadSample()
    {
        if (SimulationRuntime.ActiveBackend is { } sim)
            return sim.ReadSimulatedAmdIgpuSample();

        lock (Gate)
        {
            EnsureProbedLocked();
            if (string.IsNullOrEmpty(_adapterName)) return null;

            int? loadPct = null;
            int? vramUsedMb = null;
            var now = DateTime.UtcNow;

            if (now >= _countersRetryAfterUtc && !string.IsNullOrEmpty(_luidToken))
            {
                try
                {
                    var refreshed = false;
                    if ((now - _lastCounterRefresh).TotalSeconds > 30 || _engineCounters is null)
                    {
                        RefreshCountersLocked();
                        refreshed = true;
                    }

                    if (refreshed)
                    {
                        // Delta counters were just primed on this tick; return last valid values
                        // instead of dipping to 0% every 30 seconds.
                        loadPct = _lastLoadPct;
                        vramUsedMb = _lastVramUsedMb;
                    }
                    else
                    {
                        if (_engineCounters is { Count: > 0 })
                        {
                            double sum = 0;
                            var valid = 0;
                            foreach (var c in _engineCounters)
                            {
                                try
                                {
                                    var v = c.NextValue();
                                    if (float.IsFinite(v) && v >= 0)
                                    {
                                        sum += v;
                                        valid++;
                                    }
                                }
                                catch { }
                            }

                            if (valid > 0)
                                loadPct = Math.Clamp((int)Math.Round(sum), 0, 100);
                        }

                        if (_vramCounter is not null)
                        {
                            var bytes = _vramCounter.NextValue();
                            if (float.IsFinite(bytes) && bytes >= 0)
                                vramUsedMb = (int)Math.Round(bytes / (1024.0 * 1024.0));
                        }

                        _lastLoadPct = loadPct;
                        _lastVramUsedMb = vramUsedMb;
                    }
                }
                catch (Exception ex)
                {
                    Logger.Info($"iGPU Telemetry: Windows GPU performance counters unavailable ({ex.Message}); retrying in 60s.");
                    DisposeCountersLocked();
                    _countersRetryAfterUtc = now.AddSeconds(60);
                }
            }

            return new AmdIgpuSample(
                _adapterName,
                loadPct,
                vramUsedMb,
                _dedicatedTotalMb > 0 ? _dedicatedTotalMb : null);
        }
    }

    private static void EnsureProbed()
    {
        lock (Gate) EnsureProbedLocked();
    }

    private static void EnsureProbedLocked()
    {
        if (_probed) return;
        if (DateTime.UtcNow < _probeRetryAfterUtc) return;

        // 1. Prefer QueryDisplayConfig + Display Class Registry: zero DXGI calls, never wakes a sleeping dGPU.
        if (TryProbeViaDisplayConfigLocked())
        {
            _probed = true;
            return;
        }

        // 2. If the AMD iGPU is not driving an active display (e.g. MUX Discrete-only),
        // only fall back to DXGI when the dGPU is already awake so we never wake it from D3.
        if (GpuPowerState.IsAsleep)
        {
            _probeRetryAfterUtc = DateTime.UtcNow.AddSeconds(30);
            return;
        }

        _probed = true;
        TryProbeViaDxgiLocked();
    }

    private static bool TryProbeViaDisplayConfigLocked()
    {
        try
        {
            if (GetDisplayConfigBufferSizes(QdcOnlyActivePaths, out var pathCount, out var modeCount) != 0 || pathCount == 0)
                return false;

            var paths = new PathInfo[pathCount];
            var modesBuffer = Marshal.AllocHGlobal((int)modeCount * ModeInfoSize);
            try
            {
                if (QueryDisplayConfig(QdcOnlyActivePaths, ref pathCount, paths, ref modeCount, modesBuffer, IntPtr.Zero) != 0)
                    return false;
            }
            finally
            {
                Marshal.FreeHGlobal(modesBuffer);
            }

            var seen = new HashSet<(int High, uint Low)>();
            for (var i = 0; i < pathCount; i++)
            {
                var luid = paths[i].SourceInfo.AdapterId;
                if (!seen.Add((luid.HighPart, luid.LowPart))) continue;

                var adapterName = new AdapterDeviceName
                {
                    Header = new DeviceInfoHeader
                    {
                        Type = DeviceInfoGetAdapterName,
                        Size = (uint)Marshal.SizeOf<AdapterDeviceName>(),
                        AdapterId = luid,
                        Id = 0
                    }
                };

                if (DisplayConfigGetAdapterName(ref adapterName) != 0)
                    continue;

                var path = adapterName.AdapterDevicePath;
                if (string.IsNullOrEmpty(path) || !path.Contains("VEN_1002", StringComparison.OrdinalIgnoreCase))
                    continue;

                var (regName, dedicatedMb) = ReadAmdAdapterInfoFromRegistry();
                _adapterName = string.IsNullOrWhiteSpace(regName) ? "AMD Radeon Graphics" : regName;
                _luidToken = $"luid_0x{luid.HighPart:X8}_0x{luid.LowPart:X8}";
                _dedicatedTotalMb = dedicatedMb;

                Logger.Info($"iGPU Telemetry: detected {_adapterName} via DisplayConfig ({_luidToken}, dedicated VRAM {_dedicatedTotalMb} MB).");
                return true;
            }
        }
        catch (Exception ex)
        {
            Logger.Info($"iGPU Telemetry: DisplayConfig probe skipped ({ex.Message}).");
        }

        return false;
    }

    private static (string? Name, int DedicatedMb) ReadAmdAdapterInfoFromRegistry()
    {
        try
        {
            using var classKey = Registry.LocalMachine.OpenSubKey(DisplayClassRegPath);
            if (classKey is null) return (null, 0);

            foreach (var subName in classKey.GetSubKeyNames())
            {
                if (subName.Length != 4 || !char.IsDigit(subName[0])) continue;
                try
                {
                    using var sub = classKey.OpenSubKey(subName);
                    if (sub is null) continue;
                    var matchingId = sub.GetValue("MatchingDeviceId") as string;
                    if (string.IsNullOrEmpty(matchingId) || !matchingId.Contains("ven_1002", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var rawName = sub.GetValue("DriverDesc") as string;
                    var cleanName = CleanAdapterName(rawName);
                    var dedicatedMb = 0;

                    var qwMem = sub.GetValue("HardwareInformation.qwMemorySize");
                    if (qwMem is long l && l > 0)
                        dedicatedMb = (int)(l / (1024L * 1024L));
                    else if (qwMem is ulong ul && ul > 0)
                        dedicatedMb = (int)(ul / (1024UL * 1024UL));
                    else if (sub.GetValue("HardwareInformation.MemorySize") is int iMem && iMem != 0)
                        dedicatedMb = (int)(unchecked((uint)iMem) / (1024u * 1024u));
                    else if (sub.GetValue("HardwareInformation.MemorySize") is byte[] memBytes && memBytes.Length >= 4)
                        dedicatedMb = (int)(BitConverter.ToUInt32(memBytes, 0) / (1024u * 1024u));

                    return (cleanName, dedicatedMb);
                }
                catch { }
            }
        }
        catch { }

        return (null, 0);
    }

    private static string? CleanAdapterName(string? raw) =>
        raw?
            .Replace("(TM)", "", StringComparison.OrdinalIgnoreCase)
            .Replace("(R)", "", StringComparison.OrdinalIgnoreCase)
            .Replace("  ", " ")
            .Trim();

    private static void TryProbeViaDxgiLocked()
    {
        IntPtr factory = IntPtr.Zero;
        try
        {
            var iid = new Guid("770aae78-f26f-4dba-a829-253c83d1b387"); // IDXGIFactory1
            if (CreateDXGIFactory1(ref iid, out factory) != 0 || factory == IntPtr.Zero)
                return;

            // IDXGIFactory1 vtable: 0..2 IUnknown, 3..6 IDXGIObject, 7..11 IDXGIFactory, 12 EnumAdapters1
            var factoryVtable = Marshal.ReadIntPtr(factory);
            var enumAdapters1Ptr = Marshal.ReadIntPtr(factoryVtable, 12 * IntPtr.Size);
            var enumAdapters1 = Marshal.GetDelegateForFunctionPointer<EnumAdapters1Delegate>(enumAdapters1Ptr);

            for (uint i = 0; i < 8; i++)
            {
                if (enumAdapters1(factory, i, out var adapter) != 0 || adapter == IntPtr.Zero)
                    break;

                try
                {
                    // IDXGIAdapter1 vtable: 0..2 IUnknown, 3..6 IDXGIObject, 7..9 IDXGIAdapter, 10 GetDesc1
                    var adapterVtable = Marshal.ReadIntPtr(adapter);
                    var getDesc1Ptr = Marshal.ReadIntPtr(adapterVtable, 10 * IntPtr.Size);
                    var getDesc1 = Marshal.GetDelegateForFunctionPointer<GetDesc1Delegate>(getDesc1Ptr);

                    if (getDesc1(adapter, out var desc) == 0 && desc.VendorId == AmdVendorId)
                    {
                        var rawName = CleanAdapterName(desc.Description);
                        _adapterName = string.IsNullOrWhiteSpace(rawName) ? "AMD Radeon Graphics" : rawName;
                        _luidToken = $"luid_0x{desc.AdapterLuidHigh:X8}_0x{desc.AdapterLuidLow:X8}";
                        _dedicatedTotalMb = (int)(desc.DedicatedVideoMemory.ToUInt64() / (1024UL * 1024UL));

                        Logger.Info($"iGPU Telemetry: detected {_adapterName} ({_luidToken}, dedicated VRAM {_dedicatedTotalMb} MB).");
                        break;
                    }
                }
                finally
                {
                    Marshal.Release(adapter);
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Info($"iGPU Telemetry: DXGI probe skipped ({ex.Message}).");
        }
        finally
        {
            if (factory != IntPtr.Zero) Marshal.Release(factory);
        }
    }

    private static void RefreshCountersLocked()
    {
        DisposeCountersLocked();
        _lastCounterRefresh = DateTime.UtcNow;

        if (string.IsNullOrEmpty(_luidToken)) return;

        var engines = new List<PerformanceCounter>();
        try
        {
            var cat = new PerformanceCounterCategory("GPU Engine");
            foreach (var instance in cat.GetInstanceNames())
            {
                if (!instance.Contains(_luidToken, StringComparison.OrdinalIgnoreCase)) continue;
                if (!instance.EndsWith("engtype_3D", StringComparison.OrdinalIgnoreCase)) continue;

                PerformanceCounter? counter = null;
                try
                {
                    counter = new PerformanceCounter("GPU Engine", "Utilization Percentage", instance, readOnly: true);
                    _ = counter.NextValue(); // prime delta counter
                    engines.Add(counter);
                    counter = null;
                }
                catch
                {
                    counter?.Dispose();
                }
            }
        }
        catch { }

        _engineCounters = engines;

        try
        {
            var memCat = new PerformanceCounterCategory("GPU Adapter Memory");
            foreach (var instance in memCat.GetInstanceNames())
            {
                if (!instance.Contains(_luidToken, StringComparison.OrdinalIgnoreCase)) continue;
                PerformanceCounter? vram = null;
                try
                {
                    vram = new PerformanceCounter("GPU Adapter Memory", "Dedicated Usage", instance, readOnly: true);
                    _vramCounter = vram;
                    vram = null;
                }
                catch
                {
                    vram?.Dispose();
                }
                break;
            }
        }
        catch { }
    }

    private static void DisposeCountersLocked()
    {
        if (_engineCounters is not null)
        {
            foreach (var c in _engineCounters)
            {
                try { c.Dispose(); } catch { }
            }
            _engineCounters = null;
        }

        if (_vramCounter is not null)
        {
            try { _vramCounter.Dispose(); } catch { }
            _vramCounter = null;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigRational
    {
        public uint Numerator;
        public uint Denominator;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PathSourceInfo
    {
        public Luid AdapterId;
        public uint Id;
        public uint ModeInfoIdx;
        public uint StatusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PathTargetInfo
    {
        public Luid AdapterId;
        public uint Id;
        public uint ModeInfoIdx;
        public uint OutputTechnology;
        public uint Rotation;
        public uint Scaling;
        public DisplayConfigRational RefreshRate;
        public uint ScanLineOrdering;
        public int TargetAvailable;
        public uint StatusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PathInfo
    {
        public PathSourceInfo SourceInfo;
        public PathTargetInfo TargetInfo;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceInfoHeader
    {
        public int Type;
        public uint Size;
        public Luid AdapterId;
        public uint Id;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct AdapterDeviceName
    {
        public DeviceInfoHeader Header;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string AdapterDevicePath;
    }

    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPathArrayElements, out uint numModeInfoArrayElements);

    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(uint flags, ref uint numPathArrayElements,
        [Out] PathInfo[] pathArray, ref uint numModeInfoArrayElements, IntPtr modeInfoArray, IntPtr currentTopologyId);

    [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo", CharSet = CharSet.Unicode)]
    private static extern int DisplayConfigGetAdapterName(ref AdapterDeviceName requestPacket);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EnumAdapters1Delegate(IntPtr factory, uint adapterIndex, out IntPtr adapter);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetDesc1Delegate(IntPtr adapter, out DXGI_ADAPTER_DESC1 desc);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DXGI_ADAPTER_DESC1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Description;
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public UIntPtr DedicatedVideoMemory;
        public UIntPtr DedicatedSystemMemory;
        public UIntPtr SharedSystemMemory;
        public uint AdapterLuidLow;
        public int AdapterLuidHigh;
        public uint Flags;
    }

    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr ppFactory);
}
