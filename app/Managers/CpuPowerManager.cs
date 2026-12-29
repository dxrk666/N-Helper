using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using NHelper.Diagnostics;
using NHelper.Enums;
using NHelper.Simulation;

namespace NHelper.Managers;

/// <summary>
/// Manages Windows power-scheme processor settings:
/// - Processor min/max state (<c>PROCTHROTTLEMIN</c>/<c>PROCTHROTTLEMAX</c>)
/// - Energy Performance Preference (<c>PERFEPP</c> and hybrid <c>PERFEPP1</c>)
/// - Processor Performance Boost Mode (<c>PERFBOOSTMODE</c> and hybrid <c>PERFBOOSTMODE1</c>)
///
/// Prefers direct Win32 <c>powrprof.dll</c> calls with explicit GUIDs, falls back to
/// <c>powercfg.exe</c> with explicit GUIDs on Win32 failure, activates the scheme via
/// <c>PowerSetActiveScheme</c> (with <c>powercfg /setactive</c> fallback), and verifies
/// read-back values on both AC and DC.
/// </summary>
public static class CpuPowerManager
{
    private const string MinSetting = "PROCTHROTTLEMIN";
    private const string MaxSetting = "PROCTHROTTLEMAX";
    private const string BoostSetting = "PERFBOOSTMODE";
    private const string Boost1Setting = "PERFBOOSTMODE1";
    private const string EppSetting = "PERFEPP";
    private const string Epp1Setting = "PERFEPP1";
    private const string MutexName = AppIdentity.PowerCfgMutex;
    private const string BackupPrefix = "CpuPowerBackup";
    private const string BoostBackupPrefix = "CpuBoostBackup";
    private const string EppBackupPrefix = "CpuEppBackup";
    private const string PowerSchemesRegPath = @"SYSTEM\CurrentControlSet\Control\Power\User\PowerSchemes";
    private const string ActiveOverlayAcValueName = "ActiveOverlayAcPowerScheme";
    private const int MinPercent = 0;
    private const int MaxPercent = 100;
    private const uint ErrorFileNotFound = 2;
    private const uint ErrorMoreData = 234;
    private const uint ErrorNoMoreItems = 259;
    private const uint ErrorNotFound = 1168;
    private const uint AccessScheme = 16; // POWER_DATA_ACCESSOR.ACCESS_SCHEME

    private static readonly object RequestGate = new();
    private static readonly object TestBackendGate = new();
    private static readonly Regex SchemeRegex = new(
        @"(?<guid>[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})",
        RegexOptions.Compiled);
    private static readonly Regex HexValueLineRegex = new(
        @"[:：]\s*0x(?<hex>[0-9a-fA-F]+)\s*$",
        RegexOptions.Compiled);
    private static readonly Regex BackupRegex = new(
        @"^" + BackupPrefix + @"_(?<guid>[0-9a-fA-F-]{36})_(?<side>AC|DC)_(?<kind>Min|Max)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex BoostBackupRegex = new(
        @"^" + BoostBackupPrefix + @"_(?<guid>[0-9a-fA-F-]{36})_(?<side>AC|DC)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex EppBackupRegex = new(
        @"^" + EppBackupPrefix + @"_(?<guid>[0-9a-fA-F-]{36})_(?<side>AC|DC)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // Locale-independent Windows processor power-setting GUIDs.
    internal static readonly Guid ProcessorSubgroupGuid = new("54533251-82be-4824-96c1-47b60b740d00");
    internal static readonly Guid EppSettingGuid = new("36687f9e-e3a5-4dbf-b1dc-15eb381c6863");
    internal static readonly Guid Epp1SettingGuid = new("36687f9e-e3a5-4dbf-b1dc-15eb381c6864");
    internal static readonly Guid BoostSettingGuid = new("be337238-0d82-4146-a960-4f3749d470c7");
    internal static readonly Guid Boost1SettingGuid = new("be337238-0d82-4146-a960-4f3749d470c8");

    // Standard Windows Power Plan GUIDs (legacy NitroSense 3.1 operating modes).
    internal static readonly Guid PowerSaverSchemeGuid = new("a1841308-3541-4fab-bc81-f71556f20b4a");
    internal static readonly Guid BalancedSchemeGuid = new("381b4222-f694-41f0-9685-ff5bb260df2e");
    internal static readonly Guid HighPerformanceSchemeGuid = new("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");

    // Windows 11 Modern Standby (S0ix) Power Overlay GUIDs (fallback when classic plans are hidden).
    internal static readonly Guid BetterBatteryOverlayGuid = new("961cc777-2547-4f9d-8174-7d86181b8a7a");
    internal static readonly Guid BalancedOverlayGuid = Guid.Empty;
    internal static readonly Guid BestPerformanceOverlayGuid = new("ded574b5-45a0-4f42-8737-46345c09c238");
    private static readonly Guid MinSettingGuid = new("893dee8e-2bef-41e0-89c6-b55d0929964c");
    private static readonly Guid MaxSettingGuid = new("bc5038f7-23e0-4960-96da-33abaf5935ec");

    private static readonly string[] FallbackBoostModeNames =
    {
        "Disabled",
        "Enabled",
        "Aggressive",
        "Efficient Enabled",
        "Efficient Aggressive",
        "Aggressive At Guaranteed",
        "Efficient Aggressive At Guaranteed"
    };

    private static readonly IPowerSchemeBackend DefaultBackend = new Win32PowerSchemeBackend();
    private static readonly IPowerBackupStore DefaultBackupStore = new SettingsManagerBackupStore();
    private static volatile IPowerSchemeBackend _backend = DefaultBackend;
    private static volatile IPowerBackupStore _backupStore = DefaultBackupStore;
    internal static Func<string?>? ActiveAcOverlayReaderForTest { get; set; }

    internal static IPowerSchemeBackend CreateDefaultBackend() => DefaultBackend;
    internal static IPowerBackupStore CreateDefaultBackupStore() => DefaultBackupStore;

    private static PowerProfile _pendingProfile;
    private static bool _pendingIsOnline;
    private static int _pendingVersion;
    private static long _lastAppliedVersion;

    internal delegate uint PossibleBoostValueReader(IntPtr buffer, ref uint bufferSize);
    internal delegate uint PossibleBoostNameReader(IntPtr buffer, ref uint bufferSize);

    internal interface IPowerSchemeBackend
    {
        uint GetActiveScheme(out Guid schemeGuid);
        uint ReadAcValueIndex(Guid schemeGuid, Guid subGroupGuid, Guid powerSettingGuid, out uint valueIndex);
        uint ReadDcValueIndex(Guid schemeGuid, Guid subGroupGuid, Guid powerSettingGuid, out uint valueIndex);
        uint WriteAcValueIndex(Guid schemeGuid, Guid subGroupGuid, Guid powerSettingGuid, uint valueIndex);
        uint WriteDcValueIndex(Guid schemeGuid, Guid subGroupGuid, Guid powerSettingGuid, uint valueIndex);
        uint SetActiveScheme(Guid schemeGuid);
        (int ExitCode, string StdOut, string StdErr) RunPowerCfg(string arguments);
        IReadOnlyList<Guid> EnumerateSchemes() => Array.Empty<Guid>();
        uint SetActiveOverlayScheme(Guid overlayGuid) => ErrorNotFound;
        uint GetActualOverlayScheme(out Guid overlayGuid) { overlayGuid = Guid.Empty; return ErrorNotFound; }
        uint GetEffectiveOverlayScheme(out Guid overlayGuid) { overlayGuid = Guid.Empty; return ErrorNotFound; }
    }

    internal interface IPowerBackupStore
    {
        string[] GetValueNames();
        int GetInt(string key, int defaultValue);
        bool TrySaveInt(string key, int value);
        void Delete(string key);
    }

    internal sealed class InMemoryPowerBackupStore : IPowerBackupStore
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, int> _values = new(StringComparer.OrdinalIgnoreCase);

        public string[] GetValueNames()
        {
            lock (_gate) return _values.Keys.ToArray();
        }

        public int GetInt(string key, int defaultValue)
        {
            lock (_gate) return _values.TryGetValue(key, out var val) ? val : defaultValue;
        }

        public bool TrySaveInt(string key, int value)
        {
            lock (_gate)
            {
                _values[key] = value;
                return true;
            }
        }

        public void Delete(string key)
        {
            lock (_gate) _values.Remove(key);
        }
    }

    private sealed class SettingsManagerBackupStore : IPowerBackupStore
    {
        public string[] GetValueNames() => SettingsManager.GetValueNames();
        public int GetInt(string key, int defaultValue) => SettingsManager.Get(key, defaultValue);
        public bool TrySaveInt(string key, int value) => SettingsManager.TrySave(key, value);
        public void Delete(string key) => SettingsManager.Delete(key);
    }

    internal sealed class Win32PowerSchemeBackend : IPowerSchemeBackend
    {
        public uint GetActiveScheme(out Guid schemeGuid)
        {
            schemeGuid = Guid.Empty;
            var err = PowerGetActiveScheme(IntPtr.Zero, out var activeGuidPtr);
            if (err != 0 || activeGuidPtr == IntPtr.Zero)
                return err != 0 ? err : 1u;

            try
            {
                schemeGuid = Marshal.PtrToStructure<Guid>(activeGuidPtr);
                return 0;
            }
            finally
            {
                LocalFree(activeGuidPtr);
            }
        }

        public uint ReadAcValueIndex(Guid schemeGuid, Guid subGroupGuid, Guid powerSettingGuid, out uint valueIndex)
        {
            var s = schemeGuid;
            var sub = subGroupGuid;
            var setting = powerSettingGuid;
            return PowerReadACValueIndex(IntPtr.Zero, ref s, ref sub, ref setting, out valueIndex);
        }

        public uint ReadDcValueIndex(Guid schemeGuid, Guid subGroupGuid, Guid powerSettingGuid, out uint valueIndex)
        {
            var s = schemeGuid;
            var sub = subGroupGuid;
            var setting = powerSettingGuid;
            return PowerReadDCValueIndex(IntPtr.Zero, ref s, ref sub, ref setting, out valueIndex);
        }

        public uint WriteAcValueIndex(Guid schemeGuid, Guid subGroupGuid, Guid powerSettingGuid, uint valueIndex)
        {
            var s = schemeGuid;
            var sub = subGroupGuid;
            var setting = powerSettingGuid;
            return PowerWriteACValueIndex(IntPtr.Zero, ref s, ref sub, ref setting, valueIndex);
        }

        public uint WriteDcValueIndex(Guid schemeGuid, Guid subGroupGuid, Guid powerSettingGuid, uint valueIndex)
        {
            var s = schemeGuid;
            var sub = subGroupGuid;
            var setting = powerSettingGuid;
            return PowerWriteDCValueIndex(IntPtr.Zero, ref s, ref sub, ref setting, valueIndex);
        }

        public uint SetActiveScheme(Guid schemeGuid)
        {
            var s = schemeGuid;
            return PowerSetActiveScheme(IntPtr.Zero, ref s);
        }

        public IReadOnlyList<Guid> EnumerateSchemes()
        {
            var schemes = new List<Guid>();
            var guidSize = (uint)Marshal.SizeOf<Guid>();
            for (uint index = 0; index < 256; index++)
            {
                uint size = guidSize;
                var buffer = Marshal.AllocHGlobal((int)size);
                try
                {
                    var err = PowerEnumerate(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, AccessScheme, index, buffer, ref size);
                    if (err == ErrorNoMoreItems)
                        break;

                    if (err == ErrorMoreData && size >= guidSize)
                    {
                        Marshal.FreeHGlobal(buffer);
                        buffer = IntPtr.Zero;
                        buffer = Marshal.AllocHGlobal((int)size);
                        err = PowerEnumerate(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, AccessScheme, index, buffer, ref size);
                    }

                    if (err != 0)
                    {
                        Logger.Warn($"CPU power: PowerEnumerate(index={index}) failed with error {err} (0x{err:X8}).");
                        break;
                    }

                    if (size >= guidSize)
                    {
                        var guid = Marshal.PtrToStructure<Guid>(buffer);
                        if (guid != Guid.Empty)
                            schemes.Add(guid);
                    }
                }
                catch (Exception ex)
                {
                    Logger.Warn($"CPU power: PowerEnumerate(index={index}) threw.", ex);
                    break;
                }
                finally
                {
                    if (buffer != IntPtr.Zero)
                        Marshal.FreeHGlobal(buffer);
                }
            }

            return schemes;
        }

