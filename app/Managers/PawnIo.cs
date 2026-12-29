using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using NHelper.Diagnostics;
using NHelper.Helpers;
using NHelper.Simulation;

namespace NHelper.Managers;

/// <summary>
/// Hardware register access through PawnIO's signed kernel driver (<see href="https://pawnio.eu"/>).
/// Supports both Intel (IntelMSR, IntelMCHBAR) and AMD Ryzen (AMDFamily17, RyzenSMU) unmodified
/// LGPL-2.1 modules from PawnIO.Modules, with an explicit Anti-Cheat Pause gate that closes every
/// device handle immediately so PawnIO.sys can be stopped and unloaded cleanly.
/// </summary>
internal static class PawnIo
{
    private const uint DeviceType = 41394;
    private const uint IoctlLoadBinary = (DeviceType << 16) | (0x821 << 2);
    private const uint IoctlExecute = (DeviceType << 16) | (0x841 << 2);
    private const int FunctionNameLength = 32;
    private const string DevicePath = @"\Device\PawnIO";
    public const string AntiCheatPausedKey = "PawnIoAntiCheatPaused";
    internal static readonly TimeSpan LoadModuleFailureCooldown = TimeSpan.FromSeconds(45);
    internal const int DefaultSmuPollingSuppressMs = 1500;
    private static readonly Func<long> DefaultTickCountMsProvider = static () => Environment.TickCount64;
    private static readonly Func<DateTime> DefaultUtcNowProvider = static () => DateTime.UtcNow;

    internal static Func<long>? TickCountMsProviderForTest { get; set; } = DefaultTickCountMsProvider;
    internal static Func<DateTime>? UtcNowProviderForTest { get; set; } = DefaultUtcNowProvider;

    internal static long CurrentMonotonicMs() => (TickCountMsProviderForTest ?? DefaultTickCountMsProvider)();

    private static readonly object Gate = new();
    private static readonly Channel IntelMsr = new("NHelper.assets.pawnio.IntelMSR.bin", "IntelMSR");
    private static readonly Channel IntelMchbar = new("NHelper.assets.pawnio.IntelMCHBAR.bin", "IntelMCHBAR");
    private static readonly Channel AmdFam17 = new("NHelper.assets.pawnio.AMDFamily17.bin", "AMDFamily17");
    private static readonly Channel RyzenSmu = new("NHelper.assets.pawnio.RyzenSMU.bin", "RyzenSMU");

    private static string? _cpuVendor;
    private static volatile int _installed = -1;
    private static volatile int _antiCheatPaused = -1;
    private static long _suppressSmuPollingUntilTickMs = long.MinValue;
    private static int _activeSmuApplyScopes;
    private static bool _pmTableResolved;
    private static uint? _pmTableVersion;
    private static DateTime _pmTableRetryAfterUtc = DateTime.MinValue;
    private static bool _pmTableBackoffLogged;
    private static int _pmTableConsecutiveFailures;
    private static bool _pmTableSuccessLogged;
    private static int? _lastOpenFailureStatus;
    private static Mutex? _pciMutex;
    private static int _pciMutexInitAttempted;

    static PawnIo()
    {
        AppEvents.SettingsImported += ReloadAntiCheatPausedCache;
    }

    public static bool HasIntelCpu =>
        SimulationRuntime.ActiveBackend is { } sim
            ? sim.Smu.IsIntelCpu
            : string.Equals(GetCpuVendor(), "GenuineIntel", StringComparison.Ordinal);

    public static bool HasAmdCpu =>
        SimulationRuntime.ActiveBackend is { } sim
            ? sim.Smu.IsAmdCpu
            : string.Equals(GetCpuVendor(), "AuthenticAMD", StringComparison.Ordinal);

    /// <summary>
    /// True when the user engaged Anti-Cheat Mode (driver paused/unloaded). While true, N-Helper
    /// never opens \Device\PawnIO and operates 100% driverless via Acer EC WMI.
    /// </summary>
    public static bool IsAntiCheatPaused
    {
        get
        {
            var cached = _antiCheatPaused;
            if (cached >= 0) return cached == 1;

            var fresh = SettingsManager.Get(AntiCheatPausedKey, 0) == 1 ? 1 : 0;
            var prior = Interlocked.CompareExchange(ref _antiCheatPaused, fresh, -1);
            return (prior >= 0 ? prior : fresh) == 1;
        }
    }

