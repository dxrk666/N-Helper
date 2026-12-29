using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NvAPIWrapper;
using NvAPIWrapper.GPU;
using NvAPIWrapper.Native;
using NvAPIWrapper.Native.GPU;
using NvAPIWrapper.Native.GPU.Structures;
using NvAPIWrapper.Native.Interfaces.GPU;
using NHelper.Diagnostics;
using NHelper.Enums;
using NHelper.Helpers;
using NHelper.Localization;
using NHelper.Simulation;

namespace NHelper.Managers;

/// <summary>
/// Outcome of a D3-safe GPU clock watchdog check.
/// Distinguishes between completed/NVAPI-error attempts (which advance the 30-second cooldown)
/// and transient skips such as a D3-sleeping dGPU or contended <c>_powerGate</c> (which retry
/// on the next free tick).
/// </summary>
public enum GpuClockEnsureResult
{
    /// <summary>Offsets matched or were successfully reapplied.</summary>
    Applied = 0,

    /// <summary>No clock management active and no owned offsets need enforcement or clearing.</summary>
    NotNeeded = 1,

    /// <summary>
    /// Attempted on an awake (D0) GPU, but NVAPI failed (e.g., P0 state unavailable, read-only
    /// P-states, or driver rejected the write). Cooldown advances to prevent 1.5s retry spam.
    /// </summary>
    NvapiError = 2,

    /// <summary>
    /// Skipped without advancing the 30-second cooldown (dGPU asleep in D3, <c>_powerGate</c> busy,
    /// or manager unavailable/disposed) so the watchdog retries promptly on the next free awake tick.
    /// </summary>
    Skipped = 3
}

