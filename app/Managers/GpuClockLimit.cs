using System;
using System.Linq;
using System.Runtime.InteropServices;
using NvAPIWrapper;
using NvAPIWrapper.GPU;
using NvAPIWrapper.Native;
using NvAPIWrapper.Native.GPU;
using NHelper.Diagnostics;
using NHelper.Enums;
using NHelper.Helpers;
using NHelper.Localization;
using NHelper.Simulation;

namespace NHelper.Managers;

/// <summary>
/// A cap on the GPU's boost clock: the write is NVML's locked clocks (the call `nvidia-smi -lgc 0,N` makes),
/// and the read-back is NVAPI's clock-boost lock.
///
/// Two different surfaces on purpose, and the split is not obvious:
/// - **Writing** through `NvAPI_GPU_SetClockBoostLock` directly is a different operation - it pins a point
///   on the V/F curve by voltage. G-Helper, which ships this feature, shells out to
///   `nvidia-smi -lgc 0,clock` and so do we, through the same NVML entry point.
/// - **Reading** has no NVML equivalent on this driver (`nvmlDeviceGetGpuLockedClocks` is not exported), but
///   the driver stores the active cap in MHz in the *voltage* field of the first clock-boost lock entry.
///   That is how G-Helper reports it, and it was confirmed here: with `-lgc 0,1500` the entry reads
///   `Manual, 1500 mV`.
///
/// Held per power profile, and written only when "Manage GPU tuning" is on.
/// </summary>
internal static class GpuClockLimit
{
    private const string NvmlDll = "nvml.dll";
    private const uint ClockGraphics = 0;

    /// <summary>Below this a cap is indistinguishable from idle; G-Helper uses 400 and so do we.</summary>
    public const int FloorMhz = 400;

    /// <summary>
    /// The top the cap may be set to: the driver's own maximum plus the core offset, because the offset
    /// lifts the V/F curve above the stock table. Measured on the AN16S-61: a 3150 MHz lock above the
    /// 3090 MHz stock maximum was accepted and read back as held. A negative offset does not lower the
    /// range - it only lowers what the card will actually reach.
    /// </summary>
    public static int CeilingFor(int stockMaximum, int coreOffset) =>
        Math.Max(FloorMhz, stockMaximum + Math.Max(0, coreOffset));

    public readonly record struct Result(bool Ok, string Message);

    private static volatile bool _hasOwnedCap;

    internal static bool HasOwnedCap
    {
        get => _hasOwnedCap;
        set => _hasOwnedCap = value;
    }

    internal static bool ShouldReassert(int savedMhz, bool hasOwnedCap) =>
        savedMhz > 0 || hasOwnedCap;

    /// <summary>The cap chosen for a profile, or zero for none.</summary>
    public static int SavedFor(PowerProfile profile) =>
        Math.Max(0, SettingsManager.Get(KeyFor(profile), 0));

    public static void SaveFor(PowerProfile profile, int mhz) =>
        SettingsManager.Save(KeyFor(profile), Math.Max(0, mhz));

    private static string KeyFor(PowerProfile profile) => $"GpuClockLimit_{profile}";

    /// <summary>
    /// The cap the driver currently holds, in MHz, or zero when there is none. Read from the NVAPI lock
    /// entry because NVML exposes no getter for it.
    /// </summary>
    public static int? CurrentCapMhz()
    {
        if (SimulationRuntime.ActiveBackend is { } sim)
            return sim.Profile.HasDiscreteNvidiaGpu ? sim.GpuClockCapMhz : null;

        lock (NvidiaGpuManager.NvHardwareGate)
        {
            if (GpuPowerState.IsAsleep) return null;

            try
            {
                NVIDIA.Initialize();

                var gpu = LaptopGpu();
                if (gpu is null) return null;

                var locks = GPUApi.GetClockBoostLock(gpu.Handle).ClockBoostLocks;
                if (locks.Length == 0) return null;

                var first = locks[0];
                var mhz = (int)(first.VoltageInMicroV / 1000);

                return first.LockMode == ClockLockMode.None || mhz <= 0 ? 0 : mhz;
            }
            catch (Exception ex)
            {
                Logger.Warn($"GPU clock limit: the current cap could not be read: {ex.Message}");
                return null;
            }
        }
    }