        public uint SetActiveOverlayScheme(Guid overlayGuid)
        {
            try
            {
                var g = overlayGuid;
                return PowerSetActiveOverlayScheme(ref g);
            }
            catch (EntryPointNotFoundException)
            {
                Logger.Info("CPU power: PowerSetActiveOverlayScheme is not exported by powrprof.dll on this OS.");
                return ErrorNotFound;
            }
            catch (DllNotFoundException)
            {
                Logger.Warn("CPU power: powrprof.dll could not be loaded for PowerSetActiveOverlayScheme.");
                return ErrorNotFound;
            }
        }

        public uint GetActualOverlayScheme(out Guid overlayGuid)
        {
            overlayGuid = Guid.Empty;
            try
            {
                return PowerGetActualOverlayScheme(out overlayGuid);
            }
            catch (EntryPointNotFoundException)
            {
                return ErrorNotFound;
            }
            catch (DllNotFoundException)
            {
                return ErrorNotFound;
            }
        }

        public uint GetEffectiveOverlayScheme(out Guid overlayGuid)
        {
            overlayGuid = Guid.Empty;
            try
            {
                return PowerGetEffectiveOverlayScheme(out overlayGuid);
            }
            catch (EntryPointNotFoundException)
            {
                return ErrorNotFound;
            }
            catch (DllNotFoundException)
            {
                return ErrorNotFound;
            }
        }

        public (int ExitCode, string StdOut, string StdErr) RunPowerCfg(string arguments)
        {
            try
            {
                using var process = new Process
                {
                    StartInfo = new ProcessStartInfo("powercfg.exe", arguments)
                    {
                        CreateNoWindow = true,
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    }
                };

                process.Start();

                // Read both pipes concurrently; reading one to completion while the other fills
                // its buffer can deadlock.
                var stdoutTask = process.StandardOutput.ReadToEndAsync();
                var stderrTask = process.StandardError.ReadToEndAsync();

                if (!process.WaitForExit(10_000))
                {
                    try { process.Kill(); } catch { }
                    return (-1, string.Empty, "powercfg timed out");
                }

                var stdOut = stdoutTask.GetAwaiter().GetResult();
                var stdErr = stderrTask.GetAwaiter().GetResult();
                return (process.ExitCode, stdOut, stdErr);
            }
            catch (Exception ex)
            {
                Logger.Warn($"CPU power: could not launch powercfg {arguments}.", ex);
                return (-1, string.Empty, ex.Message);
            }
        }
    }

    internal static IDisposable UseBackendForTests(IPowerSchemeBackend backend, IPowerBackupStore? backupStore = null)
    {
        if (backend == null) throw new ArgumentNullException(nameof(backend));
        var prevBackend = _backend;
        var prevBackup = _backupStore;
        _backend = backend;
        _backupStore = backupStore ?? new InMemoryPowerBackupStore();
        return new BackendScope(prevBackend, prevBackup, restoreOverlayReader: false, prevOverlayReader: null);
    }

    internal static IDisposable UsePowerSchemeBackendForSimulation(
        IPowerSchemeBackend backend,
        IPowerBackupStore? backupStore = null,
        Func<string?>? activeAcOverlayReader = null)
    {
        if (backend == null) throw new ArgumentNullException(nameof(backend));
        var prevBackend = _backend;
        var prevBackup = _backupStore;
        var prevOverlayReader = ActiveAcOverlayReaderForTest;
        _backend = backend;
        _backupStore = backupStore ?? new InMemoryPowerBackupStore();
        ActiveAcOverlayReaderForTest = activeAcOverlayReader ?? (static () => null);
        return new BackendScope(prevBackend, prevBackup, restoreOverlayReader: true, prevOverlayReader: prevOverlayReader);
    }

    private sealed class BackendScope : IDisposable
    {
        private readonly IPowerSchemeBackend _prevBackend;
        private readonly IPowerBackupStore _prevBackup;
        private readonly bool _restoreOverlayReader;
        private readonly Func<string?>? _prevOverlayReader;
        private int _disposed;

        public BackendScope(
            IPowerSchemeBackend prevBackend,
            IPowerBackupStore prevBackup,
            bool restoreOverlayReader,
            Func<string?>? prevOverlayReader)
        {
            _prevBackend = prevBackend;
            _prevBackup = prevBackup;
            _restoreOverlayReader = restoreOverlayReader;
            _prevOverlayReader = prevOverlayReader;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _backend = _prevBackend;
            _backupStore = _prevBackup;
            if (_restoreOverlayReader)
                ActiveAcOverlayReaderForTest = _prevOverlayReader;
        }
    }

    private static IPowerBackupStore ResolveBackupStore(IPowerSchemeBackend backend, IPowerBackupStore? backupStore) =>
        backupStore ?? (ReferenceEquals(backend, DefaultBackend) ? DefaultBackupStore : new InMemoryPowerBackupStore());

    /// <summary>Apply the CPU state for a profile on the current AC/DC side.</summary>
    public static Task ApplyProfileLimitsAsync(PowerProfile profile, bool isOnline)
    {
        var version = EnqueueProfileRequest(profile, isOnline);
        return Task.Run(() => ApplyProfile(version));
    }

    internal static int EnqueueProfileRequest(PowerProfile profile, bool isOnline)
    {
        lock (RequestGate)
        {
            // Coalesce rapid profile switches: only the newest request is allowed to run.
            _pendingProfile = profile;
            _pendingIsOnline = isOnline;
            return ++_pendingVersion;
        }
    }

    internal static long GetLastAppliedVersionForTests()
    {
        lock (RequestGate) return _lastAppliedVersion;
    }

    internal static void SetLastAppliedVersionForTests(long version)
    {
        lock (RequestGate) _lastAppliedVersion = version;
    }

    /// <summary>
    /// Restore every backed-up scheme to the user's original min/max values, then remove the
    /// backups. Safe to call when nothing was ever applied.
    /// </summary>
    public static Task RestoreOriginalAsync() => Task.Run(RestoreOriginal);

    /// <summary>
    /// Synchronous variant used during process shutdown, where a fire-and-forget task would be
    /// killed with the process before it finished restoring the CPU state.
    /// </summary>
    public static void RestoreOriginalSynchronously() => RestoreOriginal();

    /// <summary>Reads the boost modes Windows exposes for this model and the current AC/DC values.</summary>
    public static BoostModeSnapshot GetBoostModeSnapshot() => GetBoostModeSnapshot(_backend);

    internal static BoostModeSnapshot GetBoostModeSnapshot(IPowerSchemeBackend backend)
    {
        var (options, usedFallback) = ReadBoostOptions();
        Guid? schemeGuid = null;
        string? error = null;

        try
        {
            schemeGuid = GetActiveSchemeGuid(backend);
            if (!schemeGuid.HasValue)
                error = "Could not determine the active power scheme.";
        }
        catch (Exception ex)
        {
            error = ex.Message;
            Logger.Warn("CPU boost: could not determine the active power scheme.", ex);
        }

        int? ac = null;
        int? dc = null;
        if (schemeGuid.HasValue)
        {
            try
            {
                ac = ReadSetting(backend, schemeGuid.Value, BoostSettingGuid, BoostSetting, isOnline: true);
                dc = ReadSetting(backend, schemeGuid.Value, BoostSettingGuid, BoostSetting, isOnline: false);
                if (!ac.HasValue && !dc.HasValue)
                    error ??= "Could not read current CPU boost values.";
            }
            catch (Exception ex)
            {
                error = ex.Message;
                Logger.Warn("CPU boost: could not read the current boost values.", ex);
            }
        }

        return new BoostModeSnapshot(options, ac, dc, usedFallback, schemeGuid?.ToString("D"), error);
    }

    /// <summary>
    /// Applies the selected CPU boost mode to BOTH AC and DC on the active Windows power scheme,
    /// plus best-effort hybrid E-core <c>PERFBOOSTMODE1</c>, activates the scheme, and verifies read-back.
    /// </summary>
    public static Task<BoostApplyResult> ApplyBoostModeAsync(int value) =>
        Task.Run(() => ApplyBoostMode(value, isOnline: null, _backend, _backupStore));

    /// <summary>
    /// Applies the selected CPU boost mode to ONLY the active power source (AC when <paramref name="isOnline"/>
    /// is true; DC when false) on the active Windows power scheme, leaving the other power source untouched.
    /// </summary>
    public static Task<BoostApplyResult> ApplyBoostModeAsync(bool isOnline, int value) =>
        Task.Run(() => ApplyBoostMode(value, isOnline, _backend, _backupStore));

    /// <summary>Restores both AC and DC boost values captured before N-Helper changed them.</summary>
    public static Task<BoostRestoreResult> RestoreBoostOriginalAsync() =>
        Task.Run(() => RestoreBoostOriginal(_backend, _backupStore));

    internal static BoostApplyResult ApplyBoostMode(
        int value,
        IPowerSchemeBackend backend,
        IPowerBackupStore? backupStore = null) =>
        ApplyBoostMode(value, isOnline: null, backend, backupStore);

    internal static BoostApplyResult ApplyBoostMode(
        int value,
        bool? isOnline,
        IPowerSchemeBackend backend,
        IPowerBackupStore? backupStore = null)
    {
        var store = ResolveBackupStore(backend, backupStore);
        var (options, _) = ReadBoostOptions();
        var isValid = (value is >= 0 and <= 6) || options.Any(option => option.Value == value);
        if (!isValid)
        {
            Logger.Warn($"CPU boost: rejected invalid boost mode value {value}.");
            return new BoostApplyResult(false, $"Invalid CPU boost mode value {value} (expected 0..6).", value);
        }

        var modeName = options.FirstOrDefault(option => option.Value == value)?.Name
                       ?? (value >= 0 && value < FallbackBoostModeNames.Length
                           ? FallbackBoostModeNames[value]
                           : $"Mode {value}");

        if (!TryAcquirePowerLock(backend, TimeSpan.FromSeconds(5), out var lockHandle))
        {
            Logger.Warn("CPU boost: could not acquire the power settings lock.");
            return new BoostApplyResult(false, "Could not acquire the power settings lock.", value);
        }

        try
        {
            var schemeGuid = GetActiveSchemeGuid(backend);
            if (!schemeGuid.HasValue)
            {
                Logger.Warn("CPU boost: could not determine the active power scheme.");
                return new BoostApplyResult(false, "Could not determine the active power scheme.", value);
            }

            EnsureBoostBackup(backend, store, schemeGuid.Value);

            var writeAc = isOnline != false;
            var writeDc = isOnline != true;

            int? previousAc = writeAc ? ReadSetting(backend, schemeGuid.Value, BoostSettingGuid, BoostSetting, isOnline: true) : null;
            int? previousDc = writeDc ? ReadSetting(backend, schemeGuid.Value, BoostSettingGuid, BoostSetting, isOnline: false) : null;

            if (writeAc && !WriteSetting(backend, schemeGuid.Value, BoostSettingGuid, BoostSetting, isOnline: true, value, out var acErr))
            {
                Logger.Warn($"CPU boost: failed to write AC={value} on scheme {schemeGuid.Value:D}: {acErr}");
                return new BoostApplyResult(false, $"Failed to write AC boost ({acErr}).", value);
            }

            if (writeDc && !WriteSetting(backend, schemeGuid.Value, BoostSettingGuid, BoostSetting, isOnline: false, value, out var dcErr))
            {
                if (writeAc)
                {
                    Logger.Warn($"CPU boost: failed to write DC={value} on scheme {schemeGuid.Value:D}: {dcErr}; rolling back AC.");
                    RollBackSettingBothSides(backend, schemeGuid.Value, BoostSettingGuid, BoostSetting, previousAc, previousDc: null, "CPU boost");
                }
                else
                {
                    Logger.Warn($"CPU boost: failed to write DC={value} on scheme {schemeGuid.Value:D}: {dcErr}");
                }
                return new BoostApplyResult(false, $"Failed to write DC boost ({dcErr}).", value);
            }

            // Hybrid Intel E-cores (PERFBOOSTMODE1): best-effort, never fails or rolls back primary.
            TryWriteSecondarySetting(
                backend,
                schemeGuid.Value,
                Boost1SettingGuid,
                Boost1Setting,
                value,
                "CPU boost",
                writeAcOnly: isOnline == true,
                writeDcOnly: isOnline == false);

            if (!ActivateScheme(backend, schemeGuid.Value, out var activateErr))
            {
                Logger.Warn($"CPU boost: failed to activate scheme {schemeGuid.Value:D} after writing {value} ({activateErr}); rolling back.");
                RollBackSettingBothSides(backend, schemeGuid.Value, BoostSettingGuid, BoostSetting, previousAc, previousDc, "CPU boost");
                return new BoostApplyResult(false, $"Failed to activate power scheme ({activateErr}).", value);
            }

            if (isOnline == true)
            {
                var appliedAc = ReadSetting(backend, schemeGuid.Value, BoostSettingGuid, BoostSetting, isOnline: true);
                if (appliedAc == value)
                {
                    Logger.Info($"CPU boost: applied AC -> {modeName} ({value}) on scheme {schemeGuid.Value:D}.");
                    return new BoostApplyResult(true, $"CPU boost set to {modeName} ({value}) on AC.", value);
                }

                Logger.Warn($"CPU boost: verification failed on scheme {schemeGuid.Value:D} " +
                            $"(wanted AC={value}, read AC={appliedAc?.ToString() ?? "?"}); rolling back AC.");
                RollBackSettingBothSides(backend, schemeGuid.Value, BoostSettingGuid, BoostSetting, previousAc, previousDc: null, "CPU boost");
                return new BoostApplyResult(
                    false,
                    $"Windows did not keep boost mode {value} (AC={appliedAc?.ToString() ?? "?"}).",
                    value);
            }

            if (isOnline == false)
            {
                var appliedDc = ReadSetting(backend, schemeGuid.Value, BoostSettingGuid, BoostSetting, isOnline: false);
                if (appliedDc == value)
                {
                    Logger.Info($"CPU boost: applied DC -> {modeName} ({value}) on scheme {schemeGuid.Value:D}.");
                    return new BoostApplyResult(true, $"CPU boost set to {modeName} ({value}) on Battery.", value);
                }

                Logger.Warn($"CPU boost: verification failed on scheme {schemeGuid.Value:D} " +
                            $"(wanted DC={value}, read DC={appliedDc?.ToString() ?? "?"}); rolling back DC.");
                RollBackSettingBothSides(backend, schemeGuid.Value, BoostSettingGuid, BoostSetting, previousAc: null, previousDc, "CPU boost");
                return new BoostApplyResult(
                    false,
                    $"Windows did not keep boost mode {value} (DC={appliedDc?.ToString() ?? "?"}).",
                    value);
            }

            var appliedBothAc = ReadSetting(backend, schemeGuid.Value, BoostSettingGuid, BoostSetting, isOnline: true);
            var appliedBothDc = ReadSetting(backend, schemeGuid.Value, BoostSettingGuid, BoostSetting, isOnline: false);
            if (appliedBothAc == value && appliedBothDc == value)
            {
                Logger.Info($"CPU boost: applied AC/DC -> {modeName} ({value}) on scheme {schemeGuid.Value:D}.");
                return new BoostApplyResult(true, $"CPU boost set to {modeName} ({value}) on AC & Battery.", value);
            }

            Logger.Warn($"CPU boost: verification failed on scheme {schemeGuid.Value:D} " +
                        $"(wanted AC/DC={value}, read AC={appliedBothAc?.ToString() ?? "?"}, DC={appliedBothDc?.ToString() ?? "?"}); rolling back.");
            RollBackSettingBothSides(backend, schemeGuid.Value, BoostSettingGuid, BoostSetting, previousAc, previousDc, "CPU boost");
            return new BoostApplyResult(
                false,
                $"Windows did not keep boost mode {value} (AC={appliedBothAc?.ToString() ?? "?"}, DC={appliedBothDc?.ToString() ?? "?"}).",
                value);
        }
        catch (Exception ex)
        {
            Logger.Error("CPU boost: apply failed.", ex);
            return new BoostApplyResult(false, ex.Message, value);
        }
        finally
        {
            lockHandle.Dispose();
        }
    }