public class NvidiaGpuManager : IDisposable
{
    private static readonly FieldInfo ClockEntryFlagsField =
        typeof(PerformanceStates20ClockEntryV1).GetField(
            "_Flags",
            BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("NvAPIWrapper clock entry layout changed.");

    private static readonly FieldInfo PerformanceStateFlagsField =
        typeof(PerformanceStates20InfoV1.PerformanceState20).GetField(
            "_Flags",
            BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("NvAPIWrapper performance state layout changed.");

    public const string ManageGpuClocksKey = "ManageGpuClocks";
    private const string LastAppliedCoreKey = "GpuLastAppliedCore";
    private const string LastAppliedMemoryKey = "GpuLastAppliedMemory";

    private const int CurrentOffsetDefaultsRevision = 2;
    private const string OffsetDefaultsRevisionKey = "GpuOffsetDefaultsRevision";

    // These were the automatic per-profile offsets before GPU OC became opt-in. Existing
    // installs may have saved them through APPLY/RESET, so migrate exact matches to stock.
    private static readonly (PowerProfile Profile, int Core, int Memory)[] LegacyDefaultOffsets =
    {
        (PowerProfile.Quiet, -100, -200),
        (PowerProfile.Balanced, 0, 0),
        (PowerProfile.Performance, 100, 150),
        (PowerProfile.Turbo, 150, 300)
    };

    /// <summary>
    /// Process-wide NVAPI/NVML serialization gate shared with GpuClockLimit, GpuThermalTarget,
    /// and WhisperMode so NVIDIA.Initialize/Unload and NVML Init/Shutdown never race across callers.
    /// </summary>
    internal static readonly object NvHardwareGate = new();

    private readonly object _gate = NvHardwareGate;
    private volatile bool _disposed;
    private volatile bool _gpuSleeping;
    private PhysicalGPU? _internalGpu;
    private IntPtr _nvmlDeviceHandle = IntPtr.Zero;
    private bool _nvmlInitialized;
    private string _cachedArchName = "Unknown";
    private int _nvmlConsecutiveFailures;
    private DateTime _lastNvmlReset = DateTime.MinValue;
    private DateTime _lastVoltageWarning = DateTime.MinValue;
    private bool _initFailureLogged;

    // A powered-down dGPU must never be poked: initializing NVAPI or NVML is what brings the
    // rail back up. The Windows PnP power state is a cached value that costs nothing to read
    // and does not wake the device, so every GPU entry point consults it first instead of
    // probing optimistically.
    private const string GpuSleepingDiagnosticError =
        "The GPU is asleep. N-Helper skipped this clock operation to avoid waking it.";

    /// <summary>
    /// GPU clock writes are opt-in. The tray and dashboard are separate processes, so this is
    /// read from the shared registry setting on every check instead of being cached.
    /// </summary>
    public static bool IsClockManagementEnabled() =>
        SettingsManager.Get(ManageGpuClocksKey, 0) == 1;

    public bool IsValid
    {
        get { lock (_gate) return !_disposed && _internalGpu != null; }
    }

    public const int MaxCoreOffset = 300;
    public const int MaxMemoryOffset = 1000;

    /// <summary>The floor when the user has opted into negative offsets: symmetric with the ceilings.</summary>
    public const int NegativeMinCoreOffset = -300;
    public const int NegativeMinMemoryOffset = -1000;

    public const string NegativeOffsetsKey = "AllowNegativeGpuOffsets";

    /// <summary>
    /// Whether the offsets may be written below zero. Off by default and never a proven capability: a
    /// memory offset low enough has corrupted the display on a tester's machine, the safe floor is
    /// unknown, and the 30-second watchdog keeps re-writing whatever is saved. The user opts in.
    /// </summary>
    public static bool NegativeOffsetsAllowed =>
        SettingsManager.Get(NegativeOffsetsKey, 0) == 1;

    public static int MinCoreOffset => NegativeOffsetsAllowed ? NegativeMinCoreOffset : 0;

    public static int MinMemoryOffset => NegativeOffsetsAllowed ? NegativeMinMemoryOffset : 0;

    public static string CoreOffsetKey(PowerProfile profile) => $"GpuCore_{profile}";
    public static string MemoryOffsetKey(PowerProfile profile) => $"GpuMemory_{profile}";
    internal static string LegacyMemoryOffsetKey(PowerProfile profile) => $"GpuMem_{profile}";

    internal static int ResolveMemoryOffsetValue(int? canonicalValue, int? legacyValue)
    {
        if (canonicalValue is null)
            return legacyValue ?? 0;
        if (canonicalValue == 0 && legacyValue is { } legacy && legacy != 0)
            return legacy;
        return canonicalValue.Value;
    }

    /// <summary>The core offset saved for a profile; the clock cap''s ceiling follows it.</summary>
    public static int SavedCoreOffset(PowerProfile profile) =>
        SettingsManager.Get(CoreOffsetKey(profile), 0);

    public static void SaveCoreOffset(PowerProfile profile, int mhz) =>
        SettingsManager.Save(CoreOffsetKey(profile), mhz);

    public static int SavedMemoryOffset(PowerProfile profile)
    {
        var rawCanonical = SettingsManager.Get(MemoryOffsetKey(profile), int.MinValue);
        var rawLegacy = SettingsManager.Get(LegacyMemoryOffsetKey(profile), int.MinValue);
        return ResolveMemoryOffsetValue(
            rawCanonical == int.MinValue ? null : rawCanonical,
            rawLegacy == int.MinValue ? null : rawLegacy);
    }

    public static void SaveMemoryOffset(PowerProfile profile, int mhz)
    {
        SettingsManager.Save(MemoryOffsetKey(profile), mhz);
        SettingsManager.Delete(LegacyMemoryOffsetKey(profile));
    }

    public static bool HasAnySavedOffsets()
    {
        foreach (var profile in Enum.GetValues<PowerProfile>())
        {
            if (SavedCoreOffset(profile) != 0 || SavedMemoryOffset(profile) != 0)
                return true;
        }
        return false;
    }

    /// <summary>Signed offset text: a positive value gets the "+" the card shows.</summary>
    public static string FormatOffset(int mhz) =>
        mhz > 0 ? $"+{mhz}" : mhz.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// Clamps a saved offset to the range the current policy allows. Used at the read sites so turning
    /// the capability off takes effect even when a negative value is still stored.
    /// </summary>
    public static int ClampOffsets(int core, int memory, out int clampedMemory)
    {
        clampedMemory = Math.Clamp(memory, MinMemoryOffset, MaxMemoryOffset);
        return Math.Clamp(core, MinCoreOffset, MaxCoreOffset);
    }

    /// <summary>The profile whose GPU tuning keys are in force. Explicit GPU actions (scene apply,
    /// GPU tab APPLY/RESET, enable) set it; a power mode change never reads or writes it.</summary>
    public static PowerProfile TuningProfile() =>
        (PowerProfile)SettingsManager.Get("GpuTuningProfile",
            SettingsManager.Get("LastPowerMode", (int)PowerProfile.Performance));

    /// <summary>
    /// True when Windows reports the dGPU in D3, or when the power state is unavailable and the
    /// last GPU access failed because it was powered down. Defers to live PnP state for explicit
    /// D3/D0 transitions so waking the GPU never stays latched asleep.
    /// </summary>
    public bool IsGpuSleeping => GpuPowerState.Query() switch
    {
        GpuPowerState.DevicePower.D3 => true,
        GpuPowerState.DevicePower.D0 => false,
        _ => _gpuSleeping
    };

    /// <summary>True when the dGPU is known to be powered up (D0).</summary>
    public bool IsGpuAwake => !IsGpuSleeping;

    public NvidiaGpuManager()
    {
        MigrateLegacyMemoryKeyNames();
        MigrateLegacyDefaultOffsets();

        // NVAPI is initialized lazily. Creating the manager at tray startup must not power up
        // a sleeping dGPU just to sit in the notification area.
    }

    private static void MigrateLegacyMemoryKeyNames() =>
        MigrateLegacyMemoryKeyNames(SettingsManager.Get, SettingsManager.Save, SettingsManager.Delete);

    internal static void MigrateLegacyMemoryKeyNames(
        Func<string, int, int> getInt,
        Action<string, object> save,
        Action<string> delete)
    {
        foreach (var profile in Enum.GetValues<PowerProfile>())
        {
            var legacyKey = LegacyMemoryOffsetKey(profile);
            var legacyRaw = getInt(legacyKey, int.MinValue);
            if (legacyRaw == int.MinValue)
                continue;

            var canonicalKey = MemoryOffsetKey(profile);
            var canonicalRaw = getInt(canonicalKey, int.MinValue);
            var resolved = ResolveMemoryOffsetValue(
                canonicalRaw == int.MinValue ? null : canonicalRaw,
                legacyRaw);

            save(canonicalKey, resolved);
            delete(legacyKey);
            Logger.Info($"GPU OC: migrated legacy {legacyKey} ({legacyRaw}) to {canonicalKey} ({resolved}).");
        }
    }

    private static void MigrateLegacyDefaultOffsets()
    {
        var revision = SettingsManager.Get(OffsetDefaultsRevisionKey, 0);
        if (revision >= CurrentOffsetDefaultsRevision)
            return;

        if (revision < 1)
        {
            foreach (var legacy in LegacyDefaultOffsets)
            {
                var coreKey = CoreOffsetKey(legacy.Profile);
                var memoryKey = MemoryOffsetKey(legacy.Profile);
                var core = SettingsManager.Get(coreKey, int.MinValue);
                var memory = SettingsManager.Get(memoryKey, int.MinValue);

                // Only remove an exact legacy pair. A partially customized pair is left alone.
                if (core != legacy.Core || memory != legacy.Memory)
                    continue;

                SettingsManager.Delete(coreKey);
                SettingsManager.Delete(memoryKey);
                Logger.Info($"GPU OC: migrated legacy {legacy.Profile} offsets ({core}/{memory}) to stock.");
            }
        }

        // Offset support is positive-only. Clamp any surviving custom negative values so the
        // dashboard sliders and the tray apply the same values.
        foreach (var profile in Enum.GetValues<PowerProfile>())
        {
            var coreKey = CoreOffsetKey(profile);
            var memoryKey = MemoryOffsetKey(profile);
            var core = SettingsManager.Get(coreKey, 0);
            var memory = SettingsManager.Get(memoryKey, 0);

            var clampedCore = Math.Clamp(core, MinCoreOffset, MaxCoreOffset);
            var clampedMemory = Math.Clamp(memory, MinMemoryOffset, MaxMemoryOffset);

            if (clampedCore == core && clampedMemory == memory)
                continue;

            SettingsManager.Save(coreKey, clampedCore);
            SettingsManager.Save(memoryKey, clampedMemory);
            Logger.Info($"GPU OC: clamped {profile} offsets from {core}/{memory} to {clampedCore}/{clampedMemory} MHz.");
        }

        SettingsManager.Save(OffsetDefaultsRevisionKey, CurrentOffsetDefaultsRevision);
    }

    private void InitializeNvAPI()
    {
        lock (_gate)
        {
            if (_disposed) return;
            try { NVIDIA.Unload(); } catch { }

            _internalGpu = null;

            try
            {
                NVIDIA.Initialize();
                _internalGpu = GetInternalDiscreteGpu();
                _initFailureLogged = false;
            }
            catch (Exception ex)
            {
                if (!_initFailureLogged)
                {
                    Logger.Warn("NVAPI: initialization failed (the dGPU may be asleep).", ex);
                    _initFailureLogged = true;
                }
            }

            // NVML is deliberately not initialized here. Loading it maps a ~23 MB driver
            // image into the process, and the tray does not need it unless the fan curve
            // engine has to fall back to NVML telemetry or the dashboard asks for deep
            // telemetry. GetNvmlTelemetryAsync initializes it on demand.
        }
    }

    private void InitializeNvmlLocked()
    {
        try
        {
            if (!_nvmlInitialized)
            {
                if (NativeNvml.Init() != NvmlReturn.Success)
                {
                    Logger.Warn("NVML: initialization failed.");
                    return;
                }

                _nvmlInitialized = true;
            }

            if (_nvmlDeviceHandle == IntPtr.Zero &&
                NativeNvml.DeviceGetHandleByIndex(0, out var handle) == NvmlReturn.Success)
            {
                _nvmlDeviceHandle = handle;
            }

            if (_nvmlDeviceHandle != IntPtr.Zero &&
                NativeNvml.DeviceGetArchitecture(_nvmlDeviceHandle, out var arch) == NvmlReturn.Success)
            {
                _cachedArchName = arch.ToString();
            }
        }
        catch (Exception ex)
        {
            Logger.Warn("NVML: initialization failed.", ex);
        }
    }

    private void ResetNvmlLocked()
    {
        // Never touch nvml.dll unless this process actually initialized it: calling
        // Shutdown on a fresh process would map the driver image we are trying to avoid.
        if (_nvmlInitialized)
        {
            try { NativeNvml.Shutdown(); } catch { }
        }

        _nvmlInitialized = false;
        _nvmlDeviceHandle = IntPtr.Zero;
        _lastNvmlReset = DateTime.UtcNow;
    }

    private static PhysicalGPU? GetInternalDiscreteGpu()
    {
        try
        {
            var gpus = PhysicalGPU.GetPhysicalGPUs();
            return gpus.FirstOrDefault(gpu => gpu.SystemType == SystemType.Laptop)
                   ?? gpus.FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }

    private bool CanAttemptGpuAccessLocked()
    {
        var state = GpuPowerState.Query();

        if (state == GpuPowerState.DevicePower.D3)
        {
            MarkGpuSleepingLocked();
            return false;
        }

        // The device came back up on its own (a game started, a display was attached).
        // Handles created before the D3 transition can outlive it and return stale results,
        // so drop them and let the next read rebuild against the powered device.
        if (_gpuSleeping && state == GpuPowerState.DevicePower.D0)
            MarkGpuResumedLocked();

        return true;
    }

    private void MarkGpuSleepingLocked()
    {
        if (!_gpuSleeping)
            Logger.Info("GPU OC: the dGPU is asleep (D3); clock and telemetry operations are paused.");

        _gpuSleeping = true;
    }

    private void MarkGpuResumedLocked()
    {
        InvalidateGpuLocked();
        ResetNvmlLocked();

        Logger.Info("GPU OC: the dGPU is awake again; clock operations are resumed.");
        _gpuSleeping = false;
    }

    private void MarkGpuAwakeLocked()
    {
        if (_gpuSleeping)
            Logger.Info("GPU OC: the dGPU is awake again; clock operations are resumed.");

        _gpuSleeping = false;
    }

    public bool GetClocks(out int core, out int memory) => TryGetClocks(out core, out memory, out _);

    /// <summary>
    /// Reads the currently applied P0 deltas. Returns false (instead of reporting 0/0) when the
    /// GPU is asleep or NVAPI fails, so callers never mistake "could not read" for "reset".
    /// </summary>
    public bool TryGetClocks(out int core, out int memory, out string? error)
    {
        if (SimulationRuntime.ActiveBackend is { } sim)
            return sim.TryGetGpuClocks(out core, out memory, out error);

        core = 0;
        memory = 0;
        error = null;

        lock (_gate)
        {
            if (_disposed)
            {
                error = Loc.Get("NH_GpuErrDisposed");
                return false;
            }

            try
            {
                // Never initialize NVAPI against a powered-down device: the initialization
                // itself brings the rail back up. The PnP state costs nothing to read.
                if (!CanAttemptGpuAccessLocked())
                {
                    error = Loc.Get("NH_GpuErrSleeping");
                    return false;
                }

                if (_internalGpu == null) InitializeNvAPI();

                if (_internalGpu == null)
                {
                    MarkGpuSleepingLocked();
                    error = Loc.Get("NH_GpuErrNvapiUnavailable");
                    return false;
                }

                var states = GPUApi.GetPerformanceStates20(_internalGpu.Handle);
                if (!states.Clocks.TryGetValue(PerformanceStateId.P0_3DPerformance, out var p0Clocks))
                {
                    error = Loc.Get("NH_GpuErrP0Unavailable");
                    return false;
                }

                var coreEntry = p0Clocks.FirstOrDefault(c =>
                    c.DomainId == PublicClockDomain.Graphics && c.IsEditable);
                var memoryEntry = p0Clocks.FirstOrDefault(c =>
                    c.DomainId == PublicClockDomain.Memory && c.IsEditable);

                if (coreEntry == null || memoryEntry == null)
                {
                    error = Loc.Get("NH_GpuErrEntriesUnavailable");
                    return false;
                }

                core = coreEntry.FrequencyDeltaInkHz.DeltaValue / 1000;
                memory = memoryEntry.FrequencyDeltaInkHz.DeltaValue / 1000;
                MarkGpuAwakeLocked();
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                InvalidateGpuLocked();
                MarkGpuSleepingLocked();
                return false;
            }
        }
    }

    /// <summary>
    /// Read-only NVAPI/NVML state for diagnostics. It never writes an offset; a failed read is
    /// reported as an error so a sleeping dGPU is not mistaken for a 0/0 configuration.
    /// </summary>
    public Dictionary<string, object?> GetOffsetDiagnostics()
    {
        var lastAppliedCore = SettingsManager.Get(LastAppliedCoreKey, int.MinValue);
        var lastAppliedMemory = SettingsManager.Get(LastAppliedMemoryKey, int.MinValue);

        var result = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["gpuClockManagementEnabled"] = IsClockManagementEnabled(),
            ["gpuClockManagement"] = IsClockManagementEnabled() ? "on" : "off",
            ["lastAppliedOffsets"] = lastAppliedCore == int.MinValue || lastAppliedMemory == int.MinValue
                ? null
                : new Dictionary<string, object?>
                {
                    ["coreMhz"] = lastAppliedCore,
                    ["memoryMhz"] = lastAppliedMemory
                },
            ["configuredCoreRangeMhz"] = new Dictionary<string, object?>
            {
                ["min"] = MinCoreOffset,
                ["max"] = MaxCoreOffset
            },
            ["configuredMemoryRangeMhz"] = new Dictionary<string, object?>
            {
                ["min"] = MinMemoryOffset,
                ["max"] = MaxMemoryOffset
            }
        };

        lock (_gate)
        {
            result["disposed"] = _disposed;
            result["nvapiInitialized"] = _internalGpu != null;
            result["nvmlInitialized"] = _nvmlInitialized;
            result["nvmlDeviceHandleAcquired"] = _nvmlDeviceHandle != IntPtr.Zero;
            result["architecture"] = _cachedArchName;

            try
            {
                if (_disposed)
                {
                    result["error"] = "The GPU manager has been disposed.";
                    return result;
                }

                if (!CanAttemptGpuAccessLocked())
                {
                    result["gpuSleeping"] = true;
                    result["error"] = GpuSleepingDiagnosticError;
                    return result;
                }

                if (SimulationRuntime.ActiveBackend is { } simDiag)
                {
                    result["simulated"] = true;
                    result["nvapiInitialized"] = simDiag.Profile.HasDiscreteNvidiaGpu;
                    result["coreOffsetMhz"] = simDiag.GpuCoreOffsetMhz;
                    result["memoryOffsetMhz"] = simDiag.GpuMemoryOffsetMhz;
                    return result;
                }

                if (_internalGpu == null) InitializeNvAPI();
                result["nvapiInitialized"] = _internalGpu != null;
                if (_internalGpu == null)
                {
                    result["error"] = "NVAPI is not initialized (GPU asleep or driver unavailable).";
                    return result;
                }

                var states = GPUApi.GetPerformanceStates20(_internalGpu.Handle);
                result["statesEditable"] = states.IsEditable;
                AddVoltageDiagnostics(result, states);

                if (!states.Clocks.TryGetValue(PerformanceStateId.P0_3DPerformance, out var p0Clocks))
                {
                    result["error"] = "P0 performance state is unavailable.";
                    return result;
                }

                var coreEntry = p0Clocks.FirstOrDefault(c =>
                                    c.DomainId == PublicClockDomain.Graphics && c.IsEditable)
                                ?? p0Clocks.FirstOrDefault(c =>
                                    c.DomainId == PublicClockDomain.Graphics);
                var memoryEntry = p0Clocks.FirstOrDefault(c =>
                                      c.DomainId == PublicClockDomain.Memory && c.IsEditable)
                                  ?? p0Clocks.FirstOrDefault(c =>
                                      c.DomainId == PublicClockDomain.Memory);

                if (coreEntry == null || memoryEntry == null)
                {
                    result["error"] = "Graphics/memory P0 clock entries are unavailable.";
                    return result;
                }

                result["coreEditable"] = coreEntry.IsEditable;
                result["coreOffsetMhz"] = coreEntry.FrequencyDeltaInkHz.DeltaValue / 1000;
                var coreRange = coreEntry.FrequencyDeltaInkHz.DeltaRange;
                result["coreDriverRangeMhz"] = new Dictionary<string, object?>
                {
                    ["min"] = coreRange.Minimum / 1000,
                    ["max"] = coreRange.Maximum / 1000
                };

                result["memoryEditable"] = memoryEntry.IsEditable;
                result["memoryOffsetMhz"] = memoryEntry.FrequencyDeltaInkHz.DeltaValue / 1000;
                var memoryRange = memoryEntry.FrequencyDeltaInkHz.DeltaRange;
                result["memoryDriverRangeMhz"] = new Dictionary<string, object?>
                {
                    ["min"] = memoryRange.Minimum / 1000,
                    ["max"] = memoryRange.Maximum / 1000
                };
            }
            catch (Exception ex)
            {
                result["error"] = ex.Message;
                InvalidateGpuLocked();
                result["nvapiInitialized"] = _internalGpu != null;
                Logger.Warn("GPU OC: diagnostics read failed.", ex);
            }
        }

        return result;
    }

    private static IPerformanceStates20VoltageEntry[] GetP0BaseVoltages(IPerformanceStates20Info states)
    {
        try
        {
            if (states.Voltages != null &&
                states.Voltages.TryGetValue(PerformanceStateId.P0_3DPerformance, out var entries) &&
                entries != null)
            {
                return entries;
            }
        }
        catch
        {
            // A driver that does not expose voltage entries must not break clock diagnostics.
        }

        return Array.Empty<IPerformanceStates20VoltageEntry>();
    }

    private static void AddVoltageDiagnostics(
        Dictionary<string, object?> result,
        IPerformanceStates20Info states)
    {
        try
        {
            var baseVoltages = GetP0BaseVoltages(states);
            var generalVoltages = states.GeneralVoltages ?? Array.Empty<IPerformanceStates20VoltageEntry>();

            var baseOverrides = baseVoltages.Any(entry =>
                entry.IsEditable && entry.ValueDeltaInMicroVolt.DeltaValue != 0);
            var generalOverrides = generalVoltages.Any(entry =>
                entry.IsEditable && entry.ValueDeltaInMicroVolt.DeltaValue != 0);

            result["baseVoltageCount"] = baseVoltages.Length;
            result["generalVoltageCount"] = generalVoltages.Length;
            result["voltageOverridesDetected"] = baseOverrides || generalOverrides;
            result["baseVoltages"] = baseVoltages.Select(entry => new Dictionary<string, object?>
            {
                ["domain"] = entry.DomainId.ToString(),
                ["editable"] = entry.IsEditable,
                ["valueMv"] = Math.Round(entry.ValueInMicroVolt / 1000.0, 1),
                ["deltaMv"] = Math.Round(entry.ValueDeltaInMicroVolt.DeltaValue / 1000.0, 1),
                ["deltaMinMv"] = Math.Round(entry.ValueDeltaInMicroVolt.DeltaRange.Minimum / 1000.0, 1),
                ["deltaMaxMv"] = Math.Round(entry.ValueDeltaInMicroVolt.DeltaRange.Maximum / 1000.0, 1)
            }).ToList();
        }
        catch (Exception ex)
        {
            result["voltageReadError"] = ex.Message;
        }
    }

    private static bool HasVoltageOverrides(IPerformanceStates20Info states)
    {
        try
        {
            var baseVoltages = GetP0BaseVoltages(states);
            var generalVoltages = states.GeneralVoltages ?? Array.Empty<IPerformanceStates20VoltageEntry>();

            return baseVoltages.Any(entry =>
                       entry.IsEditable && entry.ValueDeltaInMicroVolt.DeltaValue != 0) ||
                   generalVoltages.Any(entry =>
                       entry.IsEditable && entry.ValueDeltaInMicroVolt.DeltaValue != 0);
        }
        catch
        {
            return false;
        }
    }

    public async Task<Dictionary<string, object?>> GetDiagnosticsSnapshotAsync(
        CancellationToken cancellationToken = default)
    {
        var result = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["offsets"] = GetOffsetDiagnostics()
        };

        try
        {
            var telemetry = await GetNvmlTelemetryAsync(cancellationToken).ConfigureAwait(false);
            result["nvml"] = new Dictionary<string, object?>
            {
                ["name"] = telemetry.Name,
                ["architecture"] = telemetry.Architecture,
                ["coreTemperatureC"] = telemetry.CoreTemp,
                ["gpuLoadPercent"] = telemetry.GpuLoad,
                ["vramUsedMb"] = telemetry.VramUsedMb,
                ["vramTotalMb"] = telemetry.VramTotalMb,
                ["pState"] = telemetry.PState,
                ["currentCoreClockMhz"] = telemetry.CurrentCoreClock,
                ["currentMemoryClockMhz"] = telemetry.CurrentMemoryClock,
                ["powerDrawW"] = telemetry.PowerDrawW,
                ["minPowerLimitW"] = telemetry.MinPowerLimitW,
                ["maxPowerLimitW"] = telemetry.MaxPowerLimitW,
                ["enforcedPowerLimitW"] = telemetry.EnforcedPowerLimitW
            };

            var driverVersion = GetNvmlDriverVersion();
            if (!string.IsNullOrWhiteSpace(driverVersion))
                result["nvmlDriverVersion"] = driverVersion;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            result["nvmlError"] = ex.Message;
            Logger.Warn("NVML: diagnostics telemetry failed.", ex);
        }

        return result;
    }

    private string? GetNvmlDriverVersion()
    {
        if (SimulationRuntime.IsActive)
            return "566.36 (SIM)";

        lock (_gate)
        {
            if (_disposed || !_nvmlInitialized) return null;

            try
            {
                var version = new StringBuilder(80);
                return NativeNvml.SystemGetDriverVersion(version, (uint)version.Capacity) == NvmlReturn.Success
                    ? version.ToString()
                    : null;
            }
            catch
            {
                return null;
            }
        }
    }

    public int SetClocks(int core, int memory) => TrySetClocks(core, memory, out _) ? 1 : 0;

    /// <summary>
    /// Applies the offsets to P0 and verifies the result by reading it back.
    ///
    /// Blackwell-class drivers reject a full Get -> modify -> Set round trip with
    /// NVAPI_NOT_SUPPORTED. The request is therefore built as one P-state with one clock entry
    /// per call (Graphics and Memory separately) and the editable bit set, which is the shape
    /// the driver accepts.
    /// </summary>
    public bool TrySetClocks(int core, int memory, out string? error, string source = "manual")
    {
        if (!IsClockManagementEnabled())
        {
            error = Loc.Get("NH_GpuErrClockMgmtOff");
            return false;
        }

        return TrySetClocksCore(core, memory, out error, source);
    }

    private bool TrySetClocksCore(int core, int memory, out string? error, string source)
    {
        error = null;

        if (core < MinCoreOffset || core > MaxCoreOffset)
        {
            error = Loc.Format("NH_GpuErrCoreRange", core, MinCoreOffset, MaxCoreOffset);
            return false;
        }

        if (memory < MinMemoryOffset || memory > MaxMemoryOffset)
        {
            error = Loc.Format("NH_GpuErrMemRange", memory, MinMemoryOffset, MaxMemoryOffset);
            return false;
        }

        lock (_gate)
        {
            if (_disposed)
            {
                error = Loc.Get("NH_GpuErrDisposed");
                return false;
            }

            if (SimulationRuntime.ActiveBackend is { } sim)
            {
                if (!sim.TrySetGpuClocks(core, memory, source, out error))
                    return false;
                SettingsManager.Save(LastAppliedCoreKey, core);
                SettingsManager.Save(LastAppliedMemoryKey, memory);
                return true;
            }

            // An asleep dGPU is never woken by a write, not even an explicit APPLY. The user is
            // told to retry once the GPU is actually in use.
            if (!CanAttemptGpuAccessLocked())
            {
                error = Loc.Get("NH_GpuErrSleeping");
                return false;
            }

            for (var attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    if (_internalGpu == null) InitializeNvAPI();

                    if (_internalGpu == null)
                    {
                        MarkGpuSleepingLocked();
                        error = Loc.Get("NH_GpuErrNvapiUnavailable");
                        return false;
                    }

                    var states = GPUApi.GetPerformanceStates20(_internalGpu.Handle);
                    if (!states.IsEditable)
                    {
                        error = Loc.Get("NH_GpuErrPStatesReadOnly");
                        return false;
                    }

                    if (HasVoltageOverrides(states) &&
                        DateTime.UtcNow - _lastVoltageWarning > TimeSpan.FromMinutes(5))
                    {
                        Logger.Warn(
                            $"GPU OC: {source}: an external voltage/frequency override is present. " +
                            "N-Helper writes only P0 clock deltas and cannot guarantee that the external curve is preserved.");
                        _lastVoltageWarning = DateTime.UtcNow;
                    }

                    if (!states.Clocks.TryGetValue(PerformanceStateId.P0_3DPerformance, out var p0Clocks))
                    {
                        error = Loc.Get("NH_GpuErrP0Unavailable");
                        return false;
                    }

                    var coreEntry = p0Clocks.FirstOrDefault(c =>
                        c.DomainId == PublicClockDomain.Graphics && c.IsEditable);
                    var memoryEntry = p0Clocks.FirstOrDefault(c =>
                        c.DomainId == PublicClockDomain.Memory && c.IsEditable);

                    if (coreEntry == null || memoryEntry == null)
                    {
                        error = Loc.Get("NH_GpuErrEntriesUnavailable");
                        return false;
                    }

                    var currentCore = coreEntry.FrequencyDeltaInkHz.DeltaValue / 1000;
                    var currentMemory = memoryEntry.FrequencyDeltaInkHz.DeltaValue / 1000;
                    if (currentCore == core && currentMemory == memory)
                    {
                        if (core == 0 && memory == 0)
                            RecordAppliedOffsets(0, 0);
                        return true; // idempotent
                    }

                    var coreRange = coreEntry.FrequencyDeltaInkHz.DeltaRange;
                    var memoryRange = memoryEntry.FrequencyDeltaInkHz.DeltaRange;
                    if (!IsWithinRange(core * 1000, coreRange.Minimum, coreRange.Maximum))
                    {
                        error = Loc.Format("NH_GpuErrCoreDriverRange", core, coreRange.Minimum / 1000, coreRange.Maximum / 1000);
                        return false;
                    }

                    if (!IsWithinRange(memory * 1000, memoryRange.Minimum, memoryRange.Maximum))
                    {
                        error = Loc.Format("NH_GpuErrMemDriverRange", memory, memoryRange.Minimum / 1000, memoryRange.Maximum / 1000);
                        return false;
                    }

                    // Blackwell-class drivers (notably the 596.x branch) reject a full
                    // Get -> modify -> Set round trip with NVAPI_NOT_SUPPORTED, even when
                    // only one field changed. Send a sparse request instead: one P-state,
                    // one clock entry, one editable flag. Split core and memory into two
                    // independent calls so one domain cannot poison the other's packet.
                    if (core != currentCore)
                        ApplyClockDomainLocked(_internalGpu.Handle, PerformanceStateId.P0_3DPerformance,
                            PublicClockDomain.Graphics, core * 1000);

                    if (memory != currentMemory)
                        ApplyClockDomainLocked(_internalGpu.Handle, PerformanceStateId.P0_3DPerformance,
                            PublicClockDomain.Memory, memory * 1000);

                    if (TryGetClocks(out var appliedCore, out var appliedMemory, out var readError) &&
                        appliedCore == core && appliedMemory == memory)
                    {
                        RecordAppliedOffsets(core, memory);
                        MarkGpuAwakeLocked();
                        Logger.Info(
                            $"GPU OC: {source}: applied core {currentCore:+#;-#;0} -> {core:+#;-#;0} MHz, " +
                            $"memory {currentMemory:+#;-#;0} -> {memory:+#;-#;0} MHz.");
                        return true;
                    }

                    error = readError == null
                        ? Loc.Format("NH_GpuErrNotRetained", core, memory, appliedCore, appliedMemory)
                        : Loc.Format("NH_GpuErrNotRetainedDetail", core, memory, appliedCore, appliedMemory, readError);
                    return false;
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    InvalidateGpuLocked();

                    if (attempt == 0)
                    {
                        // A sleeping/reset GPU leaves a stale NVAPI handle. Rebuild it and retry
                        // once, but never re-initialize against a device that is still in D3.
                        MarkGpuSleepingLocked();
                        if (!CanAttemptGpuAccessLocked())
                            return false;

                        InitializeNvAPI();
                        continue;
                    }

                    MarkGpuSleepingLocked();
                    Logger.Warn("GPU OC: failed to apply offsets.", ex);
                }
            }

            return false;
        }
    }