    public static void SetAntiCheatPaused(bool paused)
    {
        Interlocked.Exchange(ref _antiCheatPaused, paused ? 1 : 0);
        SettingsManager.Save(AntiCheatPausedKey, paused ? 1 : 0);
        if (paused)
        {
            CloseAllChannels();
            AmdRyzenSmuManager.ResetVerificationCache();
        }
        else
        {
            ResetInstalledCache();
        }
    }

    internal static void ReloadAntiCheatPausedCache() =>
        Interlocked.Exchange(ref _antiCheatPaused, -1);

    internal static void SetAntiCheatPausedCache(bool? overrideState) =>
        Interlocked.Exchange(ref _antiCheatPaused, overrideState switch
        {
            true => 1,
            false => 0,
            null => -1
        });

    public static bool IsInstalled
    {
        get
        {
            if (SimulationRuntime.ActiveBackend is { } sim)
                return sim.Smu.IsPawnIoInstalled;

            var cached = _installed;
            if (cached >= 0) return cached == 1;

            bool found;
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\PawnIO");
                found = key is not null;
            }
            catch
            {
                found = false;
            }

            _installed = found ? 1 : 0;
            return found;
        }
    }

    public static void ResetInstalledCache()
    {
        lock (Gate)
        {
            ResetInstalledCacheLocked();
        }
    }

    private static void ResetInstalledCacheLocked()
    {
        _installed = -1;
        _pmTableResolved = false;
        _pmTableVersion = null;
        _pmTableRetryAfterUtc = DateTime.MinValue;
        _pmTableBackoffLogged = false;
        _pmTableConsecutiveFailures = 0;
        _pmTableSuccessLogged = false;
        _lastOpenFailureStatus = null;
        IntelMsr.ResetBackoff();
        IntelMchbar.ResetBackoff();
        AmdFam17.ResetBackoff();
        RyzenSmu.ResetBackoff();
    }

    /// <summary>Closes every open \Device\PawnIO handle immediately so the kernel driver can unload.</summary>
    public static void CloseAllChannels()
    {
        if (SimulationRuntime.ActiveBackend is { } sim)
        {
            sim.Smu.CloseChannels();
            return;
        }

        lock (Gate)
        {
            IntelMsr.Close();
            IntelMchbar.Close();
            AmdFam17.Close();
            RyzenSmu.Close();
            _installed = -1;
            _pmTableResolved = false;
            _pmTableRetryAfterUtc = DateTime.MinValue;
            _pmTableBackoffLogged = false;
            _pmTableConsecutiveFailures = 0;
            _pmTableSuccessLogged = false;
        }
        AmdRyzenSmuManager.ResetVerificationCache();
    }

    /// <summary>
    /// Probes the current CPU's primary PawnIO channel under <see cref="Gate"/> while
    /// <see cref="IsAntiCheatPaused"/> may still be true so resume logic can confirm the driver
    /// actually loads and responds before persisting <c>PawnIoAntiCheatPaused = 0</c>.
    /// </summary>
    internal static bool VerifyCurrentCpuForResume()
    {
        if (SimulationRuntime.ActiveBackend is { } sim)
            return sim.Smu.IsPawnIoInstalled;

        lock (Gate)
        {
            ResetInstalledCacheLocked();
            if (!IsInstalled) return false;

            Channel? channel = HasIntelCpu ? IntelMsr : (HasAmdCpu ? AmdFam17 : null);
            if (channel is null) return false;

            if (channel.EnsureOpen())
                return true;

            channel.Close();
            return false;
        }
    }

    /// <summary>Whether PawnIO answers on Intel CPUs (legacy Intel PL1/PL2 check).</summary>
    public static bool Answers =>
        SimulationRuntime.ActiveBackend is { } sim
            ? !IsAntiCheatPaused && sim.Smu.IsPawnIoInstalled && sim.Smu.IsIntelCpu
            : !IsAntiCheatPaused && IsInstalled && HasIntelCpu && EnsureChannel(IntelMsr);

    /// <summary>Whether PawnIO answers with AMDFamily17 on AMD Ryzen CPUs.</summary>
    public static bool AnswersAmd =>
        SimulationRuntime.ActiveBackend is { } sim
            ? !IsAntiCheatPaused && sim.Smu.IsPawnIoInstalled && sim.Smu.IsAmdCpu
            : !IsAntiCheatPaused && IsInstalled && HasAmdCpu && EnsureChannel(AmdFam17);

    /// <summary>Whether PawnIO answers with RyzenSMU on AMD Ryzen CPUs.</summary>
    public static bool AnswersRyzenSmu =>
        SimulationRuntime.ActiveBackend is { } sim
            ? !IsAntiCheatPaused && sim.Smu.IsPawnIoInstalled && sim.Smu.IsAmdCpu
            : !IsAntiCheatPaused && IsInstalled && HasAmdCpu && EnsureChannel(RyzenSmu);

    /// <summary>Whether PawnIO is live for the current CPU vendor.</summary>
    public static bool AnswersCurrentCpu => (HasIntelCpu && Answers) || (HasAmdCpu && AnswersAmd);

    /// <summary>Projected UTC timestamp until which Ryzen SMU polling is suppressed.</summary>
    public static DateTime SuppressSmuPollingUntilUtc
    {
        get
        {
            var deadline = Interlocked.Read(ref _suppressSmuPollingUntilTickMs);
            if (deadline == long.MinValue)
                return DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc);

            var nowMs = CurrentMonotonicMs();
            if (deadline <= nowMs)
                return DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc);

            var utcNow = (UtcNowProviderForTest ?? DefaultUtcNowProvider)();
            var remainingMs = (deadline > 0 && nowMs < 0 && deadline > long.MaxValue + nowMs)
                ? double.PositiveInfinity
                : (double)(deadline - nowMs);
            var maxAddMs = (DateTime.MaxValue - utcNow).TotalMilliseconds;
            return remainingMs >= maxAddMs
                ? DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc)
                : DateTime.SpecifyKind(utcNow.AddMilliseconds(remainingMs), DateTimeKind.Utc);
        }
    }

    internal static bool IsSmuPollingSuppressedAtTick(long nowTickMs) =>
        nowTickMs < Interlocked.Read(ref _suppressSmuPollingUntilTickMs);

    /// <summary>
    /// True while an EC power-mode transition silence window or an active AMD SMU apply scope
    /// is in progress so <see cref="ReadRyzenPmTable"/> and SMN Tctl polling yield the SMU bus cleanly.
    /// </summary>
    public static bool IsSmuPollingSuppressed =>
        Volatile.Read(ref _activeSmuApplyScopes) > 0 ||
        IsSmuPollingSuppressedAtTick(CurrentMonotonicMs());

    /// <summary>
    /// Monotonically extends the Ryzen SMU polling silence window by <paramref name="duration"/>
    /// using monotonic tick counts (<see cref="Environment.TickCount64"/>).
    /// </summary>
    public static void SuppressSmuPollingFor(TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero) return;

        var nowMs = CurrentMonotonicMs();
        var totalMs = Math.Ceiling(duration.TotalMilliseconds);
        long targetTickMs;
        if (double.IsNaN(totalMs) || totalMs <= 0)
        {
            return;
        }
        else if (totalMs >= long.MaxValue)
        {
            targetTickMs = long.MaxValue;
        }
        else
        {
            var addMs = Math.Max(1L, (long)totalMs);
            targetTickMs = nowMs > long.MaxValue - addMs
                ? long.MaxValue
                : nowMs + addMs;
        }

        while (true)
        {
            var cur = Interlocked.Read(ref _suppressSmuPollingUntilTickMs);
            if (cur >= targetTickMs) return;
            if (Interlocked.CompareExchange(ref _suppressSmuPollingUntilTickMs, targetTickMs, cur) == cur)
                return;
        }
    }

    /// <summary>
    /// Marks an active AMD SMU apply scope so SMU polling stays suppressed for the entire
    /// apply duration, optionally extending the time-based silence window first.
    /// </summary>
    internal static IDisposable BeginSmuPollingSuppressionScope(TimeSpan? minExtension = null)
    {
        if (minExtension is { } ext && ext > TimeSpan.Zero)
            SuppressSmuPollingFor(ext);

        Interlocked.Increment(ref _activeSmuApplyScopes);
        return new SmuPollingSuppressionScope();
    }

    internal static void ResetSmuPollingSuppressionForTest()
    {
        Interlocked.Exchange(ref _suppressSmuPollingUntilTickMs, long.MinValue);
        Interlocked.Exchange(ref _activeSmuApplyScopes, 0);
        TickCountMsProviderForTest = DefaultTickCountMsProvider;
        UtcNowProviderForTest = DefaultUtcNowProvider;
    }

    private static void DecrementActiveSmuApplyScopes()
    {
        while (true)
        {
            var cur = Volatile.Read(ref _activeSmuApplyScopes);
            if (cur <= 0) return;
            if (Interlocked.CompareExchange(ref _activeSmuApplyScopes, cur - 1, cur) == cur)
                return;
        }
    }

    private sealed class SmuPollingSuppressionScope : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                DecrementActiveSmuApplyScopes();
        }
    }

    // --- Intel calls ---

    public static ulong? ReadMsr(uint register) =>
        SimulationRuntime.ActiveBackend is { } sim
            ? (!IsAntiCheatPaused ? sim.Smu.ReadMsr(register) : null)
            : (HasIntelCpu ? ExecuteSingle(IntelMsr, "ioctl_read_msr", 1, register) : null);

    public static bool WriteMsr(uint register, ulong value) =>
        SimulationRuntime.ActiveBackend is { } sim
            ? (!IsAntiCheatPaused && sim.Smu.WriteMsr(register, value))
            : (HasIntelCpu && ExecuteSingle(IntelMsr, "ioctl_write_msr", 0, register, value) is not null);

    public static ulong? ReadMchbar(ulong offset) =>
        SimulationRuntime.ActiveBackend is { } sim
            ? (!IsAntiCheatPaused ? sim.Smu.ReadMchbar(offset) : null)
            : (HasIntelCpu ? ExecuteSingle(IntelMchbar, "ioctl_read_qword", 1, offset) : null);

    // --- AMD AMDFamily17 calls ---

    public static ulong? ReadAmdMsr(uint register) =>
        SimulationRuntime.ActiveBackend is { } sim
            ? (!IsAntiCheatPaused ? sim.Smu.ReadAmdMsr(register) : null)
            : (HasAmdCpu ? ExecuteSingle(AmdFam17, "ioctl_read_msr", 1, register) : null);

    public static uint? ReadAmdSmn(uint offset)
    {
        if (SimulationRuntime.ActiveBackend is { } sim)
            return !IsAntiCheatPaused ? sim.Smu.ReadAmdSmn(offset) : null;

        if (!HasAmdCpu) return null;
        return WithPciLock(() =>
        {
            var raw = ExecuteSingle(AmdFam17, "ioctl_read_smn", 1, offset);
            return raw is { } v ? (uint)v : (uint?)null;
        });
    }

    // --- AMD RyzenSMU calls ---

    public static int? GetRyzenCodeName()
    {
        if (SimulationRuntime.ActiveBackend is { } sim)
            return !IsAntiCheatPaused ? sim.Smu.GetRyzenCodeName() : null;

        if (!HasAmdCpu) return null;
        var raw = ExecuteSingle(RyzenSmu, "ioctl_get_code_name", 1);
        return raw is { } v ? unchecked((int)v) : null;
    }

    public static uint? GetRyzenSmuVersion()
    {
        if (SimulationRuntime.ActiveBackend is { } sim)
            return !IsAntiCheatPaused ? sim.Smu.GetRyzenSmuVersion() : null;

        if (!HasAmdCpu) return null;
        return WithPciLock(() =>
        {
            var raw = ExecuteSingle(RyzenSmu, "ioctl_get_smu_version", 1);
            return raw is { } v ? (uint)v : (uint?)null;
        });
    }

    public static uint? ReadRyzenSmuRegister(uint address)
    {
        if (SimulationRuntime.ActiveBackend is { } sim)
            return !IsAntiCheatPaused ? sim.Smu.ReadRyzenSmuRegister(address) : null;

        if (!HasAmdCpu) return null;
        var raw = ExecuteSingle(RyzenSmu, "ioctl_read_smu_register", 1, address);
        return raw is { } v ? (uint)v : (uint?)null;
    }

    public static bool WriteRyzenSmuRegister(uint address, uint value)
    {
        if (SimulationRuntime.ActiveBackend is { } sim)
            return !IsAntiCheatPaused && sim.Smu.WriteRyzenSmuRegister(address, value);

        if (!HasAmdCpu) return false;
        return ExecuteSingle(RyzenSmu, "ioctl_write_smu_register", 0, address, value) is not null;
    }

    public static ulong[]? SendRyzenRsmuCommand(uint cmd, ulong arg0 = 0, ulong arg1 = 0, ulong arg2 = 0,
        ulong arg3 = 0, ulong arg4 = 0, ulong arg5 = 0)
    {
        if (SimulationRuntime.ActiveBackend is { } sim)
            return !IsAntiCheatPaused ? sim.Smu.SendRyzenRsmuCommand(cmd, arg0, arg1, arg2, arg3, arg4, arg5) : null;

        if (!HasAmdCpu) return null;
        return WithPciLock(() =>
            ExecuteMulti(RyzenSmu, "ioctl_send_smu_command", 6, cmd, arg0, arg1, arg2, arg3, arg4, arg5),
            timeoutMs: 750);
    }

    /// <summary>Cached PM table version returned by <c>ioctl_resolve_pm_table</c>, or null if unresolved.</summary>
    public static uint? RyzenPmTableVersion
    {
        get
        {
            if (SimulationRuntime.ActiveBackend is { } sim)
                return sim.Smu.RyzenPmTableVersion;

            lock (Gate) return _pmTableVersion;
        }
    }

    internal static bool ShouldAllowRyzenPmTableRead(
        bool hasAmdCpu,
        bool isAntiCheatPaused,
        bool isInstalled,
        bool isSmuPollingSuppressed,
        bool ignorePollingSuppression) =>
        hasAmdCpu &&
        !isAntiCheatPaused &&
        isInstalled &&
        (ignorePollingSuppression || !isSmuPollingSuppressed);

    /// <summary>
    /// Reads the leading 32-bit float values from the AMD Ryzen SMU Power Management (PM) table
    /// via PawnIO RyzenSMU.bin. The first 6 floats (0x00..0x14: STAPM/Fast/Slow limits and values)
    /// are layout-stable across all AMD mobile APU families (Renoir through Strix Point).
    /// Acquires Global\Access_PCI and PawnIo.Gate only around each individual DeviceIoControl
    /// (never across Thread.Sleep) so concurrent SMU/CO writes and telemetry never stall.
    /// Pass <paramref name="ignorePollingSuppression"/> = <see langword="true"/> only from
    /// <see cref="AmdRyzenSmuManager"/> pre-write baseline capture after the EC settle delay has
    /// elapsed; <see cref="IsAntiCheatPaused"/> is always strictly enforced.
    /// </summary>
    public static float[]? ReadRyzenPmTable(int maxFloats = 16, bool ignorePollingSuppression = false)
    {
        bool IsPollingBlocked() => !ignorePollingSuppression && IsSmuPollingSuppressed;

        if (!ShouldAllowRyzenPmTableRead(HasAmdCpu, IsAntiCheatPaused, IsInstalled, IsSmuPollingSuppressed, ignorePollingSuppression))
            return null;

        if (SimulationRuntime.ActiveBackend is { } sim)
            return sim.Smu.ReadRyzenPmTable(maxFloats);

        bool needsResolve;
        lock (Gate)
        {
            if (DateTime.UtcNow < _pmTableRetryAfterUtc) return null;
            if (RyzenSmu.Device is null)
                _pmTableResolved = false;
            needsResolve = !_pmTableResolved;
        }

        if (needsResolve)
        {
            var resolved = WithPciLock(() =>
                ExecuteMultiCore(RyzenSmu, "ioctl_resolve_pm_table", 2, closeOnError: false, logOnError: true),
                timeoutMs: 300);

            if (resolved is null || resolved.Length < 2 || resolved[0] == 0)
            {
                lock (Gate)
                {
                    _pmTableRetryAfterUtc = DateTime.UtcNow.AddSeconds(60);
                    if (!_pmTableBackoffLogged)
                    {
                        _pmTableBackoffLogged = true;
                        Logger.Info("PawnIO: Ryzen PM table resolution unavailable; will retry in 60s.");
                    }
                }
                return null;
            }

            var tableVersion = (uint)resolved[0];
            lock (Gate)
            {
                _pmTableResolved = true;
                _pmTableVersion = tableVersion;
                _pmTableBackoffLogged = false;
                _pmTableConsecutiveFailures = 0;
            }
            Logger.Info($"PawnIO: Ryzen PM table resolved (version=0x{tableVersion:X8}, base=0x{resolved[1]:X}).");

            // Prime the SMU DRAM transfer once, then wait outside all locks.
            _ = WithPciLock(() =>
                ExecuteMultiCore(RyzenSmu, "ioctl_update_pm_table", 0, closeOnError: false, logOnError: false),
                timeoutMs: 250);
            Thread.Sleep(100);
            if (IsAntiCheatPaused || !IsInstalled || IsPollingBlocked()) return null;
        }

        lock (Gate)
        {
            if (!_pmTableResolved) return null;
        }

        // Request SMU to refresh the live PM table buffer (retry once after 100 ms outside locks if busy).
        var updated = WithPciLock(() =>
            ExecuteMultiCore(RyzenSmu, "ioctl_update_pm_table", 0, closeOnError: false, logOnError: false),
            timeoutMs: 250) is not null;

        if (!updated)
        {
            if (IsPollingBlocked()) return null;
            Thread.Sleep(100);
            if (IsAntiCheatPaused || !IsInstalled || IsPollingBlocked()) return null;
            lock (Gate)
            {
                if (!_pmTableResolved) return null;
            }

            updated = WithPciLock(() =>
                ExecuteMultiCore(RyzenSmu, "ioctl_update_pm_table", 0, closeOnError: false, logOnError: false),
                timeoutMs: 250) is not null;
        }

        if (!updated)
        {
            if (IsPollingBlocked()) return null;
            RecordPmTableFailure("updates");
            return null;
        }

        // Read 64 ulong cells (512 bytes / 128 floats — matches G-Helper RyzenSmu buffer).
        var wordsNeeded = Math.Clamp(Math.Max(64, (maxFloats + 1) / 2), 64, 512);
        var words = WithPciLock(() =>
            ExecuteMultiCore(RyzenSmu, "ioctl_read_pm_table", wordsNeeded, closeOnError: false, logOnError: false, allowPartialOutput: true),
            timeoutMs: 250);

        if (words is null || words.Length < 3)
        {
            RecordPmTableFailure("reads");
            return null;
        }

        var floats = new float[words.Length * 2];
        Buffer.BlockCopy(words, 0, floats, 0, words.Length * sizeof(ulong));

        var logFirstSuccess = false;
        lock (Gate)
        {
            _pmTableConsecutiveFailures = 0;
            _pmTableBackoffLogged = false;
            if (!_pmTableSuccessLogged && floats.Length >= 6)
            {
                _pmTableSuccessLogged = true;
                logFirstSuccess = true;
            }
        }

        if (logFirstSuccess)
            Logger.Info($"PawnIO: Ryzen PM table live (STAPM={floats[0]:0.0}W, Slow={floats[4]:0.0}W, Fast={floats[2]:0.0}W).");

        return floats;
    }

    private static void RecordPmTableFailure(string stage)
    {
        lock (Gate)
        {
            if (++_pmTableConsecutiveFailures >= 3)
            {
                _pmTableConsecutiveFailures = 0;
                _pmTableRetryAfterUtc = DateTime.UtcNow.AddSeconds(60);
                if (!_pmTableBackoffLogged)
                {
                    _pmTableBackoffLogged = true;
                    Logger.Info($"PawnIO: Ryzen PM table {stage} failed 3 times; backing off for 60s.");
                }
            }
        }
    }

    /// <summary>
    /// Serializes PCI config-space SMN index/data access with HWiNFO and other monitoring tools
    /// via the standard Global\Access_PCI mutex.
    /// </summary>
    public static T? WithPciLock<T>(Func<T?> action, int timeoutMs = 150)
    {
        if (SimulationRuntime.IsActive)
            return action();

        var mutex = GetOrCreatePciMutex();
        var acquired = false;
        if (mutex is not null)
        {
            try
            {
                acquired = mutex.WaitOne(TimeSpan.FromMilliseconds(Math.Max(50, timeoutMs)));
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
            }
            catch
            {
                return default;
            }

            if (!acquired) return default;
        }

        try
        {
            return action();
        }
        finally
        {
            if (acquired && mutex is not null)
            {
                try { mutex.ReleaseMutex(); }
                catch { }
            }
        }
    }

    private static Mutex? GetOrCreatePciMutex()
    {
        if (Volatile.Read(ref _pciMutexInitAttempted) != 0) return _pciMutex;
        lock (Gate)
        {
            if (Volatile.Read(ref _pciMutexInitAttempted) != 0) return _pciMutex;
            try
            {
                _pciMutex = new Mutex(false, @"Global\Access_PCI");
            }
            catch (Exception ex)
            {
                Logger.Warn("PawnIO: could not open Global\\Access_PCI mutex; proceeding with local lock.", ex);
                _pciMutex = null;
            }
            Volatile.Write(ref _pciMutexInitAttempted, 1);
            return _pciMutex;
        }
    }

    private static bool EnsureChannel(Channel channel)
    {
        lock (Gate)
        {
            if (IsAntiCheatPaused || !IsInstalled) return false;
            return channel.EnsureOpen();
        }
    }

    private static ulong? ExecuteSingle(Channel channel, string function, int outputCells, params ulong[] arguments)
    {
        var result = ExecuteMulti(channel, function, outputCells, arguments);
        if (result is null) return null;
        return outputCells == 0 ? 0UL : (result.Length > 0 ? result[0] : null);
    }

    private static ulong[]? ExecuteMulti(Channel channel, string function, int outputCells, params ulong[] arguments) =>
        ExecuteMultiCore(channel, function, outputCells, closeOnError: true, logOnError: true, allowPartialOutput: false, arguments);

    private static ulong[]? ExecuteMultiCore(
        Channel channel,
        string function,
        int outputCells,
        bool closeOnError = true,
        bool logOnError = true,
        bool allowPartialOutput = false,
        params ulong[] arguments)
    {
        lock (Gate)
        {
            if (IsAntiCheatPaused || !IsInstalled) return null;
            if (!channel.EnsureOpen()) return null;

            var input = new byte[FunctionNameLength + sizeof(ulong) * arguments.Length];
            Encoding.ASCII.GetBytes(function).CopyTo(input, 0);
            for (var i = 0; i < arguments.Length; i++)
                BitConverter.GetBytes(arguments[i]).CopyTo(input, FunctionNameLength + sizeof(ulong) * i);

            var output = outputCells > 0 ? new byte[sizeof(ulong) * outputCells] : null;
            if (!DeviceIoControl(channel.Device!, IoctlExecute, input, input.Length,
                    output, output?.Length ?? 0, out var written, IntPtr.Zero))
            {
                var error = Marshal.GetLastWin32Error();
                if (closeOnError)
                {
                    channel.Close();
                    if (ReferenceEquals(channel, RyzenSmu))
                        _pmTableResolved = false;
                }
                if (logOnError)
                    Logger.Warn($"PawnIO: {channel.Name}.{function} failed (error {error}).");
                return null;
            }

            if (outputCells == 0) return Array.Empty<ulong>();
            if (output is null) return null;
            if (!allowPartialOutput && written < output.Length) return null;

            var cellCount = allowPartialOutput ? written / sizeof(ulong) : outputCells;
            if (cellCount <= 0) return null;

            var cells = new ulong[cellCount];
            for (var i = 0; i < cellCount; i++)
                cells[i] = BitConverter.ToUInt64(output, i * sizeof(ulong));
            return cells;
        }
    }

    private static string GetCpuVendor()
    {
        if (_cpuVendor is not null) return _cpuVendor;

        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            _cpuVendor = key?.GetValue("VendorIdentifier") as string ?? string.Empty;
        }
        catch
        {
            _cpuVendor = string.Empty;
        }

        return _cpuVendor;
    }

    internal static (bool ShouldLogFailure, bool ShouldLogRecovery) RecordOpenAttemptOutcomeLocked(int status, bool opened)
    {
        if (!opened)
        {
            if (_lastOpenFailureStatus != status)
            {
                _lastOpenFailureStatus = status;
                return (true, false);
            }

            return (false, false);
        }

        if (_lastOpenFailureStatus.HasValue)
        {
            _lastOpenFailureStatus = null;
            return (false, true);
        }

        return (false, false);
    }

    internal static (bool ShouldLogFailure, bool ShouldLogRecovery) RecordOpenOutcomeForTest(int status, bool opened)
    {
        lock (Gate) return RecordOpenAttemptOutcomeLocked(status, opened);
    }

    internal static int? LastOpenFailureStatusForTest
    {
        get { lock (Gate) return _lastOpenFailureStatus; }
    }

    private static SafeFileHandle? OpenDevice()
    {
        var name = Native.InitUnicode(DevicePath);
        try
        {
            var attributes = new Native.OBJECT_ATTRIBUTES
            {
                Length = Marshal.SizeOf<Native.OBJECT_ATTRIBUTES>(),
                ObjectName = name
            };

            const uint access = 0xC0000000;
            const uint share = 0x7;
            var status = Native.NtOpenFile(out var rawHandle, access, ref attributes, out _, share, 0);
            if (status < 0 || rawHandle == IntPtr.Zero)
            {
                var (logFailure, _) = RecordOpenAttemptOutcomeLocked(status, opened: false);
                if (logFailure)
                    Logger.Info($"PawnIO: NtOpenFile returned 0x{status:X8}.");
                return null;
            }

            var (_, logRecovery) = RecordOpenAttemptOutcomeLocked(status, opened: true);
            if (logRecovery)
                Logger.Info(@"PawnIO: \Device\PawnIO opened after previous failure.");

            return new SafeFileHandle(rawHandle, ownsHandle: true);
        }
        finally
        {
            Native.FreeUnicode(name);
        }
    }

    internal static bool ShouldSkipLoadRetry(DateTime utcNow, DateTime retryAfterUtc) => utcNow < retryAfterUtc;

    internal struct ChannelLoadBackoff
    {
        public DateTime RetryAfterUtc { get; private set; }
        public bool FailureLogged { get; private set; }

        public readonly bool ShouldSkipRetry(DateTime utcNow) => ShouldSkipLoadRetry(utcNow, RetryAfterUtc);

        public bool RecordFailure(DateTime utcNow)
        {
            RetryAfterUtc = utcNow + LoadModuleFailureCooldown;
            if (FailureLogged) return false;
            FailureLogged = true;
            return true;
        }

        public void Reset()
        {
            RetryAfterUtc = DateTime.MinValue;
            FailureLogged = false;
        }
    }

    private static bool LoadModule(SafeFileHandle device, string resource, string name, bool logOnError = true)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resource);
        if (stream is null)
        {
            if (logOnError)
                Logger.Warn($"PawnIO: the {resource} resource is missing from the build.");
            return false;
        }

        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        var blob = buffer.ToArray();

        if (!DeviceIoControl(device, IoctlLoadBinary, blob, blob.Length, null, 0, out _, IntPtr.Zero))
        {
            if (logOnError)
                Logger.Warn($"PawnIO: the {name} module would not load (error {Marshal.GetLastWin32Error()}).");
            return false;
        }

        return true;
    }

    internal sealed class Channel(string resource, string name)
    {
        private ChannelLoadBackoff _loadBackoff;

        public string Name => name;
        public SafeFileHandle? Device { get; private set; }

        internal bool IsInLoadCooldown(DateTime utcNow) => _loadBackoff.ShouldSkipRetry(utcNow);
        internal bool LoadFailureLogged => _loadBackoff.FailureLogged;
        internal void ResetBackoff() => _loadBackoff.Reset();

        public bool EnsureOpen() =>
            EnsureOpenCore(DateTime.UtcNow, OpenDevice, (handle, logOnError) => LoadModule(handle, resource, name, logOnError));

        internal bool EnsureOpenCore(
            DateTime utcNow,
            Func<SafeFileHandle?> openDevice,
            Func<SafeFileHandle, bool, bool> loadModule)
        {
            if (Device is not null) return true;
            if (_loadBackoff.ShouldSkipRetry(utcNow)) return false;

            var handle = openDevice();
            if (handle is null) return false;

            bool loaded;
            try
            {
                var shouldLog = !_loadBackoff.FailureLogged;
                loaded = loadModule(handle, shouldLog);
            }
            catch
            {
                handle.Dispose();
                _loadBackoff.RecordFailure(utcNow);
                throw;
            }

            if (!loaded)
            {
                handle.Dispose();
                _loadBackoff.RecordFailure(utcNow);
                return false;
            }

            _loadBackoff.Reset();
            Device = handle;
            Logger.Info($"PawnIO: {name} module loaded.");
            return true;
        }

        public void Close()
        {
            Device?.Dispose();
            Device = null;
            _loadBackoff.Reset();
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code,
        byte[]? input, int inputSize, byte[]? output, int outputSize, out int written, IntPtr overlapped);

    private static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct UNICODE_STRING
        {
            public ushort Length;
            public ushort MaximumLength;
            public IntPtr Buffer;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct OBJECT_ATTRIBUTES
        {
            public int Length;
            public IntPtr RootDirectory;
            public IntPtr ObjectName;
            public uint Attributes;
            public IntPtr SecurityDescriptor;
            public IntPtr SecurityQualityOfService;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct IO_STATUS_BLOCK
        {
            public IntPtr Status;
            public IntPtr Information;
        }

        [DllImport("ntdll.dll")]
        public static extern int NtOpenFile(out IntPtr handle, uint access, ref OBJECT_ATTRIBUTES attributes,
            out IO_STATUS_BLOCK status, uint share, uint options);

        public static IntPtr InitUnicode(string text)
        {
            var bytes = Encoding.Unicode.GetBytes(text);
            var buffer = Marshal.AllocHGlobal(bytes.Length + sizeof(char));
            Marshal.Copy(bytes, 0, buffer, bytes.Length);
            Marshal.WriteInt16(buffer, bytes.Length, 0);

            var header = Marshal.AllocHGlobal(Marshal.SizeOf<UNICODE_STRING>());
            Marshal.StructureToPtr(new UNICODE_STRING
            {
                Length = (ushort)bytes.Length,
                MaximumLength = (ushort)(bytes.Length + sizeof(char)),
                Buffer = buffer
            }, header, false);

            return header;
        }

        public static void FreeUnicode(IntPtr header)
        {
            if (header == IntPtr.Zero) return;

            var value = Marshal.PtrToStructure<UNICODE_STRING>(header);
            Marshal.FreeHGlobal(value.Buffer);
            Marshal.FreeHGlobal(header);
        }
    }
}