    /// <summary>The GPU's maximum boost clock, which bounds what may be offered. Null when unavailable.</summary>
    public static int? MaximumMhz()
    {
        if (SimulationRuntime.ActiveBackend is { } sim)
            return sim.Profile.HasDiscreteNvidiaGpu ? sim.GpuMaxClockMhz : null;

        lock (NvidiaGpuManager.NvHardwareGate)
        {
            if (GpuPowerState.IsAsleep) return null;

            var nvmlInited = false;
            try
            {
                if (NvmlInit() != 0) return null;
                nvmlInited = true;
                if (NvmlDevice(0, out var device) is not { } handle) return null;

                return NvmlGetMaxClock(handle, ClockGraphics, out var mhz) == 0 ? (int)mhz : null;
            }
            catch (Exception ex)
            {
                Logger.Warn($"GPU clock limit: the maximum clock could not be read: {ex.Message}");
                return null;
            }
            finally
            {
                if (nvmlInited)
                {
                    try { NvmlShutdown(); } catch { }
                }
            }
        }
    }

    /// <summary>
    /// Applies a cap, or clears it, then reads the driver back and says what it actually holds. A cap at or
    /// above the ceiling is treated as "no cap", which is also what G-Helper does. The ceiling follows the
    /// core offset, so a cap can sit above the stock maximum where the offset puts the clock there.
    /// </summary>
    public static Result Apply(int? mhz, int coreOffset)
    {
        if (SimulationRuntime.ActiveBackend is { } sim)
        {
            if (!sim.Profile.HasDiscreteNvidiaGpu)
                return new Result(false, Loc.Get("NH_GpuCapNvmlNoDevice"));

            var ceiling = CeilingFor(sim.GpuMaxClockMhz, coreOffset);
            var target = mhz is { } wanted ? Math.Clamp(wanted, FloorMhz, Math.Max(ceiling, FloorMhz)) : 0;
            if (target >= ceiling) target = 0;
            sim.SetGpuClockCap(target);
            _hasOwnedCap = target > 0;
            return new Result(true, target > 0
                ? Loc.Format("NH_GpuCapSetOk", target)
                : Loc.Get("NH_GpuCapClearedOk"));
        }

        lock (NvidiaGpuManager.NvHardwareGate)
        {
            if (GpuPowerState.IsAsleep)
                return new Result(false, Loc.Get("NH_GpuCapSleeping"));

            int target;
            int status;
            var nvmlInited = false;
            try
            {
                if (NvmlInit() != 0)
                    return new Result(false, Loc.Get("NH_GpuCapNvmlInitFailed"));
                nvmlInited = true;

                if (NvmlDevice(0, out var device) is not { } handle)
                    return new Result(false, Loc.Get("NH_GpuCapNvmlNoDevice"));

                var stock = NvmlGetMaxClock(handle, ClockGraphics, out var max) == 0 ? (int)max : 0;
                var ceiling = stock > 0 ? CeilingFor(stock, coreOffset) : 0;
                if (mhz.HasValue && ceiling <= 0)
                    return new Result(false, Loc.Get("NH_GpuCapNoMaxClock"));

                target = mhz is { } wanted ? Math.Clamp(wanted, FloorMhz, Math.Max(ceiling, FloorMhz)) : 0;

                if (ceiling > 0 && target >= ceiling) target = 0;

                status = target > 0
                    ? NvmlLock(handle, 0, (uint)target)
                    : NvmlReset(handle);
            }
            catch (Exception ex)
            {
                Logger.Warn($"GPU clock limit: the write failed: {ex.Message}");
                return new Result(false, Loc.Get("NH_GpuCapRefusedAdmin"));
            }
            finally
            {
                if (nvmlInited)
                {
                    try { NvmlShutdown(); } catch { }
                }
            }

            if (status != 0)
            {
                Logger.Warn($"GPU clock limit: NVML returned {status} for {(target > 0 ? target.ToString() : "reset")}.");
                return new Result(false, Loc.Format("NH_GpuCapNvmlStatus", status));
            }

            var actual = CurrentCapMhz();

            Logger.Info($"GPU clock limit: requested {(target > 0 ? $"{target} MHz" : "no cap")}, " +
                        $"driver reports {(actual is { } held ? (held > 0 ? $"{held} MHz" : "no cap") : "nothing")}.");

            if (actual is not { } current)
                return new Result(false, Loc.Get("NH_GpuCapNoReadback"));

            if (current != target)
            {
                var kept = current > 0
                    ? Loc.Format("NH_GpuCapValueMhz", current)
                    : Loc.Get("NH_GpuCapNoCapValue");
                return new Result(false, Loc.Format("NH_GpuCapMismatch", kept));
            }

            _hasOwnedCap = target > 0;
            return new Result(true, target > 0
                ? Loc.Format("NH_GpuCapSetOk", target)
                : Loc.Get("NH_GpuCapClearedOk"));
        }
    }