    private static void RecordAppliedOffsets(int core, int memory)
    {
        // 0/0 means N-Helper no longer has an offset of its own to clean up.
        if (core == 0 && memory == 0)
        {
            SettingsManager.Delete(LastAppliedCoreKey);
            SettingsManager.Delete(LastAppliedMemoryKey);
            CrashGuard.MarkClean(TuningDomains.GpuOc);
            return;
        }

        SettingsManager.Save(LastAppliedCoreKey, core);
        SettingsManager.Save(LastAppliedMemoryKey, memory);
    }

    /// <summary>
    /// True when N-Helper has a record of applying a non-zero offset that may still be active.
    /// Used by the dashboard when clock management is switched off.
    /// </summary>
    public bool HasOwnedOffsets() => TryGetAppliedOffsets(out _, out _);

    /// <summary>
    /// Returns the last offsets N-Helper wrote, if it still owns a non-zero offset.
    /// </summary>
    public bool TryGetAppliedOffsets(out int core, out int memory)
    {
        core = SettingsManager.Get(LastAppliedCoreKey, int.MinValue);
        memory = SettingsManager.Get(LastAppliedMemoryKey, int.MinValue);
        return core != int.MinValue && memory != int.MinValue && (core != 0 || memory != 0);
    }

    /// <summary>
    /// Clears the offsets N-Helper applied, but only when the GPU still reports exactly those
    /// values. If another tool changed them, they are left alone.
    /// </summary>
    public bool TryClearAppliedOffsets(out string message) =>
        TryClearAppliedOffsetsCore(
            out message,
            () => TryGetAppliedOffsets(out var c, out var m) ? (true, c, m) : (false, 0, 0),
            () => TryGetClocks(out var cc, out var cm, out var err) ? (true, cc, cm, err) : (false, 0, 0, err),
            () => (TrySetClocksCore(0, 0, out var err, "disable-clear"), err),
            () => CrashGuard.MarkClean(TuningDomains.GpuOc));