    private static BoostRestoreResult RestoreBoostOriginal(IPowerSchemeBackend backend, IPowerBackupStore store)
    {
        if (!TryAcquirePowerLock(backend, TimeSpan.FromSeconds(3), out var lockHandle))
        {
            Logger.Warn("CPU boost: could not acquire the power settings lock for restore.");
            return new BoostRestoreResult(false, "Could not acquire the power settings lock.");
        }

        try
        {
            var backups = ReadBoostBackups(store);
            if (backups.Count == 0)
                return new BoostRestoreResult(true, "No boost backup was found.");

            var restoredSchemes = 0;
            var failedSchemes = 0;
            Guid? activeScheme = null;
            try { activeScheme = GetActiveSchemeGuid(backend); }
            catch (Exception ex) { Logger.Warn("CPU boost: could not read the active power scheme before restore.", ex); }

            foreach (var group in backups.GroupBy(entry => entry.SchemeGuid, StringComparer.OrdinalIgnoreCase))
            {
                var ac = group.FirstOrDefault(entry => entry.Side == "AC");
                var dc = group.FirstOrDefault(entry => entry.Side == "DC");

                if (ac == null || dc == null || !Guid.TryParse(group.Key, out var schemeGuid))
                {
                    failedSchemes++;
                    Logger.Warn($"CPU boost: backup for scheme {group.Key} is incomplete or invalid; backups retained.");
                    continue;
                }

                var ok = WriteSetting(backend, schemeGuid, BoostSettingGuid, BoostSetting, isOnline: true, ac.Value, out _) &&
                         WriteSetting(backend, schemeGuid, BoostSettingGuid, BoostSetting, isOnline: false, dc.Value, out _);

                if (ok)
                {
                    TryWriteSecondarySetting(backend, schemeGuid, Boost1SettingGuid, Boost1Setting, ac.Value, "CPU boost restore AC", writeAcOnly: true);
                    TryWriteSecondarySetting(backend, schemeGuid, Boost1SettingGuid, Boost1Setting, dc.Value, "CPU boost restore DC", writeDcOnly: true);

                    if (ReadSetting(backend, schemeGuid, BoostSettingGuid, BoostSetting, isOnline: true) != ac.Value) ok = false;
                    if (ReadSetting(backend, schemeGuid, BoostSettingGuid, BoostSetting, isOnline: false) != dc.Value) ok = false;
                }

                if (ok)
                {
                    foreach (var entry in group) store.Delete(entry.Key);
                    restoredSchemes++;
                    Logger.Info($"CPU boost: restored original values for scheme {group.Key} (AC={ac.Value}, DC={dc.Value}).");
                }
                else
                {
                    failedSchemes++;
                    Logger.Warn($"CPU boost: could not fully restore scheme {group.Key}; backups retained.");
                }
            }

            // Restore is allowed to touch backups for plans other than the active one. Never leave
            // the machine switched to whichever scheme happened to sort last.
            if (activeScheme.HasValue && !ActivateScheme(backend, activeScheme.Value, out var actErr))
                Logger.Warn($"CPU boost: could not reactivate the original power scheme {activeScheme.Value:D} ({actErr}).");

            if (failedSchemes > 0)
                return new BoostRestoreResult(false,
                    $"Restored {restoredSchemes} scheme(s), but {failedSchemes} could not be restored. Backups were kept.");

            return new BoostRestoreResult(true, "Original Windows boost values restored.");
        }
        catch (Exception ex)
        {
            Logger.Error("CPU boost: restore failed.", ex);
            return new BoostRestoreResult(false, ex.Message);
        }
        finally
        {
            lockHandle.Dispose();
        }
    }

    private static (List<BoostModeOption> Options, bool UsedFallback) ReadBoostOptions()
    {
        if (SimulationRuntime.IsActive)
        {
            return (FallbackBoostModeNames
                .Select((name, index) => new BoostModeOption(index, name))
                .ToList(), true);
        }

        var options = new List<BoostModeOption>();

        try
        {
            for (uint index = 0; index < 32; index++)
            {
                var value = ReadPossibleBoostValue(index);
                if (!value.HasValue) break;

                if (options.Any(option => option.Value == value.Value)) continue;

                var name = ReadPossibleBoostName(index)
                           ?? (value.Value >= 0 && value.Value < FallbackBoostModeNames.Length
                               ? FallbackBoostModeNames[value.Value]
                               : $"Mode {value.Value}");

                options.Add(new BoostModeOption(value.Value, name));
            }
        }
        catch (Exception ex)
        {
            Logger.Warn("CPU boost: could not enumerate the boost modes.", ex);
        }

        if (options.Count > 0)
            return (options.OrderBy(option => option.Value).ToList(), false);

        Logger.Warn("CPU boost: Windows exposed no boost modes; using the documented fallback list.");
        return (FallbackBoostModeNames
            .Select((name, index) => new BoostModeOption(index, name))
            .ToList(), true);
    }

    private static int? ReadPossibleBoostValue(uint index)
    {
        var subgroupGuid = ProcessorSubgroupGuid;
        var settingGuid = BoostSettingGuid;
        return ReadPossibleBoostValueCore((IntPtr buffer, ref uint size) =>
            PowerReadPossibleValue(
                IntPtr.Zero, ref subgroupGuid, ref settingGuid,
                out _, index, buffer, ref size));
    }

    internal static unsafe int? ReadPossibleBoostValueCore(PossibleBoostValueReader reader)
    {
        uint size = sizeof(int);
        void* buffer = NativeMemory.AllocZeroed(size);
        try
        {
            var result = reader((IntPtr)buffer, ref size);

            if (result == ErrorMoreData)
            {
                NativeMemory.Free(buffer);
                buffer = null;
                uint req = Math.Max(size, (uint)sizeof(int));
                nuint allocBytes = (nuint)checked((int)req);
                size = req;
                buffer = NativeMemory.AllocZeroed(allocBytes);
                result = reader((IntPtr)buffer, ref size);
            }

            if (result == ErrorNoMoreItems) return null;
            if (result != 0 || size < sizeof(int)) return null;

            return Marshal.ReadInt32((IntPtr)buffer);
        }
        finally
        {
            if (buffer != null) NativeMemory.Free(buffer);
        }
    }

    private static string? ReadPossibleBoostName(uint index)
    {
        var subgroupGuid = ProcessorSubgroupGuid;
        var settingGuid = BoostSettingGuid;
        return ReadPossibleBoostNameCore((IntPtr buffer, ref uint size) =>
            PowerReadPossibleFriendlyName(
                IntPtr.Zero, ref subgroupGuid, ref settingGuid,
                index, buffer, ref size));
    }

    internal static unsafe string? ReadPossibleBoostNameCore(PossibleBoostNameReader reader)
    {
        uint size = 512;
        void* buffer = NativeMemory.AllocZeroed((nuint)checked((int)size + 2));
        try
        {
            var result = reader((IntPtr)buffer, ref size);

            if (result == ErrorMoreData)
            {
                NativeMemory.Free(buffer);
                buffer = null;
                uint req = Math.Max(size, 4u);
                nuint allocBytes = (nuint)checked((int)req + 2);
                size = req;
                buffer = NativeMemory.AllocZeroed(allocBytes);
                result = reader((IntPtr)buffer, ref size);
            }

            if (result != 0) return null;

            var name = Marshal.PtrToStringUni((IntPtr)buffer)?.Trim();
            return string.IsNullOrWhiteSpace(name) ? null : name;
        }
        finally
        {
            if (buffer != null) NativeMemory.Free(buffer);
        }
    }