    /// <summary>
    /// Applies the profile's cap on a mode change, at start-up or after a resume. A profile with no cap
    /// clears the driver's lock: the cap is one global setting, so "this profile has none" can only mean
    /// no lock, or the previous profile's cap would follow the user into every mode.
    /// </summary>
    public static void Reassert(PowerProfile profile)
    {
        var saved = SavedFor(profile);
        if (!ShouldReassert(saved, _hasOwnedCap)) return;

        lock (NvidiaGpuManager.NvHardwareGate)
        {
            if (CurrentCapMhz() is not { } current) return;
            if (saved == 0 && current == 0)
            {
                _hasOwnedCap = false;
                return;
            }

            var core = NvidiaGpuManager.SavedCoreOffset(profile);
            var effective = saved;

            if (saved > 0)
            {
                var ceiling = MaximumMhz() is { } stock ? CeilingFor(stock, core) : 0;
                if (ceiling > 0)
                {
                    effective = Math.Clamp(saved, FloorMhz, ceiling);
                    if (effective >= ceiling) effective = 0;
                }
            }

            if (current == effective)
            {
                _hasOwnedCap = effective > 0;
                return;
            }

            Apply(effective == 0 ? null : effective, core);
        }
    }

    private static PhysicalGPU? LaptopGpu() =>
        PhysicalGPU.GetPhysicalGPUs()
            .OrderByDescending(candidate => candidate.SystemType == SystemType.Laptop)
            .FirstOrDefault();

    private static IntPtr? NvmlDevice(uint index, out IntPtr device)
    {
        device = IntPtr.Zero;
        return NvmlGetHandle(index, out device) == 0 && device != IntPtr.Zero ? device : null;
    }

    [DllImport(NvmlDll, EntryPoint = "nvmlInit_v2")]
    private static extern int NvmlInit();

    [DllImport(NvmlDll, EntryPoint = "nvmlShutdown")]
    private static extern int NvmlShutdown();

    [DllImport(NvmlDll, EntryPoint = "nvmlDeviceGetHandleByIndex_v2")]
    private static extern int NvmlGetHandle(uint index, out IntPtr device);

    [DllImport(NvmlDll, EntryPoint = "nvmlDeviceGetMaxClockInfo")]
    private static extern int NvmlGetMaxClock(IntPtr device, uint clockType, out uint mhz);

    [DllImport(NvmlDll, EntryPoint = "nvmlDeviceSetGpuLockedClocks")]
    private static extern int NvmlLock(IntPtr device, uint minMhz, uint maxMhz);

    [DllImport(NvmlDll, EntryPoint = "nvmlDeviceResetGpuLockedClocks")]
    private static extern int NvmlReset(IntPtr device);
}