    internal static bool TryClearAppliedOffsetsCore(
        out string message,
        Func<(bool Found, int Core, int Memory)> getApplied,
        Func<(bool Ok, int Core, int Memory, string? Error)> getClocks,
        Func<(bool Ok, string? Error)> clearClocks,
        Action markClean)
    {
        var (found, core, memory) = getApplied();
        if (!found)
        {
            message = Loc.Get("NH_GpuClearNoRecord");
            return false;
        }

        var (readOk, currentCore, currentMemory, readError) = getClocks();
        if (!readOk)
        {
            message = Loc.Format("NH_GpuClearReadFailed", readError ?? "");
            return false;
        }

        if (currentCore != core || currentMemory != memory)
        {
            message = Loc.Format(
                "NH_GpuClearModifiedExternally",
                FormatOffset(currentCore),
                FormatOffset(currentMemory),
                FormatOffset(core),
                FormatOffset(memory));
            return false;
        }

        var (clearOk, error) = clearClocks();
        if (!clearOk)
        {
            message = Loc.Format("NH_GpuClearFailed", error ?? "");
            return false;
        }

        markClean();
        message = Loc.Get("NH_GpuClearedOk");
        return true;
    }

    /// <summary>
    /// Sends a single-domain P0 offset using the sparse request shape that Blackwell-class
    /// drivers accept. A full Get -> modify -> Set round trip (all clocks, the Video entry, or
    /// both domains in one packet) is rejected with NVAPI_NOT_SUPPORTED on those drivers even
    /// though Get succeeds. The driver wants numPstates=1, numClocks=1, numBaseVoltages=0 and
    /// the editable bit set on both the P-state and the clock entry.
    /// </summary>
    private static void ApplyClockDomainLocked(
        PhysicalGPUHandle gpuHandle,
        PerformanceStateId stateId,
        PublicClockDomain domain,
        int deltaKhz)
    {
        var entry = new PerformanceStates20ClockEntryV1(
            domain,
            new PerformanceStates20ParameterDelta(deltaKhz));
        entry = WithEditableFlag(entry);

        var performanceState = new PerformanceStates20InfoV1.PerformanceState20(
            stateId,
            new[] { entry },
            Array.Empty<PerformanceStates20BaseVoltageEntryV1>());
        performanceState = WithEditableFlag(performanceState);

        var request = new PerformanceStates20InfoV1(
            new[] { performanceState },
            clocksCount: 1,
            baseVoltagesCount: 0);

        var wasDirty = CrashGuard.ActiveDirty.HasFlag(TuningDomains.GpuOc);
        if (deltaKhz != 0)
            CrashGuard.MarkActive(TuningDomains.GpuOc);

        try
        {
            GPUApi.SetPerformanceStates20(gpuHandle, request);
        }
        catch
        {
            if (deltaKhz != 0 && !wasDirty)
                CrashGuard.MarkClean(TuningDomains.GpuOc);
            throw;
        }
    }