    /// <summary>
    /// Best-effort backup of the original AC/DC boost values before the first write.
    /// Logs a warning on read/persist failure and never blocks the user's explicit apply.
    /// </summary>
    private static void EnsureBoostBackup(IPowerSchemeBackend backend, IPowerBackupStore store, Guid schemeGuid)
    {
        try
        {
            var scheme = schemeGuid.ToString("D");
            var existing = store.GetValueNames();
            var prefix = $"{BoostBackupPrefix}_{scheme}_";
            var acKey = $"{prefix}AC";
            var dcKey = $"{prefix}DC";

            var existingForScheme = existing
                .Where(name => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            if (existingForScheme.Count > 0)
            {
                var complete = existingForScheme.Contains(acKey) && existingForScheme.Contains(dcKey);
                var readable = store.GetInt(acKey, int.MinValue) != int.MinValue &&
                               store.GetInt(dcKey, int.MinValue) != int.MinValue;
                if (!complete || !readable)
                    Logger.Warn($"CPU boost: existing backup for scheme {scheme} is incomplete or unreadable; continuing with apply.");
                return;
            }

            var ac = ReadSetting(backend, schemeGuid, BoostSettingGuid, BoostSetting, isOnline: true);
            var dc = ReadSetting(backend, schemeGuid, BoostSettingGuid, BoostSetting, isOnline: false);
            if (!ac.HasValue || !dc.HasValue)
            {
                Logger.Warn($"CPU boost: could not read current AC/DC values to back up scheme {scheme} " +
                            $"(AC={ac?.ToString() ?? "?"}, DC={dc?.ToString() ?? "?"}); continuing with apply.");
                return;
            }

            if (!store.TrySaveInt(acKey, ac.Value) || !store.TrySaveInt(dcKey, dc.Value))
            {
                Logger.Warn($"CPU boost: could not persist backup for scheme {scheme}; continuing with apply.");
                store.Delete(acKey);
                store.Delete(dcKey);
                return;
            }

            if (store.GetInt(acKey, int.MinValue) != ac.Value ||
                store.GetInt(dcKey, int.MinValue) != dc.Value)
            {
                Logger.Warn($"CPU boost: backup verification failed for scheme {scheme}; continuing with apply.");
                store.Delete(acKey);
                store.Delete(dcKey);
                return;
            }

            Logger.Info($"CPU boost: backed up scheme {scheme} (AC={ac.Value}, DC={dc.Value}).");
        }
        catch (Exception ex)
        {
            Logger.Warn($"CPU boost: best-effort backup failed for scheme {schemeGuid:D}; continuing with apply.", ex);
        }
    }

    private static List<SchemeSideBackupEntry> ReadBoostBackups(IPowerBackupStore store)
    {
        var result = new List<SchemeSideBackupEntry>();
        foreach (var name in store.GetValueNames())
        {
            var match = BoostBackupRegex.Match(name);
            if (!match.Success) continue;

            var value = store.GetInt(name, int.MinValue);
            if (value == int.MinValue) continue;

            result.Add(new SchemeSideBackupEntry(
                name,
                match.Groups["guid"].Value,
                match.Groups["side"].Value.ToUpperInvariant(),
                value));
        }

        return result;
    }

    private static bool IsProfileRequestStaleLocked(int version) =>
        version != _pendingVersion || version <= _lastAppliedVersion;

    private static void ApplyProfile(int version) => ApplyProfileCore(version, lockAcquireHook: null);

    internal static void ApplyProfileCore(
        int version,
        Func<IPowerSchemeBackend, TimeSpan, IDisposable?>? lockAcquireHook)
    {
        // Fast-path staleness check before waiting up to 5s on the cross-process powercfg mutex.
        lock (RequestGate)
        {
            if (IsProfileRequestStaleLocked(version))
            {
                if (version != _pendingVersion)
                    Logger.Info($"CPU power: coalesced stale request v{version} (latest v{_pendingVersion}).");
                return;
            }
        }

        var backend = _backend;
        var store = _backupStore;
        IDisposable? lockHandle;
        if (lockAcquireHook != null)
        {
            lockHandle = lockAcquireHook(backend, TimeSpan.FromSeconds(5));
            if (lockHandle == null)
            {
                Logger.Warn("CPU power: could not acquire powercfg mutex; skipping apply.");
                return;
            }
        }
        else if (!TryAcquirePowerLock(backend, TimeSpan.FromSeconds(5), out lockHandle))
        {
            Logger.Warn("CPU power: could not acquire powercfg mutex; skipping apply.");
            return;
        }

        try
        {
            PowerProfile profile;
            bool isOnline;

            lock (RequestGate)
            {
                if (version != _pendingVersion)
                {
                    Logger.Info($"CPU power: coalesced stale request v{version} (latest v{_pendingVersion}).");
                    return;
                }

                if (version <= _lastAppliedVersion)
                {
                    return;
                }

                profile = _pendingProfile;
                isOnline = _pendingIsOnline;
            }

            // The user may have disabled the feature while this request was queued. Never
            // re-apply after that point: the restore may already have run.
            if (store.GetInt("ManageCpuPower", 0) != 1)
            {
                Logger.Info("CPU power: feature is disabled; skipping queued apply.");
                return;
            }

            var schemeGuid = GetActiveSchemeGuid(backend);
            if (!schemeGuid.HasValue)
            {
                Logger.Warn("CPU power: could not determine the active power scheme.");
                return;
            }

            if (!EnsureBackup(backend, store, schemeGuid.Value))
            {
                Logger.Warn("CPU power: could not back up the current processor state; refusing to modify it.");
                return;
            }

            var target = GetTarget(profile, isOnline);
            var applied = ApplySide(backend, schemeGuid.Value, isOnline, target.Min, target.Max, isActiveScheme: true);
            if (applied)
            {
                lock (RequestGate)
                {
                    if (version > _lastAppliedVersion)
                        _lastAppliedVersion = version;
                }
                Logger.Info($"CPU power: {profile} ({(isOnline ? "AC" : "DC")}) -> min {target.Min}%, max {target.Max}%.");
            }
            else
            {
                Logger.Warn($"CPU power: failed to apply {profile} ({(isOnline ? "AC" : "DC")}) " +
                            $"min {target.Min}%, max {target.Max}%.");
            }
        }
        catch (Exception ex)
        {
            Logger.Error("CPU power: apply failed.", ex);
        }
        finally
        {
            lockHandle.Dispose();
        }
    }

    private static void RestoreOriginal()
    {
        var backend = _backend;
        var store = _backupStore;
        if (!TryAcquirePowerLock(backend, TimeSpan.FromSeconds(3), out var lockHandle))
        {
            Logger.Warn("CPU power: could not acquire powercfg mutex; skipping restore.");
            return;
        }

        try
        {
            var backups = ReadBackups(store);
            if (backups.Count == 0) return;

            Guid? activeScheme = null;
            try { activeScheme = GetActiveSchemeGuid(backend); }
            catch (Exception ex) { Logger.Warn("CPU power: could not read active scheme before restore.", ex); }

            foreach (var group in backups.GroupBy(b => b.SchemeGuid, StringComparer.OrdinalIgnoreCase))
            {
                if (!Guid.TryParse(group.Key, out var schemeGuid))
                {
                    Logger.Warn($"CPU power: ignoring invalid backup scheme GUID '{group.Key}'.");
                    continue;
                }

                var isActive = activeScheme.HasValue && activeScheme.Value == schemeGuid;
                var ac = group.Where(b => b.Side == "AC").ToDictionary(b => b.Kind, b => b.Value, StringComparer.OrdinalIgnoreCase);
                var dc = group.Where(b => b.Side == "DC").ToDictionary(b => b.Kind, b => b.Value, StringComparer.OrdinalIgnoreCase);

                var ok = true;
                if (ac.TryGetValue("Min", out var acMin) && ac.TryGetValue("Max", out var acMax))
                    ok &= ApplySide(backend, schemeGuid, isOnline: true, acMin, acMax, isActiveScheme: isActive);

                if (dc.TryGetValue("Min", out var dcMin) && dc.TryGetValue("Max", out var dcMax))
                    ok &= ApplySide(backend, schemeGuid, isOnline: false, dcMin, dcMax, isActiveScheme: isActive);

                if (ok)
                {
                    foreach (var backup in group) store.Delete(backup.Key);
                    Logger.Info($"CPU power: restored original processor state for scheme {group.Key}.");
                }
                else
                {
                    Logger.Warn($"CPU power: could not fully restore scheme {group.Key}; backups retained.");
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Error("CPU power: restore failed.", ex);
        }
        finally
        {
            lockHandle.Dispose();
        }
    }

    private static (int Min, int Max) GetTarget(PowerProfile profile, bool isOnline)
    {
        if (isOnline) // AC
        {
            return profile switch
            {
                PowerProfile.Eco => (5, 100),      // the controller owns Eco's power limits
                PowerProfile.Quiet => (5, 95),
                PowerProfile.Balanced => (5, 100),
                PowerProfile.Performance => (5, 100),
                PowerProfile.Turbo => (100, 100),
                _ => (5, 100)
            };
        }

        // DC (battery)
        return profile switch
        {
            PowerProfile.Eco => (5, 100),      // the controller owns Eco's power limits
            PowerProfile.Quiet => (5, 88),
            PowerProfile.Balanced => (5, 99),
            PowerProfile.Performance => (5, 100),
            PowerProfile.Turbo => (100, 100),
            _ => (5, 100)
        };
    }

    private static bool ApplySide(
        IPowerSchemeBackend backend,
        Guid schemeGuid,
        bool isOnline,
        int desiredMin,
        int desiredMax,
        bool isActiveScheme)
    {
        desiredMin = Math.Clamp(desiredMin, MinPercent, MaxPercent);
        desiredMax = Math.Clamp(desiredMax, MinPercent, MaxPercent);
        if (desiredMin > desiredMax) desiredMin = desiredMax;

        var currentMin = ReadSetting(backend, schemeGuid, MinSettingGuid, MinSetting, isOnline);
        var currentMax = ReadSetting(backend, schemeGuid, MaxSettingGuid, MaxSetting, isOnline);

        if (currentMin == desiredMin && currentMax == desiredMax)
        {
            return true; // idempotent: never rewrite (or "restore") values that already match
        }

        // A write sequence is only valid while min <= max. If the change crosses the current
        // opposite bound, drop min to 0 first, then set max, then set the real min. If the
        // current bounds could not be read, use that same safe sequence.
        var crossing = currentMin == null || currentMax == null ||
                       currentMin > desiredMax || desiredMin > currentMax;
        if (crossing)
        {
            if (!WriteSetting(backend, schemeGuid, MinSettingGuid, MinSetting, isOnline, 0, out _)) return false;
            if (!WriteSetting(backend, schemeGuid, MaxSettingGuid, MaxSetting, isOnline, desiredMax, out _)) return false;
            if (!WriteSetting(backend, schemeGuid, MinSettingGuid, MinSetting, isOnline, desiredMin, out _)) return false;
        }
        else
        {
            if (!WriteSetting(backend, schemeGuid, MinSettingGuid, MinSetting, isOnline, desiredMin, out _)) return false;
            if (!WriteSetting(backend, schemeGuid, MaxSettingGuid, MaxSetting, isOnline, desiredMax, out _)) return false;
        }

        if (isActiveScheme && !ActivateScheme(backend, schemeGuid, out _))
            return false;

        var appliedMin = ReadSetting(backend, schemeGuid, MinSettingGuid, MinSetting, isOnline);
        var appliedMax = ReadSetting(backend, schemeGuid, MaxSettingGuid, MaxSetting, isOnline);
        if (appliedMin == desiredMin && appliedMax == desiredMax) return true;

        Logger.Warn($"CPU power: verification failed for {(isOnline ? "AC" : "DC")} " +
                    $"(wanted {desiredMin}/{desiredMax}, read {appliedMin?.ToString() ?? "?"}/{appliedMax?.ToString() ?? "?"}).");

        // One retry using the fully ordered sequence; some firmware/Windows builds reject
        // the direct order even when the bounds are valid.
        if (!crossing)
        {
            if (!WriteSetting(backend, schemeGuid, MinSettingGuid, MinSetting, isOnline, 0, out _)) return false;
            if (!WriteSetting(backend, schemeGuid, MaxSettingGuid, MaxSetting, isOnline, desiredMax, out _)) return false;
            if (!WriteSetting(backend, schemeGuid, MinSettingGuid, MinSetting, isOnline, desiredMin, out _)) return false;
            if (isActiveScheme && !ActivateScheme(backend, schemeGuid, out _)) return false;
            appliedMin = ReadSetting(backend, schemeGuid, MinSettingGuid, MinSetting, isOnline);
            appliedMax = ReadSetting(backend, schemeGuid, MaxSettingGuid, MaxSetting, isOnline);
        }

        return appliedMin == desiredMin && appliedMax == desiredMax;
    }

    private static bool EnsureBackup(IPowerSchemeBackend backend, IPowerBackupStore store, Guid schemeGuid)
    {
        var scheme = schemeGuid.ToString("D");
        var existing = store.GetValueNames();
        var prefix = $"{BackupPrefix}_{scheme}_";

        var existingForScheme = existing
            .Where(n => n.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (existingForScheme.Count > 0)
        {
            var required = new[]
            {
                $"{prefix}AC_Min", $"{prefix}AC_Max",
                $"{prefix}DC_Min", $"{prefix}DC_Max"
            };

            if (required.All(existingForScheme.Contains) &&
                required.All(key => store.GetInt(key, int.MinValue) != int.MinValue))
                return true;

            Logger.Warn($"CPU power: incomplete or unreadable backup set for scheme {scheme}; refusing to modify it.");
            return false;
        }

        var acMin = ReadSetting(backend, schemeGuid, MinSettingGuid, MinSetting, isOnline: true);
        var acMax = ReadSetting(backend, schemeGuid, MaxSettingGuid, MaxSetting, isOnline: true);
        var dcMin = ReadSetting(backend, schemeGuid, MinSettingGuid, MinSetting, isOnline: false);
        var dcMax = ReadSetting(backend, schemeGuid, MaxSettingGuid, MaxSetting, isOnline: false);

        if (acMin == null || acMax == null || dcMin == null || dcMax == null)
            return false;

        var values = new (string Key, int Value)[]
        {
            ($"{BackupPrefix}_{scheme}_AC_Min", acMin.Value),
            ($"{BackupPrefix}_{scheme}_AC_Max", acMax.Value),
            ($"{BackupPrefix}_{scheme}_DC_Min", dcMin.Value),
            ($"{BackupPrefix}_{scheme}_DC_Max", dcMax.Value)
        };

        foreach (var entry in values)
        {
            if (store.TrySaveInt(entry.Key, entry.Value)) continue;

            Logger.Warn($"CPU power: could not persist backup key '{entry.Key}'; refusing to modify the scheme.");
            foreach (var cleanup in values) store.Delete(cleanup.Key);
            return false;
        }

        if (values.Any(entry => store.GetInt(entry.Key, int.MinValue) != entry.Value))
        {
            Logger.Warn($"CPU power: backup verification failed for scheme {scheme}; refusing to modify it.");
            foreach (var cleanup in values) store.Delete(cleanup.Key);
            return false;
        }

        Logger.Info($"CPU power: backed up scheme {scheme} (AC {acMin}/{acMax}, DC {dcMin}/{dcMax}).");
        return true;
    }

    private static List<BackupEntry> ReadBackups(IPowerBackupStore store)
    {
        var result = new List<BackupEntry>();
        foreach (var name in store.GetValueNames())
        {
            var match = BackupRegex.Match(name);
            if (!match.Success) continue;

            var value = store.GetInt(name, int.MinValue);
            if (value == int.MinValue) continue;

            result.Add(new BackupEntry(
                name,
                match.Groups["guid"].Value,
                match.Groups["side"].Value.ToUpperInvariant(),
                match.Groups["kind"].Value,
                value));
        }

        return result;
    }

    public static Dictionary<string, object?> GetDiagnosticsSnapshot()
    {
        var backend = _backend;
        var store = _backupStore;
        var result = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        var errors = new List<string>();

        try
        {
            var schemeGuid = GetActiveSchemeGuid(backend);
            result["activeSchemeGuid"] = schemeGuid?.ToString("D");
            result["manageCpuPower"] = SettingsManager.Get("ManageCpuPower", 0) == 1;

            if (schemeGuid.HasValue)
            {
                result["ac"] = new Dictionary<string, object?>
                {
                    ["min"] = ReadSetting(backend, schemeGuid.Value, MinSettingGuid, MinSetting, isOnline: true),
                    ["max"] = ReadSetting(backend, schemeGuid.Value, MaxSettingGuid, MaxSetting, isOnline: true)
                };
                result["dc"] = new Dictionary<string, object?>
                {
                    ["min"] = ReadSetting(backend, schemeGuid.Value, MinSettingGuid, MinSetting, isOnline: false),
                    ["max"] = ReadSetting(backend, schemeGuid.Value, MaxSettingGuid, MaxSetting, isOnline: false)
                };
            }

            result["backups"] = ReadBackups(store)
                .Select(b => new Dictionary<string, object?>
                {
                    ["key"] = b.Key,
                    ["schemeGuid"] = b.SchemeGuid,
                    ["side"] = b.Side,
                    ["kind"] = b.Kind,
                    ["value"] = b.Value
                })
                .ToList();

            var boost = GetBoostModeSnapshot(backend);
            result["boost"] = new Dictionary<string, object?>
            {
                ["supported"] = boost.Options.Count > 0,
                ["usedFallback"] = boost.UsedFallback,
                ["schemeGuid"] = boost.SchemeGuid,
                ["ac"] = boost.AcValue,
                ["dc"] = boost.DcValue,
                ["options"] = boost.Options
                    .Select(option => new Dictionary<string, object?>
                    {
                        ["value"] = option.Value,
                        ["name"] = option.Name
                    })
                    .ToList(),
                ["backups"] = ReadBoostBackups(store)
                    .Select(entry => new Dictionary<string, object?>
                    {
                        ["key"] = entry.Key,
                        ["schemeGuid"] = entry.SchemeGuid,
                        ["side"] = entry.Side,
                        ["value"] = entry.Value
                    })
                    .ToList(),
                ["error"] = boost.Error
            };
        }
        catch (Exception ex)
        {
            errors.Add(ex.Message);
            Logger.Warn("CPU power: diagnostics snapshot failed.", ex);
        }

        result["errors"] = errors;
        return result;
    }

    private static Guid? GetActiveSchemeGuid(IPowerSchemeBackend backend)
    {
        // PowerGetActiveScheme is locale-independent; parsing powercfg output is the fallback.
        try
        {
            var err = backend.GetActiveScheme(out var activeGuid);
            if (err == 0 && activeGuid != Guid.Empty)
                return activeGuid;

            Logger.Warn($"CPU power: PowerGetActiveScheme failed with error {err} (0x{err:X8}); falling back to powercfg /getactivescheme.");
        }
        catch (Exception ex)
        {
            Logger.Warn("CPU power: PowerGetActiveScheme threw; falling back to powercfg /getactivescheme.", ex);
        }

        var result = RunPowerCfg(backend, "/getactivescheme");
        if (result.ExitCode != 0) return null;

        var match = SchemeRegex.Match(result.StdOut);
        if (match.Success && Guid.TryParse(match.Groups["guid"].Value, out var parsed))
            return parsed;

        Logger.Warn($"CPU power: could not parse active scheme GUID from powercfg /getactivescheme output: '{result.StdOut.Trim()}'.");
        return null;
    }

    /// <summary>
    /// Locale-independent parser for <c>powercfg /qh {scheme} {subGuid} {settingGuid}</c>.
    /// Extracts the last two <c>0x[0-9a-fA-F]+</c> index values (AC first, DC second) regardless of OS language.
    /// </summary>
    internal static (int? AcValue, int? DcValue) ParsePowerCfgQueryIndexes(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
            return (null, null);

        var values = new List<int>();
        foreach (var rawLine in output.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0) continue;

            var match = HexValueLineRegex.Match(line);
            if (!match.Success) continue;

            if (uint.TryParse(match.Groups["hex"].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var parsed) &&
                parsed <= int.MaxValue)
            {
                values.Add((int)parsed);
            }
        }

        if (values.Count < 2)
            return (null, null);

        return (values[^2], values[^1]);
    }

    private static int? ReadSetting(
        IPowerSchemeBackend backend,
        Guid schemeGuid,
        Guid settingGuid,
        string settingLabel,
        bool isOnline)
    {
        var side = isOnline ? "AC" : "DC";
        try
        {
            uint value;
            var err = isOnline
                ? backend.ReadAcValueIndex(schemeGuid, ProcessorSubgroupGuid, settingGuid, out value)
                : backend.ReadDcValueIndex(schemeGuid, ProcessorSubgroupGuid, settingGuid, out value);

            if (err == 0)
                return (int)value;

            Logger.Warn($"CPU power: {(isOnline ? "PowerReadACValueIndex" : "PowerReadDCValueIndex")} failed for " +
                        $"{settingLabel} ({settingGuid:D}, {side}) on scheme {schemeGuid:D}: error {err} (0x{err:X8}); " +
                        "falling back to powercfg /qh.");
        }
        catch (Exception ex)
        {
            Logger.Warn($"CPU power: powrprof read threw for {settingLabel} ({side}); falling back to powercfg /qh.", ex);
        }

        var query = RunPowerCfg(backend, $"/qh {schemeGuid:D} {ProcessorSubgroupGuid:D} {settingGuid:D}");
        if (query.ExitCode != 0)
            return null;

        var (ac, dc) = ParsePowerCfgQueryIndexes(query.StdOut);
        var parsed = isOnline ? ac : dc;
        if (!parsed.HasValue)
        {
            Logger.Warn($"CPU power: could not parse {side} index for {settingLabel} ({settingGuid:D}) from powercfg /qh output.");
        }
        return parsed;
    }

    private static bool WriteSetting(
        IPowerSchemeBackend backend,
        Guid schemeGuid,
        Guid settingGuid,
        string settingLabel,
        bool isOnline,
        int value,
        out string? errorDetail)
    {
        var side = isOnline ? "AC" : "DC";
        uint win32Err;
        try
        {
            win32Err = isOnline
                ? backend.WriteAcValueIndex(schemeGuid, ProcessorSubgroupGuid, settingGuid, (uint)value)
                : backend.WriteDcValueIndex(schemeGuid, ProcessorSubgroupGuid, settingGuid, (uint)value);
        }
        catch (Exception ex)
        {
            Logger.Warn($"CPU power: powrprof write threw for {settingLabel} ({side})={value} on scheme {schemeGuid:D}.", ex);
            win32Err = uint.MaxValue;
        }

        if (win32Err == 0)
        {
            errorDetail = null;
            return true;
        }

        Logger.Warn($"CPU power: {(isOnline ? "PowerWriteACValueIndex" : "PowerWriteDCValueIndex")} failed for " +
                    $"{settingLabel} ({settingGuid:D}, {side})={value} on scheme {schemeGuid:D}: " +
                    $"error {win32Err} (0x{win32Err:X8}); falling back to powercfg.exe.");

        var verb = isOnline ? "/setacvalueindex" : "/setdcvalueindex";
        var result = RunPowerCfg(backend, $"{verb} {schemeGuid:D} {ProcessorSubgroupGuid:D} {settingGuid:D} {value}");
        if (result.ExitCode == 0)
        {
            errorDetail = null;
            return true;
        }

        var errText = !string.IsNullOrWhiteSpace(result.StdErr) ? result.StdErr.Trim() : result.StdOut.Trim();
        errorDetail = $"powrprof error {win32Err} (0x{win32Err:X8}); powercfg exit {result.ExitCode}" +
                      (string.IsNullOrEmpty(errText) ? string.Empty : $": {errText}");
        Logger.Warn($"CPU power: failed to write {settingLabel} ({side})={value} via both powrprof and powercfg ({errorDetail}).");
        return false;
    }

    private static void TryWriteSecondarySetting(
        IPowerSchemeBackend backend,
        Guid schemeGuid,
        Guid settingGuid,
        string settingLabel,
        int value,
        string logPrefix,
        bool writeAcOnly = false,
        bool writeDcOnly = false)
    {
        if (!writeDcOnly)
            TryWriteSecondarySide(backend, schemeGuid, settingGuid, settingLabel, isOnline: true, value, logPrefix);
        if (!writeAcOnly)
            TryWriteSecondarySide(backend, schemeGuid, settingGuid, settingLabel, isOnline: false, value, logPrefix);
    }

    private static void TryWriteSecondarySide(
        IPowerSchemeBackend backend,
        Guid schemeGuid,
        Guid settingGuid,
        string settingLabel,
        bool isOnline,
        int value,
        string logPrefix)
    {
        var side = isOnline ? "AC" : "DC";
        try
        {
            var err = isOnline
                ? backend.WriteAcValueIndex(schemeGuid, ProcessorSubgroupGuid, settingGuid, (uint)value)
                : backend.WriteDcValueIndex(schemeGuid, ProcessorSubgroupGuid, settingGuid, (uint)value);

            if (err == 0)
            {
                Logger.Info($"{logPrefix}: updated optional hybrid setting {settingLabel} ({side}) -> {value}.");
                return;
            }

            if (err == ErrorFileNotFound || err == ErrorNotFound)
            {
                Logger.Info($"{logPrefix}: optional hybrid setting {settingLabel} ({side}) absent on this CPU (error {err} / 0x{err:X8}); skipping.");
                return;
            }

            Logger.Warn($"{logPrefix}: optional hybrid setting {settingLabel} ({side})={value} powrprof write returned " +
                        $"error {err} (0x{err:X8}); attempting powercfg fallback.");
            var verb = isOnline ? "/setacvalueindex" : "/setdcvalueindex";
            var fallback = RunPowerCfg(backend, $"{verb} {schemeGuid:D} {ProcessorSubgroupGuid:D} {settingGuid:D} {value}");
            if (fallback.ExitCode == 0)
                Logger.Info($"{logPrefix}: updated optional hybrid setting {settingLabel} ({side}) -> {value} via powercfg.");
            else
                Logger.Warn($"{logPrefix}: optional hybrid setting {settingLabel} ({side}) skipped after fallback failure (exit {fallback.ExitCode}).");
        }
        catch (Exception ex)
        {
            Logger.Warn($"{logPrefix}: optional hybrid setting {settingLabel} ({side}) write threw; continuing.", ex);
        }
    }

    private static bool ActivateScheme(IPowerSchemeBackend backend, Guid schemeGuid, out string? errorDetail)
    {
        uint win32Err;
        try
        {
            win32Err = backend.SetActiveScheme(schemeGuid);
        }
        catch (Exception ex)
        {
            Logger.Warn($"CPU power: PowerSetActiveScheme({schemeGuid:D}) threw.", ex);
            win32Err = uint.MaxValue;
        }

        if (win32Err == 0)
        {
            errorDetail = null;
            return true;
        }

        Logger.Warn($"CPU power: PowerSetActiveScheme({schemeGuid:D}) failed with error {win32Err} (0x{win32Err:X8}); " +
                    "falling back to powercfg /setactive.");

        var result = RunPowerCfg(backend, $"/setactive {schemeGuid:D}");
        if (result.ExitCode == 0)
        {
            errorDetail = null;
            return true;
        }

        var errText = !string.IsNullOrWhiteSpace(result.StdErr) ? result.StdErr.Trim() : result.StdOut.Trim();
        errorDetail = $"PowerSetActiveScheme error {win32Err} (0x{win32Err:X8}); powercfg /setactive exit {result.ExitCode}" +
                      (string.IsNullOrEmpty(errText) ? string.Empty : $": {errText}");
        Logger.Warn($"CPU power: failed to activate power scheme {schemeGuid:D} ({errorDetail}).");
        return false;
    }

    private static void RollBackSettingBothSides(
        IPowerSchemeBackend backend,
        Guid schemeGuid,
        Guid settingGuid,
        string settingLabel,
        int? previousAc,
        int? previousDc,
        string logPrefix)
    {
        var wroteAny = false;
        try
        {
            if (previousAc.HasValue)
            {
                if (WriteSetting(backend, schemeGuid, settingGuid, settingLabel, isOnline: true, previousAc.Value, out var err))
                    wroteAny = true;
                else
                    Logger.Warn($"{logPrefix}: rollback of AC to {previousAc.Value} failed ({err}).");
            }

            if (previousDc.HasValue)
            {
                if (WriteSetting(backend, schemeGuid, settingGuid, settingLabel, isOnline: false, previousDc.Value, out var err))
                    wroteAny = true;
                else
                    Logger.Warn($"{logPrefix}: rollback of DC to {previousDc.Value} failed ({err}).");
            }

            if (wroteAny)
            {
                var rolledSides = (previousAc, previousDc) switch
                {
                    (int ac, int dc) => $"AC={ac}, DC={dc}",
                    (int ac, null) => $"AC={ac}",
                    (null, int dc) => $"DC={dc}",
                    _ => "none"
                };
                if (ActivateScheme(backend, schemeGuid, out var actErr))
                    Logger.Info($"{logPrefix}: rolled back {settingLabel} to {rolledSides} on scheme {schemeGuid:D}.");
                else
                    Logger.Warn($"{logPrefix}: rolled back {settingLabel} values but failed to reactivate scheme {schemeGuid:D} ({actErr}).");
            }
        }
        catch (Exception ex)
        {
            Logger.Warn($"{logPrefix}: rollback failed.", ex);
        }
    }

    private static (int ExitCode, string StdOut, string StdErr) RunPowerCfg(IPowerSchemeBackend backend, string arguments)
    {
        var result = backend.RunPowerCfg(arguments);
        if (result.ExitCode != 0)
        {
            var stderr = result.StdErr?.Trim() ?? string.Empty;
            var stdout = result.StdOut?.Trim() ?? string.Empty;
            var stdoutPart = string.IsNullOrEmpty(stdout) ? string.Empty : $", stdout: '{stdout}'";
            Logger.Warn($"CPU power: powercfg {arguments} failed (exit {result.ExitCode}, stderr: '{stderr}'{stdoutPart}).");
        }

        return result;
    }

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerGetActiveScheme(IntPtr userRootPowerKey, out IntPtr activePolicyGuid);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerReadACValueIndex(
        IntPtr rootPowerKey,
        ref Guid schemeGuid,
        ref Guid subGroupGuid,
        ref Guid powerSettingGuid,
        out uint valueIndex);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerReadDCValueIndex(
        IntPtr rootPowerKey,
        ref Guid schemeGuid,
        ref Guid subGroupGuid,
        ref Guid powerSettingGuid,
        out uint valueIndex);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerWriteACValueIndex(
        IntPtr rootPowerKey,
        ref Guid schemeGuid,
        ref Guid subGroupGuid,
        ref Guid powerSettingGuid,
        uint acValueIndex);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerWriteDCValueIndex(
        IntPtr rootPowerKey,
        ref Guid schemeGuid,
        ref Guid subGroupGuid,
        ref Guid powerSettingGuid,
        uint dcValueIndex);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerSetActiveScheme(
        IntPtr userRootPowerKey,
        ref Guid schemeGuid);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerEnumerate(
        IntPtr rootPowerKey,
        IntPtr schemeGuid,
        IntPtr subGroupOfPowerSettingsGuid,
        uint accessFlags,
        uint index,
        IntPtr buffer,
        ref uint bufferSize);

    [DllImport("powrprof.dll", EntryPoint = "PowerSetActiveOverlayScheme", SetLastError = true)]
    private static extern uint PowerSetActiveOverlayScheme(ref Guid overlaySchemeGuid);

    [DllImport("powrprof.dll", EntryPoint = "PowerGetActualOverlayScheme", SetLastError = true)]
    private static extern uint PowerGetActualOverlayScheme(out Guid actualOverlayGuid);

    [DllImport("powrprof.dll", EntryPoint = "PowerGetEffectiveOverlayScheme", SetLastError = true)]
    private static extern uint PowerGetEffectiveOverlayScheme(out Guid effectiveOverlayGuid);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerReadPossibleValue(
        IntPtr rootPowerKey,
        ref Guid subGroupGuid,
        ref Guid powerSettingGuid,
        out uint type,
        uint possibleSettingIndex,
        IntPtr buffer,
        ref uint bufferSize);

    [DllImport("powrprof.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint PowerReadPossibleFriendlyName(
        IntPtr rootPowerKey,
        ref Guid subGroupGuid,
        ref Guid powerSettingGuid,
        uint possibleSettingIndex,
        IntPtr buffer,
        ref uint bufferSize);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    internal static bool TryAcquirePowerLock(IPowerSchemeBackend backend, TimeSpan timeout, out IDisposable lockHandle)
    {
        if (SimulationRuntime.IsActive || !ReferenceEquals(backend, DefaultBackend))
        {
            if (Monitor.TryEnter(TestBackendGate, timeout))
            {
                lockHandle = new MonitorLockHandle(TestBackendGate);
                return true;
            }
            lockHandle = null!;
            return false;
        }

        if (TryAcquireMutex(timeout, out var mutex))
        {
            lockHandle = new MutexLockHandle(mutex);
            return true;
        }

        lockHandle = null!;
        return false;
    }

    private sealed class MonitorLockHandle : IDisposable
    {
        private readonly object _gate;
        private int _disposed;
        public MonitorLockHandle(object gate) => _gate = gate;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                Monitor.Exit(_gate);
        }
    }

    private sealed class MutexLockHandle : IDisposable
    {
        private readonly Mutex _mutex;
        private int _disposed;
        public MutexLockHandle(Mutex mutex) => _mutex = mutex;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                ReleaseMutex(_mutex);
        }
    }

    private static bool TryAcquireMutex(TimeSpan timeout, out Mutex mutex)
    {
        mutex = new Mutex(false, MutexName);
        try
        {
            if (mutex.WaitOne(timeout)) return true;
            mutex.Dispose();
            mutex = null!;
            return false;
        }
        catch (AbandonedMutexException)
        {
            // The previous owner died while holding it; we now own it.
            return true;
        }
        catch
        {
            mutex.Dispose();
            mutex = null!;
            return false;
        }
    }

    private static void ReleaseMutex(Mutex mutex)
    {
        try { mutex.ReleaseMutex(); } catch { /* not owned */ }
        finally { mutex.Dispose(); }
    }

    private sealed record BackupEntry(string Key, string SchemeGuid, string Side, string Kind, int Value);

    private sealed record SchemeSideBackupEntry(string Key, string SchemeGuid, string Side, int Value);

    public sealed record BoostModeOption(int Value, string Name)
    {
        // A ComboBox selection box renders ToString when only DisplayMemberPath is set, so the
        // dropdown would otherwise read BoostModeOption { Value = 2, Name = Aggressive }.
        public override string ToString() => Name;
    }

    public sealed record BoostModeSnapshot(
        IReadOnlyList<BoostModeOption> Options,
        int? AcValue,
        int? DcValue,
        bool UsedFallback,
        string? SchemeGuid,
        string? Error);

    public sealed record BoostApplyResult(bool Success, string Message, int Value);

    public sealed record BoostRestoreResult(bool Success, string Message);

    public sealed record EppSnapshot(int? AcPercent, int? DcPercent, bool HasBackup, string? SchemeGuid, string? Error);

    public sealed record EppApplyResult(bool Success, string Message, int Value);

    public sealed record EppRestoreResult(bool Success, string Message);

    /// <summary>Reads the active power scheme's AC/DC Energy Performance Preference (PERFEPP, 0..100).</summary>
    public static EppSnapshot GetEppSnapshot() => GetEppSnapshot(_backend, _backupStore);

    internal static EppSnapshot GetEppSnapshot(IPowerSchemeBackend backend, IPowerBackupStore? backupStore = null)
    {
        var store = ResolveBackupStore(backend, backupStore);
        Guid? schemeGuid = null;
        string? error = null;

        try
        {
            schemeGuid = GetActiveSchemeGuid(backend);
            if (!schemeGuid.HasValue)
                error = "Could not determine the active power scheme.";
        }
        catch (Exception ex)
        {
            error = ex.Message;
            Logger.Warn("CPU EPP: could not determine the active power scheme.", ex);
        }

        int? ac = null;
        int? dc = null;
        if (schemeGuid.HasValue)
        {
            try
            {
                ac = ReadSetting(backend, schemeGuid.Value, EppSettingGuid, EppSetting, isOnline: true);
                dc = ReadSetting(backend, schemeGuid.Value, EppSettingGuid, EppSetting, isOnline: false);
                if (!ac.HasValue && !dc.HasValue)
                    error ??= "Could not read current EPP values.";
            }
            catch (Exception ex)
            {
                error = ex.Message;
                Logger.Warn("CPU EPP: could not read the current EPP values.", ex);
            }
        }

        return new EppSnapshot(ac, dc, HasEppBackup(store), schemeGuid?.ToString("D"), error);
    }

    /// <summary>
    /// Returns true when the system is on AC power and the Windows <c>Best performance</c>
    /// AC power overlay (<c>ded574b5-45a0-4f42-8737-46345c09c238</c>) is active, which
    /// overrides <c>PERFEPP</c> and core parking on the active power scheme.
    /// </summary>
    public static bool IsBestPerformanceAcOverlayActive()
    {
        bool isAc;
        try
        {
            isAc = SimulationRuntime.ActiveBackend?.IsAcOnline
                ?? (System.Windows.Forms.SystemInformation.PowerStatus.PowerLineStatus ==
                    System.Windows.Forms.PowerLineStatus.Online);
        }
        catch
        {
            isAc = false;
        }

        return IsBestPerformanceAcOverlayActive(isAc);
    }

    internal static bool IsBestPerformanceAcOverlayActive(bool isAcPower, Func<string?>? overlayGuidReader = null)
    {
        if (!isAcPower)
            return false;

        string? raw;
        try
        {
            var reader = overlayGuidReader ?? ActiveAcOverlayReaderForTest ?? ReadActiveAcPowerOverlayGuidRaw;
            raw = reader();
        }
        catch (Exception ex)
        {
            Logger.Warn("CPU power: failed to read active AC power overlay GUID.", ex);
            return false;
        }

        return !string.IsNullOrWhiteSpace(raw) &&
               Guid.TryParse(raw.Trim(), out var parsed) &&
               parsed == BestPerformanceOverlayGuid;
    }

    internal static string? ReadActiveAcPowerOverlayGuidRaw()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(PowerSchemesRegPath, writable: false);
            if (key == null) return null;
            var raw = key.GetValue(ActiveOverlayAcValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
            if (string.IsNullOrWhiteSpace(raw)) return null;
            var trimmed = raw.Trim();
            return Guid.TryParse(trimmed, out _) ? trimmed : null;
        }
        catch (Exception ex)
        {
            Logger.Warn("CPU power: could not read ActiveOverlayAcPowerScheme from HKLM.", ex);
            return null;
        }
    }

    /// <summary>
    /// Applies the selected Windows EPP value (0..100%) to BOTH AC and DC on the active power scheme,
    /// plus best-effort hybrid E-core <c>PERFEPP1</c>, activates the scheme, and verifies read-back.
    /// </summary>
    public static Task<EppApplyResult> ApplyEppAsync(int percent) =>
        Task.Run(() => ApplyEpp(percent, isOnline: null, _backend, _backupStore));

    /// <summary>
    /// Applies the selected Windows EPP value (0..100%) to ONLY the active power source (AC when
    /// <paramref name="isOnline"/> is true; DC when false) on the active power scheme, leaving the other
    /// power source untouched.
    /// </summary>
    public static Task<EppApplyResult> ApplyEppAsync(bool isOnline, int percent) =>
        Task.Run(() => ApplyEpp(percent, isOnline, _backend, _backupStore));

    public static Task<EppRestoreResult> RestoreEppOriginalAsync() =>
        Task.Run(() => RestoreEppOriginal(_backend, _backupStore));

    private static bool HasEppBackup(IPowerBackupStore store) =>
        store.GetValueNames().Any(n => EppBackupRegex.IsMatch(n));

    /// <summary>
    /// Best-effort backup of original AC/DC EPP values before the first write.
    /// Logs a warning on read/persist failure and never blocks the user's explicit apply.
    /// </summary>
    private static void EnsureEppBackup(IPowerSchemeBackend backend, IPowerBackupStore store, Guid schemeGuid)
    {
        try
        {
            var scheme = schemeGuid.ToString("D");
            var acKey = $"{EppBackupPrefix}_{scheme}_AC";
            var dcKey = $"{EppBackupPrefix}_{scheme}_DC";
            var existingAc = store.GetInt(acKey, -1);
            var existingDc = store.GetInt(dcKey, -1);
            if (existingAc >= 0 && existingDc >= 0) return;

            var ac = ReadSetting(backend, schemeGuid, EppSettingGuid, EppSetting, isOnline: true);
            var dc = ReadSetting(backend, schemeGuid, EppSettingGuid, EppSetting, isOnline: false);
            if (!ac.HasValue || !dc.HasValue)
            {
                Logger.Warn($"CPU EPP: could not read current AC/DC values to back up scheme {scheme} " +
                            $"(AC={ac?.ToString() ?? "?"}, DC={dc?.ToString() ?? "?"}); continuing with apply.");
                return;
            }

            if (!store.TrySaveInt(acKey, ac.Value) || !store.TrySaveInt(dcKey, dc.Value))
            {
                Logger.Warn($"CPU EPP: could not persist backup for scheme {scheme}; continuing with apply.");
                store.Delete(acKey);
                store.Delete(dcKey);
                return;
            }

            if (store.GetInt(acKey, -1) != ac.Value || store.GetInt(dcKey, -1) != dc.Value)
            {
                Logger.Warn($"CPU EPP: backup verification failed for scheme {scheme}; continuing with apply.");
                store.Delete(acKey);
                store.Delete(dcKey);
                return;
            }

            Logger.Info($"CPU EPP: backed up scheme {scheme} (AC={ac.Value}%, DC={dc.Value}%).");
        }
        catch (Exception ex)
        {
            Logger.Warn($"CPU EPP: best-effort backup failed for scheme {schemeGuid:D}; continuing with apply.", ex);
        }
    }

    internal static EppApplyResult ApplyEpp(
        int rawPercent,
        IPowerSchemeBackend backend,
        IPowerBackupStore? backupStore = null) =>
        ApplyEpp(rawPercent, isOnline: null, backend, backupStore);

    internal static EppApplyResult ApplyEpp(
        int rawPercent,
        bool? isOnline,
        IPowerSchemeBackend backend,
        IPowerBackupStore? backupStore = null)
    {
        var store = ResolveBackupStore(backend, backupStore);
        var percent = Math.Clamp(rawPercent, MinPercent, MaxPercent);

        if (!TryAcquirePowerLock(backend, TimeSpan.FromSeconds(5), out var lockHandle))
        {
            Logger.Warn("CPU EPP: could not acquire power settings lock.");
            return new EppApplyResult(false, "Could not acquire power settings lock.", percent);
        }

        try
        {
            var schemeGuid = GetActiveSchemeGuid(backend);
            if (!schemeGuid.HasValue)
            {
                Logger.Warn("CPU EPP: could not determine active power scheme.");
                return new EppApplyResult(false, "Could not determine active power scheme.", percent);
            }

            EnsureEppBackup(backend, store, schemeGuid.Value);

            var writeAc = isOnline != false;
            var writeDc = isOnline != true;

            int? previousAc = writeAc ? ReadSetting(backend, schemeGuid.Value, EppSettingGuid, EppSetting, isOnline: true) : null;
            int? previousDc = writeDc ? ReadSetting(backend, schemeGuid.Value, EppSettingGuid, EppSetting, isOnline: false) : null;

            if (writeAc && !WriteSetting(backend, schemeGuid.Value, EppSettingGuid, EppSetting, isOnline: true, percent, out var acErr))
            {
                Logger.Warn($"CPU EPP: failed to write AC={percent}% on scheme {schemeGuid.Value:D}: {acErr}");
                return new EppApplyResult(false, $"Failed to write AC EPP ({acErr}).", percent);
            }

            if (writeDc && !WriteSetting(backend, schemeGuid.Value, EppSettingGuid, EppSetting, isOnline: false, percent, out var dcErr))
            {
                if (writeAc)
                {
                    Logger.Warn($"CPU EPP: failed to write DC={percent}% on scheme {schemeGuid.Value:D}: {dcErr}; rolling back AC.");
                    RollBackSettingBothSides(backend, schemeGuid.Value, EppSettingGuid, EppSetting, previousAc, previousDc: null, "CPU EPP");
                }
                else
                {
                    Logger.Warn($"CPU EPP: failed to write DC={percent}% on scheme {schemeGuid.Value:D}: {dcErr}");
                }
                return new EppApplyResult(false, $"Failed to write DC EPP ({dcErr}).", percent);
            }

            // Hybrid Intel E-cores (PERFEPP1): best-effort, never fails or rolls back primary.
            TryWriteSecondarySetting(
                backend,
                schemeGuid.Value,
                Epp1SettingGuid,
                Epp1Setting,
                percent,
                "CPU EPP",
                writeAcOnly: isOnline == true,
                writeDcOnly: isOnline == false);

            if (!ActivateScheme(backend, schemeGuid.Value, out var activateErr))
            {
                Logger.Warn($"CPU EPP: failed to activate scheme {schemeGuid.Value:D} after writing {percent}% ({activateErr}); rolling back.");
                RollBackSettingBothSides(backend, schemeGuid.Value, EppSettingGuid, EppSetting, previousAc, previousDc, "CPU EPP");
                return new EppApplyResult(false, $"Failed to activate power scheme ({activateErr}).", percent);
            }

            if (isOnline == true)
            {
                var appliedAc = ReadSetting(backend, schemeGuid.Value, EppSettingGuid, EppSetting, isOnline: true);
                if (appliedAc == percent)
                {
                    Logger.Info($"CPU EPP: applied AC={percent}% on scheme {schemeGuid.Value:D}.");
                    return new EppApplyResult(true, $"EPP set to {percent}% (AC).", percent);
                }

                Logger.Warn($"CPU EPP: verification failed on scheme {schemeGuid.Value:D} " +
                            $"(wanted AC={percent}%, read AC={appliedAc?.ToString() ?? "?"}); rolling back AC.");
                RollBackSettingBothSides(backend, schemeGuid.Value, EppSettingGuid, EppSetting, previousAc, previousDc: null, "CPU EPP");
                return new EppApplyResult(
                    false,
                    $"Windows did not keep EPP {percent}% (AC={appliedAc?.ToString() ?? "?"}).",
                    percent);
            }

            if (isOnline == false)
            {
                var appliedDc = ReadSetting(backend, schemeGuid.Value, EppSettingGuid, EppSetting, isOnline: false);
                if (appliedDc == percent)
                {
                    Logger.Info($"CPU EPP: applied DC={percent}% on scheme {schemeGuid.Value:D}.");
                    return new EppApplyResult(true, $"EPP set to {percent}% (Battery).", percent);
                }

                Logger.Warn($"CPU EPP: verification failed on scheme {schemeGuid.Value:D} " +
                            $"(wanted DC={percent}%, read DC={appliedDc?.ToString() ?? "?"}); rolling back DC.");
                RollBackSettingBothSides(backend, schemeGuid.Value, EppSettingGuid, EppSetting, previousAc: null, previousDc, "CPU EPP");
                return new EppApplyResult(
                    false,
                    $"Windows did not keep EPP {percent}% (DC={appliedDc?.ToString() ?? "?"}).",
                    percent);
            }

            var appliedBothAc = ReadSetting(backend, schemeGuid.Value, EppSettingGuid, EppSetting, isOnline: true);
            var appliedBothDc = ReadSetting(backend, schemeGuid.Value, EppSettingGuid, EppSetting, isOnline: false);
            if (appliedBothAc == percent && appliedBothDc == percent)
            {
                Logger.Info($"CPU EPP: applied AC={percent}%, DC={percent}% on scheme {schemeGuid.Value:D}.");
                return new EppApplyResult(true, $"EPP set to {percent}% (AC & Battery).", percent);
            }

            Logger.Warn($"CPU EPP: verification failed on scheme {schemeGuid.Value:D} " +
                        $"(wanted AC/DC={percent}%, read AC={appliedBothAc?.ToString() ?? "?"}, DC={appliedBothDc?.ToString() ?? "?"}); rolling back.");
            RollBackSettingBothSides(backend, schemeGuid.Value, EppSettingGuid, EppSetting, previousAc, previousDc, "CPU EPP");
            return new EppApplyResult(
                false,
                $"Windows did not keep EPP {percent}% (AC={appliedBothAc?.ToString() ?? "?"}, DC={appliedBothDc?.ToString() ?? "?"}).",
                percent);
        }
        catch (Exception ex)
        {
            Logger.Warn("CPU EPP: apply failed.", ex);
            return new EppApplyResult(false, ex.Message, percent);
        }
        finally
        {
            lockHandle.Dispose();
        }
    }

    internal static EppRestoreResult RestoreEppOriginal(IPowerSchemeBackend backend, IPowerBackupStore store)
    {
        if (!TryAcquirePowerLock(backend, TimeSpan.FromSeconds(3), out var lockHandle))
        {
            Logger.Warn("CPU EPP: could not acquire power settings lock for restore.");
            return new EppRestoreResult(false, "Could not acquire power settings lock.");
        }

        try
        {
            var entries = new List<SchemeSideBackupEntry>();
            foreach (var name in store.GetValueNames())
            {
                var m = EppBackupRegex.Match(name);
                if (!m.Success) continue;
                var val = store.GetInt(name, -1);
                if (val is >= 0 and <= 100)
                    entries.Add(new SchemeSideBackupEntry(name, m.Groups["guid"].Value, m.Groups["side"].Value.ToUpperInvariant(), val));
            }

            if (entries.Count == 0)
                return new EppRestoreResult(true, "No EPP backup found.");

            var restoredSchemes = 0;
            var failedSchemes = 0;
            Guid? activeScheme = null;
            try { activeScheme = GetActiveSchemeGuid(backend); }
            catch (Exception ex) { Logger.Warn("CPU EPP: could not read active scheme before restore.", ex); }

            foreach (var group in entries.GroupBy(e => e.SchemeGuid, StringComparer.OrdinalIgnoreCase))
            {
                var ac = group.FirstOrDefault(e => e.Side == "AC");
                var dc = group.FirstOrDefault(e => e.Side == "DC");
                if (ac == null || dc == null || !Guid.TryParse(group.Key, out var schemeGuid))
                {
                    failedSchemes++;
                    Logger.Warn($"CPU EPP: backup for scheme {group.Key} is incomplete or invalid; backups retained.");
                    continue;
                }

                var acOk = WriteSetting(backend, schemeGuid, EppSettingGuid, EppSetting, isOnline: true, ac.Value, out var acError);
                if (!acOk)
                    Logger.Warn($"CPU EPP: failed to restore AC={ac.Value}% on scheme {group.Key}: {acError}");

                var dcOk = WriteSetting(backend, schemeGuid, EppSettingGuid, EppSetting, isOnline: false, dc.Value, out var dcError);
                if (!dcOk)
                    Logger.Warn($"CPU EPP: failed to restore DC={dc.Value}% on scheme {group.Key}: {dcError}");

                var ok = acOk && dcOk;
                if (ok)
                {
                    TryWriteSecondarySetting(backend, schemeGuid, Epp1SettingGuid, Epp1Setting, ac.Value, "CPU EPP restore AC", writeAcOnly: true);
                    TryWriteSecondarySetting(backend, schemeGuid, Epp1SettingGuid, Epp1Setting, dc.Value, "CPU EPP restore DC", writeDcOnly: true);

                    if (ReadSetting(backend, schemeGuid, EppSettingGuid, EppSetting, isOnline: true) != ac.Value) ok = false;
                    if (ReadSetting(backend, schemeGuid, EppSettingGuid, EppSetting, isOnline: false) != dc.Value) ok = false;

                    if (!ok)
                        Logger.Warn($"CPU EPP: restore verification failed for scheme {group.Key}; backups retained.");
                }
                else
                {
                    Logger.Warn($"CPU EPP: could not fully restore scheme {group.Key}; backups retained.");
                }

                if (ok)
                {
                    foreach (var entry in group) store.Delete(entry.Key);
                    restoredSchemes++;
                    Logger.Info($"CPU EPP: restored scheme {group.Key} to AC={ac.Value}%, DC={dc.Value}%.");
                }
                else
                {
                    failedSchemes++;
                }
            }

            if (activeScheme.HasValue && !ActivateScheme(backend, activeScheme.Value, out var actErr))
                Logger.Warn($"CPU EPP: could not reactivate active scheme {activeScheme.Value:D} after restore ({actErr}).");

            return failedSchemes > 0
                ? new EppRestoreResult(false,
                    $"Restored {restoredSchemes} scheme(s), but {failedSchemes} could not be restored. Backups were kept.")
                : new EppRestoreResult(true, "Original EPP values restored.");
        }
        catch (Exception ex)
        {
            Logger.Warn("CPU EPP: restore failed.", ex);
            return new EppRestoreResult(false, ex.Message);
        }
        finally
        {
            lockHandle.Dispose();
        }
    }

    // -------------------------------------------------------------------------
    // Legacy NitroSense 3.1 Windows Power Plan switching (with S0ix Overlay & EPP fallback)
    // -------------------------------------------------------------------------

    internal static Guid MapProfileToWindowsSchemeGuid(PowerProfile profile) => profile switch
    {
        PowerProfile.Quiet or PowerProfile.Eco => PowerSaverSchemeGuid,
        PowerProfile.Performance or PowerProfile.Turbo => HighPerformanceSchemeGuid,
        _ => BalancedSchemeGuid
    };

    internal static Guid MapProfileToOverlayGuid(PowerProfile profile) => profile switch
    {
        PowerProfile.Quiet or PowerProfile.Eco => BetterBatteryOverlayGuid,
        PowerProfile.Performance or PowerProfile.Turbo => BestPerformanceOverlayGuid,
        _ => BalancedOverlayGuid
    };

    internal static PowerProfile? MapWindowsSchemeGuidToProfile(Guid schemeGuid)
    {
        if (schemeGuid == PowerSaverSchemeGuid) return PowerProfile.Quiet;
        if (schemeGuid == BalancedSchemeGuid) return PowerProfile.Balanced;
        if (schemeGuid == HighPerformanceSchemeGuid) return PowerProfile.Performance;
        return null;
    }

    internal static PowerProfile? MapOverlayGuidToProfile(Guid overlayGuid)
    {
        if (overlayGuid == BetterBatteryOverlayGuid) return PowerProfile.Quiet;
        if (overlayGuid == BalancedOverlayGuid) return PowerProfile.Balanced;
        if (overlayGuid == BestPerformanceOverlayGuid) return PowerProfile.Performance;
        return null;
    }

    internal static int MapProfileToFallbackEpp(PowerProfile profile) => profile switch
    {
        PowerProfile.Quiet or PowerProfile.Eco => 75,
        PowerProfile.Performance or PowerProfile.Turbo => 0,
        _ => 50
    };

    /// <summary>Returns the currently active Windows power scheme GUID in standard D-format, or null.</summary>
    public static string? GetActiveSchemeGuidString() => GetActiveSchemeGuidString(_backend);

    internal static string? GetActiveSchemeGuidString(IPowerSchemeBackend backend) =>
        GetActiveSchemeGuid(backend)?.ToString("D");

    /// <summary>
    /// Reads the active Windows Power Plan (and Windows 11 Power Overlay when classic Power Saver /
    /// High Performance plans are hidden on Modern Standby) and maps it to a <see cref="PowerProfile"/>.
    /// </summary>
    public static PowerProfile? GetActiveWindowsPowerPlanProfile() =>
        GetActiveWindowsPowerPlanProfile(_backend);

    internal static PowerProfile? GetActiveWindowsPowerPlanProfile(IPowerSchemeBackend backend)
    {
        try
        {
            var activeGuid = GetActiveSchemeGuid(backend);
            if (!activeGuid.HasValue)
                return null;

            if (activeGuid.Value == PowerSaverSchemeGuid)
                return PowerProfile.Quiet;
            if (activeGuid.Value == HighPerformanceSchemeGuid)
                return PowerProfile.Performance;

            if (activeGuid.Value == BalancedSchemeGuid)
            {
                var schemes = SafeEnumerateSchemes(backend);
                bool classicPlansHidden = schemes.Count == 0 ||
                    !schemes.Contains(PowerSaverSchemeGuid) ||
                    !schemes.Contains(HighPerformanceSchemeGuid);

                if (classicPlansHidden && TryGetActiveOverlayGuid(backend, out var overlayGuid))
                {
                    var overlayProfile = MapOverlayGuidToProfile(overlayGuid);
                    if (overlayProfile.HasValue)
                        return overlayProfile.Value;
                }

                return PowerProfile.Balanced;
            }

            return null;
        }
        catch (Exception ex)
        {
            Logger.Warn("WindowsPowerPlan: could not read active Windows power plan.", ex);
            return null;
        }
    }

    /// <summary>
    /// Switches the Windows Power Plan for legacy NitroSense 3.1 models (Quiet = Power Saver,
    /// Balanced = Balanced, Performance = High Performance), falling back to Windows 11 Power
    /// Overlay on Modern Standby (S0ix) when classic plans are hidden, and finally to PERFEPP.
    /// </summary>
    public static bool SetWindowsPowerPlan(PowerProfile profile) =>
        SetWindowsPowerPlan(profile, _backend, _backupStore);

    internal static bool SetWindowsPowerPlan(
        PowerProfile profile,
        IPowerSchemeBackend backend,
        IPowerBackupStore? backupStore = null)
    {
        var store = ResolveBackupStore(backend, backupStore);
        if (!TryAcquirePowerLock(backend, TimeSpan.FromSeconds(5), out var lockHandle))
        {
            Logger.Warn($"WindowsPowerPlan: could not acquire power settings lock to switch to {profile}.");
            return false;
        }

        try
        {
            var targetScheme = MapProfileToWindowsSchemeGuid(profile);
            var schemes = SafeEnumerateSchemes(backend);
            bool hasPowerSaver = schemes.Contains(PowerSaverSchemeGuid);
            bool hasHighPerformance = schemes.Contains(HighPerformanceSchemeGuid);
            bool hasTargetClassicScheme = schemes.Contains(targetScheme);

            // Step 1: Classic Windows Power Plan when present in OS (PowerEnumerate).
            if (hasTargetClassicScheme)
            {
                if (ActivateScheme(backend, targetScheme, out var activateErr))
                {
                    // On Modern Standby (S0ix), Balanced exists while Power Saver / High Performance are hidden;
                    // reset the Windows 11 Power Overlay back to Balanced so returning from Quiet/Performance works,
                    // and if the overlay API is unavailable, reset PERFEPP back to Balanced (50%) for symmetry.
                    if (targetScheme == BalancedSchemeGuid && (!hasPowerSaver || !hasHighPerformance))
                    {
                        var overlayErr = TrySetOverlayScheme(backend, BalancedOverlayGuid);
                        if (overlayErr != 0)
                        {
                            Logger.Info(
                                $"WindowsPowerPlan: Balanced scheme activated, overlay reset returned error {overlayErr} (0x{overlayErr:X8}); resetting PERFEPP to Balanced.");
                            ApplyWindowsPowerPlanEppFallbackLocked(PowerProfile.Balanced, backend, store);
                        }
                    }

                    Logger.Info($"WindowsPowerPlan: activated classic scheme {targetScheme:D} for {profile}.");
                    return true;
                }

                Logger.Warn(
                    $"WindowsPowerPlan: classic scheme {targetScheme:D} for {profile} failed ({activateErr}); trying Power Overlay fallback.");
            }
            else
            {
                Logger.Info(
                    $"WindowsPowerPlan: classic scheme {targetScheme:D} for {profile} is not present in PowerEnumerate " +
                    $"(enumerated {schemes.Count} scheme(s)); trying Windows 11 Power Overlay fallback.");
            }

            // Step 2: Windows 11 Modern Standby (S0ix) Power Overlay fallback.
            var activeBefore = GetActiveSchemeGuid(backend);
            if (activeBefore != BalancedSchemeGuid && (schemes.Count == 0 || schemes.Contains(BalancedSchemeGuid)))
            {
                if (!ActivateScheme(backend, BalancedSchemeGuid, out var balErr))
                {
                    Logger.Warn(
                        $"WindowsPowerPlan: could not activate Balanced scheme {BalancedSchemeGuid:D} before applying overlay ({balErr}).");
                }
            }

            var targetOverlay = MapProfileToOverlayGuid(profile);
            var setOverlayErr = TrySetOverlayScheme(backend, targetOverlay);
            if (setOverlayErr == 0)
            {
                Logger.Info($"WindowsPowerPlan: applied Windows Power Overlay {targetOverlay:D} for {profile}.");
                return true;
            }

            Logger.Warn(
                $"WindowsPowerPlan: PowerSetActiveOverlayScheme({targetOverlay:D}) failed with error {setOverlayErr} " +
                $"(0x{setOverlayErr:X8}); falling back to PERFEPP.");

            // Step 3: Clean PERFEPP fallback when both classic schemes and Power Overlay are unavailable.
            return ApplyWindowsPowerPlanEppFallbackLocked(profile, backend, store);
        }
        catch (Exception ex)
        {
            Logger.Warn($"WindowsPowerPlan: failed to switch power plan to {profile}.", ex);
            return false;
        }
        finally
        {
            lockHandle.Dispose();
        }
    }

    private static IReadOnlyList<Guid> SafeEnumerateSchemes(IPowerSchemeBackend backend)
    {
        try
        {
            return backend.EnumerateSchemes() ?? Array.Empty<Guid>();
        }
        catch (Exception ex)
        {
            Logger.Warn("WindowsPowerPlan: EnumerateSchemes threw.", ex);
            return Array.Empty<Guid>();
        }
    }

    private static uint TrySetOverlayScheme(IPowerSchemeBackend backend, Guid overlayGuid)
    {
        try
        {
            return backend.SetActiveOverlayScheme(overlayGuid);
        }
        catch (Exception ex)
        {
            Logger.Warn($"WindowsPowerPlan: SetActiveOverlayScheme({overlayGuid:D}) threw.", ex);
            return ErrorNotFound;
        }
    }

    private static bool TryGetActiveOverlayGuid(IPowerSchemeBackend backend, out Guid overlayGuid)
    {
        overlayGuid = Guid.Empty;
        try
        {
            if (backend.GetActualOverlayScheme(out var actual) == 0)
            {
                overlayGuid = actual;
                return true;
            }
        }
        catch
        {
            // Fall through to PowerGetEffectiveOverlayScheme.
        }

        try
        {
            if (backend.GetEffectiveOverlayScheme(out var effective) == 0)
            {
                overlayGuid = effective;
                return true;
            }
        }
        catch
        {
            // Overlay query unavailable on this OS.
        }

        return false;
    }

    private static bool ApplyWindowsPowerPlanEppFallbackLocked(
        PowerProfile profile,
        IPowerSchemeBackend backend,
        IPowerBackupStore store)
    {
        var schemeGuid = GetActiveSchemeGuid(backend);
        if (!schemeGuid.HasValue)
        {
            Logger.Warn($"WindowsPowerPlan: PERFEPP fallback for {profile} could not determine active power scheme.");
            return false;
        }

        var epp = MapProfileToFallbackEpp(profile);
        EnsureEppBackup(backend, store, schemeGuid.Value);

        var acOk = WriteSetting(backend, schemeGuid.Value, EppSettingGuid, EppSetting, isOnline: true, epp, out var acErr);
        var dcOk = WriteSetting(backend, schemeGuid.Value, EppSettingGuid, EppSetting, isOnline: false, epp, out var dcErr);
        if (!acOk && !dcOk)
        {
            Logger.Warn($"WindowsPowerPlan: PERFEPP fallback failed for {profile} (AC={acErr}, DC={dcErr}).");
            return false;
        }

        TryWriteSecondarySetting(backend, schemeGuid.Value, Epp1SettingGuid, Epp1Setting, epp, "WindowsPowerPlan EPP fallback");

        if (!ActivateScheme(backend, schemeGuid.Value, out var actErr))
        {
            Logger.Warn($"WindowsPowerPlan: PERFEPP fallback could not reactivate scheme {schemeGuid.Value:D} ({actErr}).");
            return false;
        }

        Logger.Info($"WindowsPowerPlan: applied PERFEPP={epp}% fallback for {profile} on scheme {schemeGuid.Value:D}.");
        return true;
    }
}
