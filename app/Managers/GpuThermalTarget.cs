using System;
using System.Linq;
using NvAPIWrapper;
using NvAPIWrapper.GPU;
using NvAPIWrapper.Native;
using NvAPIWrapper.Native.GPU;
using NvAPIWrapper.Native.GPU.Structures;
using NHelper.Diagnostics;
using NHelper.Enums;
using NHelper.Helpers;
using NHelper.Localization;
using NHelper.Simulation;

namespace NHelper.Managers;

/// <summary>
/// The GPU's thermal (throttle) target, through NVAPI's thermal policy, held per power profile.
///
/// The driver's policy has a single global target - measured identically in Quiet, Balanced and
/// Performance - and a mode switch does not touch it. So per-profile behaviour is ours to provide: a value
/// is stored per profile and written when that profile becomes active, which is why this sits behind the
/// same opt-in as the clock offsets rather than applying itself unasked.
///
/// Lower-only by construction: the offered range stops at the driver's own default and its advertised
/// minimum. NVAPI setters need administrator; without it the call returns INVALID_USER_PRIVILEGE, which is
/// a different answer from "unsupported" and is reported as such.
/// </summary>
internal static class GpuThermalTarget
{

    public readonly record struct Limits(int Min, int Default, int Current);

    public readonly record struct Result(bool Ok, string Message);

    private static volatile bool _hasOwnedTarget;

    internal static bool HasOwnedTarget
    {
        get => _hasOwnedTarget;
        set => _hasOwnedTarget = value;
    }

    internal static bool ShouldReassert(int savedCelsius, bool hasOwnedTarget) =>
        savedCelsius > 0 || hasOwnedTarget;

    /// <summary>The target chosen for a profile, or zero when that profile follows the driver default.</summary>
    public static int SavedFor(PowerProfile profile) =>
        Math.Max(0, SettingsManager.Get(KeyFor(profile), 0));

    public static void SaveFor(PowerProfile profile, int celsius) =>
        SettingsManager.Save(KeyFor(profile), Math.Max(0, celsius));

    private static string KeyFor(PowerProfile profile) => $"GpuThermal_{profile}";

    /// <summary>The policy's range and current value, or null when the GPU is asleep or exposes none.</summary>
    public static Limits? Read()
    {
        if (SimulationRuntime.ActiveBackend is { } sim)
        {
            return sim.Profile.HasDiscreteNvidiaGpu
                ? new Limits(75, 87, sim.GpuThermalTargetC)
                : null;
        }

        lock (NvidiaGpuManager.NvHardwareGate)
        {
            if (GpuPowerState.IsAsleep) return null;

            try
            {
                NVIDIA.Initialize();

                var gpu = LaptopGpu();
                if (gpu is null) return null;

                var info = GPUApi.GetThermalPoliciesInfo(gpu.Handle).ThermalPoliciesInfoEntries.ToList();
                if (info.Count == 0) return null;

                var entry = info[0];
                var matchingStatus = GPUApi.GetThermalPoliciesStatus(gpu.Handle).ThermalPoliciesStatusEntries
                    .Where(seen => seen.Controller == entry.Controller)
                    .ToList();
                if (matchingStatus.Count == 0) return null;
                var current = matchingStatus[0];

                return new Limits(
                    entry.MinimumTemperature,
                    entry.DefaultTemperature,
                    current.TargetTemperature);
            }
            catch (Exception ex)
            {
                Logger.Warn($"GPU thermal: the policy could not be read: {ex.Message}");
                return null;
            }
        }
    }

    /// <summary>
    /// Writes the target, verifies it, and puts the previous value back when it does not stick. A null
    /// argument means "the driver's default".
    /// </summary>
    public static Result Apply(int? celsius)
    {
        if (SimulationRuntime.ActiveBackend is { } sim)
        {
            if (!sim.Profile.HasDiscreteNvidiaGpu)
                return new Result(false, Loc.Get("NH_GpuThermalUnsupported"));

            var target = celsius is { } chosen ? Math.Clamp(chosen, 75, 87) : 87;
            sim.SetGpuThermalTarget(target);
            _hasOwnedTarget = target != 87;
            return new Result(true, target == 87
                ? Loc.Format("NH_GpuThermalDefaultOk", 87)
                : Loc.Format("NH_GpuThermalSetOk", target));
        }

        lock (NvidiaGpuManager.NvHardwareGate)
        {
            if (GpuPowerState.IsAsleep)
                return new Result(false, Loc.Get("NH_GpuThermalSleeping"));

            if (Read() is not { } limits)
                return new Result(false, Loc.Get("NH_GpuThermalUnsupported"));

            var target = celsius is { } chosen
                ? Math.Clamp(chosen, limits.Min, limits.Default)
                : limits.Default;

            if (limits.Current == target)
            {
                _hasOwnedTarget = target != limits.Default;
                return new Result(true, target == limits.Default
                    ? Loc.Format("NH_GpuThermalDefaultOk", limits.Default)
                    : Loc.Format("NH_GpuThermalSetOk", target));
            }

            try
            {
                Write(target);
            }
            catch (Exception ex)
            {
                Logger.Warn($"GPU thermal: the write failed: {ex.Message}");
                return new Result(false, Loc.Get("NH_GpuThermalRefused"));
            }

            if (Read() is not { } after || after.Current != target)
            {
                try { Write(limits.Current); } catch { }
                return new Result(false, Loc.Get("NH_GpuThermalNotSticky"));
            }

            _hasOwnedTarget = after.Current != limits.Default;
            Logger.Info($"GPU thermal: target {after.Current} C (range {limits.Min}-{limits.Default} C).");

            return new Result(true, after.Current == limits.Default
                ? Loc.Format("NH_GpuThermalDefaultOk", limits.Default)
                : Loc.Format("NH_GpuThermalSetOk", after.Current));
        }
    }

    /// <summary>
    /// Applies the profile's chosen target - on a mode change, after a resume, or at start-up.
    /// </summary>
    public static void Reassert(PowerProfile profile)
    {
        var saved = SavedFor(profile);
        if (!ShouldReassert(saved, _hasOwnedTarget)) return;

        lock (NvidiaGpuManager.NvHardwareGate)
        {
            if (Read() is not { } limits) return;

            var target = saved == 0 ? limits.Default : Math.Clamp(saved, limits.Min, limits.Default);
            if (limits.Current == target)
            {
                _hasOwnedTarget = target != limits.Default;
                return;
            }

            Apply(saved == 0 ? null : target);
        }
    }

    private static PhysicalGPU? LaptopGpu() =>
        PhysicalGPU.GetPhysicalGPUs()
            .OrderByDescending(candidate => candidate.SystemType == SystemType.Laptop)
            .FirstOrDefault();

    private static void Write(int celsius)
    {
        var gpu = LaptopGpu() ?? throw new InvalidOperationException("no physical GPU");
        var info = GPUApi.GetThermalPoliciesInfo(gpu.Handle).ThermalPoliciesInfoEntries.ToList();
        if (info.Count == 0) throw new InvalidOperationException("no thermal policy");

        var status = new PrivateThermalPoliciesStatusV2(
            new[] { new PrivateThermalPoliciesStatusV2.ThermalPoliciesStatusEntry(info[0].Controller, celsius) });

        GPUApi.SetThermalPoliciesStatus(gpu.Handle, status);
    }
}