    private static PerformanceStates20ClockEntryV1 WithEditableFlag(
        PerformanceStates20ClockEntryV1 entry)
    {
        object boxed = entry;
        ClockEntryFlagsField.SetValue(boxed, 1u);
        return (PerformanceStates20ClockEntryV1)boxed;
    }

    private static PerformanceStates20InfoV1.PerformanceState20 WithEditableFlag(
        PerformanceStates20InfoV1.PerformanceState20 state)
    {
        object boxed = state;
        PerformanceStateFlagsField.SetValue(boxed, 1u);
        return (PerformanceStates20InfoV1.PerformanceState20)boxed;
    }

    private static bool IsWithinRange(int value, int minimum, int maximum)
    {
        // Some drivers report an empty 0..0 range; treat that as "no advertised limit".
        if (minimum == 0 && maximum == 0) return true;
        return value >= minimum && value <= maximum;
    }

    private void InvalidateGpuLocked()
    {
        _internalGpu = null;
    }

    public async Task ApplyOnBootAsync(PowerProfile currentProfile)
    {
        if (!IsClockManagementEnabled())
        {
            Logger.Info($"GPU OC: startup: clock management is off; not applying {currentProfile} offsets.");
            return;
        }

        var core = SavedCoreOffset(currentProfile);
        var memory = SavedMemoryOffset(currentProfile);

        // A saved negative only applies while the capability is on; clamp here so turning it off heals
        // the write even though the value is still stored.
        core = ClampOffsets(core, memory, out memory);

        // Management is on, so 0/0 means "stock for this profile" and boot enforces it.
        // The write itself is skipped by TrySetClocks when the driver already reports 0/0.

        // Boot can be slow: the driver may take tens of seconds to expose NVAPI.
        const int maxAttempts = 30;
        const int delayMs = 2000;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            if (_disposed) return;

            // The switch can be turned off from the dashboard while this loop is waiting
            // for a slow driver. Stop immediately instead of writing once it appears.
            if (!IsClockManagementEnabled())
            {
                Logger.Info($"GPU OC: startup: clock management was turned off; abandoning {currentProfile} boot apply.");
                return;
            }

            if (TrySetClocks(core, memory, out var error, "startup"))
            {
                Logger.Info($"GPU OC: startup: {currentProfile} offsets confirmed ({core:+#;-#;0}/{memory:+#;-#;0} MHz).");
                return;
            }

            if (IsGpuSleeping && attempt >= 3)
            {
                // Each retry can power the dGPU up. Leave the profile to the 30-second watchdog,
                // which probes again once per minute while the GPU is asleep.
                Logger.Info($"GPU OC: startup: the dGPU is still asleep; {currentProfile} offsets will apply after it wakes.");
                return;
            }

            if (attempt == 1 || attempt % 5 == 0)
                Logger.Warn($"GPU OC: boot apply {attempt}/{maxAttempts} failed for {currentProfile}: {error}");

            await Task.Delay(delayMs);
        }

        Logger.Error($"GPU OC: could not apply boot profile {currentProfile} after {maxAttempts} attempts.");
    }

    /// <summary>
    /// Reasserts saved GPU thermal target and boost clock cap after cold boot once NVAPI/NVML
    /// is ready. Returns immediately without touching hardware when the profile has neither saved.
    /// </summary>
    public async Task ReassertThermalAndCapOnBootAsync(PowerProfile currentProfile)
    {
        bool needsThermal = GpuThermalTarget.SavedFor(currentProfile) > 0;
        bool needsCap = GpuClockLimit.SavedFor(currentProfile) > 0;
        if (!needsThermal && !needsCap)
            return;

        const int maxAttempts = 30;
        const int delayMs = 2000;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            if (_disposed) return;

            bool ready = (needsThermal && GpuThermalTarget.Read() != null)
                      || (needsCap && GpuClockLimit.CurrentCapMhz() != null);
            if (ready)
            {
                if (needsThermal) GpuThermalTarget.Reassert(currentProfile);
                if (needsCap) GpuClockLimit.Reassert(currentProfile);
                return;
            }

            if ((IsGpuSleeping || GpuPowerState.IsAsleep) && attempt >= 3)
            {
                Logger.Info($"GPU tuning: startup: the dGPU is still asleep; {currentProfile} thermal/cap will apply after it wakes.");
                return;
            }

            await Task.Delay(delayMs).ConfigureAwait(false);
        }

        Logger.Warn($"GPU tuning: could not reassert thermal/cap for {currentProfile} after {maxAttempts} attempts.");
    }

    /// <summary>
    /// Idempotent D3-safe watchdog used after resume and on a 30-second timer.
    /// Runs whenever clock management is enabled OR N-Helper still owns a non-zero offset
    /// (so a deferred 0/0 stock reset after unplugging/switching while the dGPU slept in D3
    /// is applied once the dGPU wakes). Never wakes a D3-sleeping dGPU.
    /// </summary>
    public Task<GpuClockEnsureResult> EnsureClocksAppliedAsync(PowerProfile profile)
    {
        if (_disposed)
            return Task.FromResult(GpuClockEnsureResult.Skipped);

        return EnsureClocksAppliedCoreAsync(
            profile,
            isClockManagementEnabled: IsClockManagementEnabled,
            hasOwnedOffsets: HasOwnedOffsets,
            savedCoreOffset: SavedCoreOffset,
            savedMemoryOffset: SavedMemoryOffset,
            clampOffsets: (core, memory) =>
            {
                var clampedCore = ClampOffsets(core, memory, out var clampedMemory);
                return (clampedCore, clampedMemory);
            },
            isGpuSleeping: () => IsGpuSleeping,
            tryGetClocks: () => TryGetClocks(out var c, out var m, out var err) ? (true, c, m, err) : (false, 0, 0, err),
            trySetClocks: (c, m, source) => (TrySetClocksCore(c, m, out var err, source), err),
            clearOwnedRecord: () => RecordAppliedOffsets(0, 0),
            runOffThread: true);
    }

    internal static Task<GpuClockEnsureResult> EnsureClocksAppliedCoreAsync(
        PowerProfile profile,
        Func<bool> isClockManagementEnabled,
        Func<bool> hasOwnedOffsets,
        Func<PowerProfile, int> savedCoreOffset,
        Func<PowerProfile, int> savedMemoryOffset,
        Func<int, int, (int Core, int Memory)> clampOffsets,
        Func<bool> isGpuSleeping,
        Func<(bool Ok, int Core, int Memory, string? Error)> tryGetClocks,
        Func<int, int, string, (bool Ok, string? Error)> trySetClocks,
        Action clearOwnedRecord,
        bool runOffThread = false)
    {
        bool managingClocks = isClockManagementEnabled();
        bool ownsOffsets = hasOwnedOffsets();

        if (!managingClocks && !ownsOffsets)
            return Task.FromResult(GpuClockEnsureResult.NotNeeded);

        int core = 0;
        int memory = 0;
        if (managingClocks)
        {
            (core, memory) = clampOffsets(savedCoreOffset(profile), savedMemoryOffset(profile));
        }

        // Nothing to enforce: the profile is stock and N-Helper does not own an offset from an
        // earlier AC profile or a manual apply. The only thing a probe could achieve here is to
        // wake a sleeping dGPU, so skip it entirely.
        if (core == 0 && memory == 0 && !ownsOffsets)
            return Task.FromResult(GpuClockEnsureResult.NotNeeded);

        // Strictly honor D3 sleep before invoking any NVAPI read/write.
        if (isGpuSleeping())
            return Task.FromResult(GpuClockEnsureResult.Skipped);

        GpuClockEnsureResult Execute()
        {
            if (isGpuSleeping())
                return GpuClockEnsureResult.Skipped;

            var (readOk, currentCore, currentMemory, _) = tryGetClocks();
            if (!readOk)
            {
                return isGpuSleeping()
                    ? GpuClockEnsureResult.Skipped
                    : GpuClockEnsureResult.NvapiError;
            }

            if (currentCore == core && currentMemory == memory)
            {
                if (core == 0 && memory == 0 && ownsOffsets)
                    clearOwnedRecord();
                return GpuClockEnsureResult.Applied;
            }

            string source = managingClocks ? "watchdog" : "watchdog-reset";
            Logger.Warn($"GPU OC: {source}: offsets drifted from {core:+#;-#;0}/{memory:+#;-#;0} " +
                        $"to {currentCore:+#;-#;0}/{currentMemory:+#;-#;0}; reapplying.");
            var (writeOk, error) = trySetClocks(core, memory, source);
            if (writeOk)
                return GpuClockEnsureResult.Applied;

            if (isGpuSleeping())
                return GpuClockEnsureResult.Skipped;

            Logger.Warn($"GPU OC: watchdog re-apply failed: {error}");
            return GpuClockEnsureResult.NvapiError;
        }

        return runOffThread ? Task.Run(Execute) : Task.FromResult(Execute());
    }

    public async Task<int> ApplyPowerProfileOcAsync(
        PowerProfile profile,
        bool allowStockReset = false,
        string source = "profile")
    {
        if (!IsClockManagementEnabled())
        {
            Logger.Info($"GPU OC: {source}: clock management is off; not applying {profile} offsets.");
            return 1;
        }

        var coreOffset = SavedCoreOffset(profile);
        var memoryOffset = SavedMemoryOffset(profile);

        coreOffset = ClampOffsets(coreOffset, memoryOffset, out memoryOffset);

        // When the ownership switch is on, 0/0 means "this profile is stock". Automatic paths
        // still pass allowStockReset: false so a stock profile does not fight a manual offset
        // unless the caller is an explicit profile change (click/hotkey/APPLY/RESET).
        if (!allowStockReset && coreOffset == 0 && memoryOffset == 0)
        {
            Logger.Info($"GPU OC: {source}: {profile} is stock (0/0); leaving current offsets untouched.");
            return 1;
        }

        return await Task.Run(() =>
        {
            var applied = TrySetClocks(coreOffset, memoryOffset, out var error, source);

            if (!applied)
            {
                if (IsGpuSleeping)
                {
                    // Unplugging while the dGPU is in D3 is common. The reset is not lost: the
                    // watchdog applies it once the GPU is next awake, but say so instead of
                    // silently leaving an AC overclock in place on battery.
                    Logger.Info($"GPU OC: {source}: the dGPU is asleep; " +
                                $"{coreOffset:+#;-#;0}/{memoryOffset:+#;-#;0} MHz will apply when it wakes.");
                }
                else if (error != null)
                {
                    Logger.Warn($"GPU OC: {source}: applying " +
                                $"{coreOffset:+#;-#;0}/{memoryOffset:+#;-#;0} MHz failed: {error}");
                }
            }

            return applied ? 1 : 0;
        });
    }

    // GPU offsets are opt-in. A profile only changes the firmware power/thermal mode;
    // it must not assume that a universal overclock (or underclock) is stable on every VBIOS.
    public int GetDefaultCore(PowerProfile profile) => 0;

    public int GetDefaultMemory(PowerProfile profile) => 0;

    public void SaveCustomProfileOc(PowerProfile profile, int core, int memory)
    {
        SaveCoreOffset(profile, core);
        SaveMemoryOffset(profile, memory);
    }

    public async Task ResetProfileToDefaultsAsync(PowerProfile profile, string source = "reset")
    {
        SaveCoreOffset(profile, GetDefaultCore(profile));
        SaveMemoryOffset(profile, GetDefaultMemory(profile));
        await ApplyPowerProfileOcAsync(profile, allowStockReset: true, source: source);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;

            if (!SimulationRuntime.IsActive)
            {
                try { NVIDIA.Unload(); } catch { }
                if (_nvmlInitialized)
                {
                    try { NativeNvml.Shutdown(); } catch { }
                }
            }
            _internalGpu = null;
            _nvmlInitialized = false;
            _nvmlDeviceHandle = IntPtr.Zero;
        }
    }

    public class GpuTelemetry
    {
        public string Name { get; set; } = "Unknown";
        public string Architecture { get; set; } = "Unknown";
        public bool HasData { get; set; }
        public int CoreTemp { get; set; }
        public int GpuLoad { get; set; }
        public int VramUsedMb { get; set; }
        public int VramTotalMb { get; set; }
        public string PState { get; set; } = "Unknown";
        public int CurrentCoreClock { get; set; }
        public int CurrentMemoryClock { get; set; }
        public double PowerDrawW { get; set; }
        public double MinPowerLimitW { get; set; }
        public double MaxPowerLimitW { get; set; }
        public double EnforcedPowerLimitW { get; set; }
    }

    public async Task<GpuTelemetry> GetNvmlTelemetryAsync(CancellationToken cancellationToken = default)
    {
        if (SimulationRuntime.ActiveBackend is { } sim)
            return sim.ReadSimulatedGpuTelemetry();

        var telemetry = new GpuTelemetry();

        return await Task.Run(() =>
        {
            lock (_gate)
            {
                if (_disposed) return telemetry;

                // Reading NVML powers the rail back up. A device in D3 is reported as "no data"
                // without ever being initialized, so telemetry cannot hold it awake.
                if (!CanAttemptGpuAccessLocked())
                    return telemetry;

                if (_nvmlDeviceHandle == IntPtr.Zero)
                {
                    if (!_nvmlInitialized) InitializeNvmlLocked();

                    // A previous init succeeded but the handle was lost (sleep/driver reset).
                    if (_nvmlDeviceHandle == IntPtr.Zero &&
                        DateTime.UtcNow - _lastNvmlReset > TimeSpan.FromSeconds(30))
                    {
                        ResetNvmlLocked();
                        InitializeNvmlLocked();
                    }
                }

                if (_nvmlDeviceHandle == IntPtr.Zero)
                {
                    MarkGpuSleepingLocked();
                    return telemetry;
                }

                var anySuccess = false;

                try
                {
                    var nameBuilder = new StringBuilder(96);
                    if (NativeNvml.DeviceGetName(_nvmlDeviceHandle, nameBuilder, 96) == NvmlReturn.Success)
                    {
                        telemetry.Name = nameBuilder.ToString();
                        anySuccess = true;
                    }

                    telemetry.Architecture = _cachedArchName;

                    if (NativeNvml.DeviceGetTemperature(_nvmlDeviceHandle, NvmlTemperatureSensors.Gpu, out var temp) == NvmlReturn.Success)
                    {
                        telemetry.CoreTemp = (int)temp;
                        anySuccess = true;
                    }

                    if (NativeNvml.DeviceGetUtilizationRates(_nvmlDeviceHandle, out var util) == NvmlReturn.Success)
                    {
                        telemetry.GpuLoad = (int)util.Gpu;
                        anySuccess = true;
                    }

                    if (NativeNvml.DeviceGetMemoryInfo(_nvmlDeviceHandle, out var memory) == NvmlReturn.Success)
                    {
                        telemetry.VramUsedMb = (int)(memory.Used / (1024 * 1024));
                        telemetry.VramTotalMb = (int)(memory.Total / (1024 * 1024));
                        anySuccess = true;
                    }

                    if (NativeNvml.DeviceGetPerformanceState(_nvmlDeviceHandle, out var pState) == NvmlReturn.Success)
                    {
                        telemetry.PState = pState.ToString().Replace("Pstate", "P");
                        anySuccess = true;
                    }

                    if (NativeNvml.DeviceGetClockInfo(_nvmlDeviceHandle, NvmlClockType.Graphics, out var coreClock) == NvmlReturn.Success)
                    {
                        telemetry.CurrentCoreClock = (int)coreClock;
                        anySuccess = true;
                    }

                    if (NativeNvml.DeviceGetClockInfo(_nvmlDeviceHandle, NvmlClockType.Mem, out var memClock) == NvmlReturn.Success)
                    {
                        telemetry.CurrentMemoryClock = (int)memClock;
                        anySuccess = true;
                    }

                    if (NativeNvml.DeviceGetPowerUsage(_nvmlDeviceHandle, out var powerDraw) == NvmlReturn.Success)
                    {
                        telemetry.PowerDrawW = Math.Round(powerDraw / 1000.0, 1);
                        anySuccess = true;
                    }

                    if (NativeNvml.DeviceGetEnforcedPowerLimit(_nvmlDeviceHandle, out var enforced) == NvmlReturn.Success)
                    {
                        telemetry.EnforcedPowerLimitW = Math.Round(enforced / 1000.0, 1);
                        anySuccess = true;
                    }

                    if (NativeNvml.DeviceGetPowerManagementLimitConstraints(_nvmlDeviceHandle, out var minLimit, out var maxLimit) == NvmlReturn.Success)
                    {
                        telemetry.MinPowerLimitW = Math.Round(minLimit / 1000.0, 1);
                        telemetry.MaxPowerLimitW = Math.Round(maxLimit / 1000.0, 1);
                        anySuccess = true;
                    }
                }
                catch (Exception ex)
                {
                    if (_nvmlConsecutiveFailures == 0)
                        Logger.Warn("NVML: telemetry read failed; will retry.", ex);
                }

                if (anySuccess)
                {
                    _nvmlConsecutiveFailures = 0;
                    telemetry.HasData = true;
                    MarkGpuAwakeLocked();
                }
                else
                {
                    _nvmlConsecutiveFailures++;
                    MarkGpuSleepingLocked();

                    // Rebuild the NVML handle after ~30 seconds of total failure (e.g. after a
                    // driver reset), but never against a device that is in D3: shutting NVML
                    // down and starting it again would power the rail back up.
                    if (_nvmlConsecutiveFailures >= 15 &&
                        DateTime.UtcNow - _lastNvmlReset > TimeSpan.FromMinutes(1) &&
                        !GpuPowerState.IsAsleep)
                    {
                        ResetNvmlLocked();
                        InitializeNvmlLocked();
                        _nvmlConsecutiveFailures = 0;
                    }
                }

                return telemetry;
            }
        }, cancellationToken);
    }

    #region NVML Native Bindings

    public enum NvmlReturn
    {
        Success = 0,
        Uninitialized = 1,
        InvalidArgument = 2,
        NotSupported = 3,
        NoPermission = 4,
        AlreadyInitialized = 5,
        NotFound = 6
    }

    public enum NvmlDeviceArchitecture
    {
        Kepler = 2, Maxwell = 3, Pascal = 4, Volta = 5,
        Turing = 6, Ampere = 7, Ada = 8, Hopper = 9,
        Blackwell = 10, Rubin = 13
    }

    public enum NvmlClockType { Graphics = 0, Sm = 1, Mem = 2, Video = 3 }
    public enum NvmlTemperatureSensors { Gpu = 0 }
    public enum NvmlPstates
    {
        Pstate0 = 0, Pstate1 = 1, Pstate2 = 2, Pstate3 = 3,
        Pstate4 = 4, Pstate5 = 5, Pstate6 = 6, Pstate7 = 7,
        Pstate8 = 8, Pstate9 = 9, Pstate10 = 10, Pstate11 = 11,
        Pstate12 = 12, Pstate13 = 13, Pstate14 = 14, Pstate15 = 15,
        Unknown = 32
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct NvmlUtilization
    {
        public uint Gpu;
        public uint Memory;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct NvmlMemory
    {
        public ulong Total;
        public ulong Free;
        public ulong Used;
    }

    private static class NativeNvml
    {
        private const string NvmlDll = "nvml.dll";

        [DllImport(NvmlDll, EntryPoint = "nvmlInit_v2")]
        public static extern NvmlReturn Init();

        [DllImport(NvmlDll, EntryPoint = "nvmlShutdown")]
        public static extern NvmlReturn Shutdown();

        [DllImport(NvmlDll, EntryPoint = "nvmlDeviceGetHandleByIndex_v2")]
        public static extern NvmlReturn DeviceGetHandleByIndex(uint index, out IntPtr device);

        [DllImport(NvmlDll, EntryPoint = "nvmlDeviceGetName")]
        public static extern NvmlReturn DeviceGetName(IntPtr device, StringBuilder name, uint length);

        [DllImport(NvmlDll, EntryPoint = "nvmlDeviceGetUtilizationRates")]
        public static extern NvmlReturn DeviceGetUtilizationRates(IntPtr device, out NvmlUtilization utilization);

        [DllImport(NvmlDll, EntryPoint = "nvmlDeviceGetTemperature")]
        public static extern NvmlReturn DeviceGetTemperature(IntPtr device, NvmlTemperatureSensors sensorType, out uint temp);

        [DllImport(NvmlDll, EntryPoint = "nvmlDeviceGetClockInfo")]
        public static extern NvmlReturn DeviceGetClockInfo(IntPtr device, NvmlClockType type, out uint clock);

        [DllImport(NvmlDll, EntryPoint = "nvmlDeviceGetMemoryInfo")]
        public static extern NvmlReturn DeviceGetMemoryInfo(IntPtr device, out NvmlMemory memory);

        [DllImport(NvmlDll, EntryPoint = "nvmlDeviceGetPowerUsage")]
        public static extern NvmlReturn DeviceGetPowerUsage(IntPtr device, out uint power);

        [DllImport(NvmlDll, EntryPoint = "nvmlDeviceGetEnforcedPowerLimit")]
        public static extern NvmlReturn DeviceGetEnforcedPowerLimit(IntPtr device, out uint limit);

        [DllImport(NvmlDll, EntryPoint = "nvmlDeviceGetPowerManagementLimitConstraints")]
        public static extern NvmlReturn DeviceGetPowerManagementLimitConstraints(IntPtr device, out uint minLimit, out uint maxLimit);

        [DllImport(NvmlDll, EntryPoint = "nvmlDeviceGetPerformanceState")]
        public static extern NvmlReturn DeviceGetPerformanceState(IntPtr device, out NvmlPstates pState);

        [DllImport(NvmlDll, EntryPoint = "nvmlDeviceGetArchitecture")]
        public static extern NvmlReturn DeviceGetArchitecture(IntPtr device, out NvmlDeviceArchitecture arch);

        [DllImport(NvmlDll, EntryPoint = "nvmlSystemGetDriverVersion", CharSet = CharSet.Ansi)]
        public static extern NvmlReturn SystemGetDriverVersion(StringBuilder version, uint length);
    }
    #endregion
}
