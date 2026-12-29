using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using NHelper.Diagnostics;
using NHelper.Simulation;

namespace NHelper.Managers;

public enum CpuTelemetrySource
{
    EcWmi,
    PawnIoSmu
}

public readonly record struct CpuTelemetrySample(
    double TempC,
    double? PowerWatts,
    int? ClockMhz,
    CpuTelemetrySource Source);

public readonly record struct AmdExtendedTelemetry(
    double? CoreVoltageV,
    double? StapmLimitW,
    double? SlowLimitW,
    double? FastLimitW,
    AmdIgpuSample? Igpu);

/// <summary>
/// Direct AMD Ryzen (Zen families 17h-1Ah, including Ryzen 7 8845HS Hawk Point) CPU telemetry
/// over signed PawnIO AMDFamily17.bin:
/// - Tctl/Tdie die temperature at 0.125 C resolution (SMN 0x00059800, Linux k10temp formula)
/// - Real-time package power in Watts via AMD RAPL MSRs (0xC0010299 / 0xC001029B)
/// - Effective clock MHz (APERF/MPERF MSR delta with zero-driver Windows fallback)
/// Automatically and silently degrades to Acer EC WMI when PawnIO is absent or paused for anti-cheat.
/// </summary>
public static class AmdCpuTelemetry
{
    private const uint SmnThmTconCurTmp = 0x00059800;
    private const uint MsrAmdPwrUnit = 0xC0010299;
    private const uint MsrAmdPkgEnergyStat = 0xC001029B;
    private const uint MsrAmdHwPstateStatus = 0xC0010293;
    private const uint MsrMperfRo = 0xC00000E7;
    private const uint MsrAperfRo = 0xC00000E8;

    private static readonly object Gate = new();
    private static int? _cachedCodeName;
    private static double? _energyUnitJoules;
    private static uint? _lastPkgEnergy;
    private static long _lastEnergyTicks;
    private static ulong? _lastAperf;
    private static ulong? _lastMperf;
    private static ushort? _lastPinnedGroup;
    private static ulong _lastPinnedMask;
    private static int? _nominalBaseMhz;
    private static PerformanceCounter? _perfCounter;
    private static bool _perfCounterInitAttempted;
    private static bool _firstSampleLogged;
    private static bool _extendedSampleLogged;
    private static bool _smnMissLogged;
    private static int _pawnIoSampleCount;

    /// <summary>
    /// Decodes AMD THM_TCON_CUR_TMP (0x00059800) into degrees Celsius at 0.125 C precision.
    /// Returns null for invalid bus-clash readings (e.g. 0xFFFFFFFF -> 206.9 C).
    /// </summary>
    internal static double? DecodeAmdTctl(uint raw)
    {
        var celsius = (raw >> 21) * 0.125;
        // Range select (bit 19) or both TJ select bits (17:16) carry a 49 C offset.
        if ((raw & (1u << 19)) != 0 || (raw & (3u << 16)) == 3u << 16)
            celsius -= 49.0;

        return celsius is > 0.0 and <= 150.0 ? Math.Round(celsius, 1) : null;
    }

    /// <summary>Extracts energy step (Joules per LSB) from MSR_AMD_RAPL_POWER_UNIT (0xC0010299).</summary>
    internal static double? ExtractRaplEnergyUnit(ulong pwrUnitMsr)
    {
        var shift = (int)((pwrUnitMsr >> 8) & 0x1F);
        if (shift is <= 0 or > 30) return null;
        return 1.0 / (1UL << shift);
    }

    /// <summary>Computes average package power in Watts across a 32-bit wraparound-safe energy delta.</summary>
    internal static double? ComputeRaplWatts(uint prevEnergy, uint currEnergy, double energyUnitJoules, double elapsedSeconds)
    {
        if (elapsedSeconds < 0.05 || elapsedSeconds > 30.0 || energyUnitJoules <= 0) return null;
        var delta = unchecked(currEnergy - prevEnergy);
        var watts = delta * energyUnitJoules / elapsedSeconds;
        return watts is >= 0.0 and <= 200.0 ? Math.Round(watts, 1) : null;
    }

    /// <summary>Computes effective clock MHz from APERF/MPERF deltas against nominal base MHz.</summary>
    internal static int? ComputeEffectiveClockMhz(ulong prevAperf, ulong currAperf, ulong prevMperf, ulong currMperf, int baseMhz)
    {
        if (baseMhz is < 500 or > 6000) return null;
        var dAperf = unchecked(currAperf - prevAperf);
        var dMperf = unchecked(currMperf - prevMperf);
        if (dMperf == 0) return null;
        var ratio = (double)dAperf / dMperf;
        var mhz = (int)Math.Round(baseMhz * ratio);
        return mhz is >= 300 and <= 6500 ? mhz : null;
    }

    /// <summary>
    /// Decodes CPU Core VID from MSRC001_0293 (Hardware P-State Status).
    /// Zen 4+ (Phoenix / Hawk Point / Strix) uses 9-bit SVI3 (0.245 V + 5 mV * VID);
    /// earlier Zen 2/3 families use 8-bit SVI2 (1.55 V - 6.25 mV * VID).
    /// </summary>
    internal static double? DecodeAmdCoreVoltageV(ulong hwPstateMsr, bool isSvi3)
    {
        double volts;
        if (isSvi3)
        {
            var vid = ((hwPstateMsr >> 14) & 0xFFUL) | (((hwPstateMsr >> 32) & 0x1UL) << 8);
            if (vid == 0) return null;
            volts = 0.245 + (vid * 0.005);
        }
        else
        {
            var vid = (hwPstateMsr >> 14) & 0xFFUL;
            if (vid == 0) return null;
            volts = 1.55 - (vid * 0.00625);
        }

        return volts is >= 0.45 and <= 1.60 ? Math.Round(volts, 3) : null;
    }

    /// <summary>
    /// Extracts the universal leading power limit floats from AMD mobile PM tables
    /// (0x00 = STAPM limit, 0x08 = Fast PPT limit, 0x10 = Slow PPT limit).
    /// </summary>
    internal static (double? StapmW, double? SlowW, double? FastW) ParsePmTableLimits(ReadOnlySpan<float> floats)
    {
        if (floats.Length < 6) return (null, null, null);

        static double? ValidLimit(float v, float maxW) =>
            float.IsFinite(v) && v >= 5f && v <= maxW ? Math.Round(v, 0) : null;

        var stapm = ValidLimit(floats[0], 150f);
        var fast = ValidLimit(floats[2], 200f);
        var slow = ValidLimit(floats[4], 150f);
        return (stapm, slow, fast);
    }

    /// <summary>
    /// Extracts the stock Tctl thermal limit (°C) from verified RyzenAdj PM table version layouts:
    /// index 16 (byte 0x40) on Renoir/Cezanne/Rembrandt/Phoenix/Hawk Point/Strix Point/Krackan Point,
    /// index 10 (byte 0x28) on Dragon Range/Raphael, and index 22 (byte 0x58) on Raven/Picasso/Strix Halo.
    /// Returns <see langword="null"/> for unknown versions, short buffers, or out-of-range values.
    /// </summary>
    internal static double? ParsePmTableTempLimit(ReadOnlySpan<float> floats, uint? tableVersion)
    {
        if (tableVersion is not { } version)
            return null;

        int index = version switch
        {
            (>= 0x00370000u and <= 0x00370005u)
            or 0x003F0000u
            or (>= 0x00400001u and <= 0x00400005u)
            or (>= 0x00450004u and <= 0x00450005u)
            or (>= 0x004C0006u and <= 0x004C0009u)
            or 0x005D0008u
            or 0x005D0009u
            or 0x005D000Bu
            or 0x00650005u => 16,

            0x00540208u => 10,

            (>= 0x001E0001u and <= 0x001E0005u)
            or 0x001E000Au
            or 0x001E0101u
            or 0x0064020Cu => 22,

            _ => -1
        };

        if (index < 0 || floats.Length <= index)
            return null;

        var v = floats[index];
        return float.IsFinite(v) && v >= 50f && v <= 105f ? Math.Round(v, 0) : null;
    }

    /// <summary>Clears delta baselines (called when PawnIO is paused/restarted or after sleep).</summary>
    public static void ResetBaselines()
    {
        lock (Gate)
        {
            _lastPkgEnergy = null;
            _lastEnergyTicks = 0;
            _lastAperf = null;
            _lastMperf = null;
            _lastPinnedGroup = null;
            _lastPinnedMask = 0;
            _energyUnitJoules = null;
            _cachedCodeName = null;
            _firstSampleLogged = false;
            _extendedSampleLogged = false;
            _smnMissLogged = false;
            _pawnIoSampleCount = 0;
        }
    }

    /// <summary>
    /// Reads extended AMD Ryzen telemetry: Core Voltage (Vcore), live SMU STAPM/Slow/Fast
    /// wattage ceilings from the PM table, and zero-driver Radeon 780M iGPU load/VRAM.
    /// </summary>
    public static AmdExtendedTelemetry ReadExtendedTelemetry()
    {
        if (SimulationRuntime.ActiveBackend is { } sim)
            return sim.ReadSimulatedAmdExtendedTelemetry();

        var igpu = AmdIgpuTelemetry.ReadSample();

        if (!PawnIo.HasAmdCpu || PawnIo.IsAntiCheatPaused || !PawnIo.IsInstalled)
            return new AmdExtendedTelemetry(null, null, null, null, igpu);

        double? vcore = null;
        double? stapm = null;
        double? slow = null;
        double? fast = null;

        lock (Gate)
        {
            if (_cachedCodeName is null)
                _cachedCodeName = PawnIo.GetRyzenCodeName();

            var isSvi3 = _cachedCodeName is >= 23; // Phoenix (23), Phoenix2 (24), Hawk Point (30), Strix+
            var pstateMsr = PawnIo.ReadAmdMsr(MsrAmdHwPstateStatus);
            if (pstateMsr is { } rawMsr)
                vcore = DecodeAmdCoreVoltageV(rawMsr, isSvi3);
        }

        var pmFloats = PawnIo.ReadRyzenPmTable(32);
        if (pmFloats is { Length: >= 6 })
        {
            (stapm, slow, fast) = ParsePmTableLimits(pmFloats);
            if (stapm.HasValue && slow.HasValue && fast.HasValue)
            {
                var tempLimit = ParsePmTableTempLimit(pmFloats, PawnIo.RyzenPmTableVersion);
                AmdRyzenSmuManager.TryCaptureStockBaseline(stapm, slow, fast, tempLimit);
            }
        }

        lock (Gate)
        {
            if (!_extendedSampleLogged && (vcore.HasValue || stapm.HasValue))
            {
                _extendedSampleLogged = true;
                Logger.Info($"AMD Extended Telemetry: Vcore={(vcore.HasValue ? $"{vcore.Value:0.000}V" : "n/a")}, " +
                            $"PM Limits={(stapm.HasValue ? $"{stapm:0}/{slow:0}/{fast:0}W" : "n/a")}, " +
                            $"CodeName={_cachedCodeName?.ToString() ?? "?"}.");
            }
        }

        return new AmdExtendedTelemetry(vcore, stapm, slow, fast, igpu);
    }

    internal static bool SmnMissLoggedForTest
    {
        get { lock (Gate) return _smnMissLogged; }
    }

    /// <summary>
    /// Lightweight CPU die temperature read for background fan control (SMN Tctl only, zero PDH
    /// or RAPL/APERF overhead), falling back to Acer EC WMI when PawnIO is unavailable or SMU
    /// polling is suppressed during an EC power-mode transition / active SMU apply.
    /// </summary>
    public static double ReadTemperatureOnly(int ecFallbackTempC)
    {
        if (SimulationRuntime.ActiveBackend is { } sim)
            return sim.CpuTempC;

        if (!PawnIo.HasAmdCpu || PawnIo.IsAntiCheatPaused || !PawnIo.IsInstalled)
            return ecFallbackTempC;

        lock (Gate)
        {
            return ReadTemperatureOnlyCore(
                ecFallbackTempC,
                PawnIo.IsSmuPollingSuppressed,
                PawnIo.ReadAmdSmn);
        }
    }

    internal static double ReadTemperatureOnlyCore(
        int ecFallbackTempC,
        bool smuPollingSuppressed,
        Func<uint, uint?> readSmn)
    {
        if (smuPollingSuppressed)
            return ecFallbackTempC;

        var rawTemp = readSmn(SmnThmTconCurTmp);
        if (rawTemp is { } r && DecodeAmdTctl(r) is { } tctl)
            return tctl;

        return ecFallbackTempC;
    }

    public static CpuTelemetrySample ReadSample(int ecFallbackTempC)
    {
        if (SimulationRuntime.ActiveBackend is { } sim)
            return sim.ReadSimulatedCpuSample(ecFallbackTempC);

        lock (Gate)
        {
            if (!PawnIo.HasAmdCpu || PawnIo.IsAntiCheatPaused || !PawnIo.IsInstalled)
            {
                return new CpuTelemetrySample(ecFallbackTempC, null, ReadWindowsClockMhzLocked(), CpuTelemetrySource.EcWmi);
            }

            return ReadSampleCoreLocked(
                ecFallbackTempC,
                PawnIo.IsSmuPollingSuppressed,
                PawnIo.ReadAmdSmn,
                ReadRaplWattsLocked,
                ReadMsrEffectiveClockLocked,
                ReadWindowsClockMhzLocked);
        }
    }

    internal static CpuTelemetrySample ReadSampleCore(
        int ecFallbackTempC,
        bool smuPollingSuppressed,
        Func<uint, uint?> readSmn,
        Func<double?> readRaplWatts,
        Func<int?> readMsrClock,
        Func<int?> readWindowsClock)
    {
        lock (Gate)
        {
            return ReadSampleCoreLocked(
                ecFallbackTempC,
                smuPollingSuppressed,
                readSmn,
                readRaplWatts,
                readMsrClock,
                readWindowsClock);
        }
    }

    private static CpuTelemetrySample ReadSampleCoreLocked(
        int ecFallbackTempC,
        bool smuPollingSuppressed,
        Func<uint, uint?> readSmn,
        Func<double?> readRaplWatts,
        Func<int?> readMsrClock,
        Func<int?> readWindowsClock)
    {
        if (smuPollingSuppressed)
        {
            var suppressedWatts = readRaplWatts();
            var suppressedClock = readMsrClock() ?? readWindowsClock();
            return new CpuTelemetrySample(
                ecFallbackTempC,
                suppressedWatts,
                suppressedClock,
                CpuTelemetrySource.EcWmi);
        }

        double? tctl = null;
        var rawTemp = readSmn(SmnThmTconCurTmp);
        if (rawTemp is { } r)
            tctl = DecodeAmdTctl(r);

        if (tctl is null)
        {
            if (!_smnMissLogged)
            {
                _smnMissLogged = true;
                Logger.Warn($"AMD Telemetry: SMN Tctl read returned {(rawTemp is { } v ? $"0x{v:X8}" : "null")}; falling back to EC WMI.");
            }
            return new CpuTelemetrySample(ecFallbackTempC, null, readWindowsClock(), CpuTelemetrySource.EcWmi);
        }

        var watts = readRaplWatts();
        var msrClock = readMsrClock();
        var finalClock = msrClock ?? readWindowsClock();

        _pawnIoSampleCount++;
        if (!_firstSampleLogged && (watts.HasValue || _pawnIoSampleCount >= 3))
        {
            _firstSampleLogged = true;
            Logger.Info($"AMD Telemetry: PawnIO live (Tctl={tctl.Value:0.0} C, " +
                        $"RAPL={(watts.HasValue ? $"{watts.Value:0.0} W" : "n/a")}, " +
                        $"Clock={(finalClock.HasValue ? $"{finalClock.Value} MHz" : "n/a")}).");
        }

        return new CpuTelemetrySample(
            tctl.Value,
            watts,
            finalClock,
            CpuTelemetrySource.PawnIoSmu);
    }

    private static double? ReadRaplWattsLocked()
    {
        if (_energyUnitJoules is null)
        {
            var unitRaw = PawnIo.ReadAmdMsr(MsrAmdPwrUnit);
            if (unitRaw is { } u) _energyUnitJoules = ExtractRaplEnergyUnit(u);
        }

        if (_energyUnitJoules is not { } unit) return null;

        var energyRaw = PawnIo.ReadAmdMsr(MsrAmdPkgEnergyStat);
        if (energyRaw is not { } raw) return null;

        var curr = (uint)(raw & 0xFFFFFFFFUL);
        var now = Stopwatch.GetTimestamp();

        double? watts = null;
        if (_lastPkgEnergy is { } prev && _lastEnergyTicks > 0)
        {
            var dt = (double)(now - _lastEnergyTicks) / Stopwatch.Frequency;
            watts = ComputeRaplWatts(prev, curr, unit, dt);
        }

        _lastPkgEnergy = curr;
        _lastEnergyTicks = now;
        return watts;
    }

    private static int? ReadMsrEffectiveClockLocked()
    {
        var baseMhz = GetNominalBaseMhz();
        if (baseMhz <= 0) return null;

        ulong? aperf = null, mperf = null;
        var pinned = false;
        ushort pinnedGroup = 0;
        ulong pinnedMask = 0;
        Thread.BeginThreadAffinity();
        var thread = GetCurrentThread();
        var prevAffinity = default(GROUP_AFFINITY);
        try
        {
            // Pin to one deterministic logical core in the thread's allowed affinity mask using
            // group-aware SetThreadGroupAffinity so APERF/MPERF deltas never mix cores.
            if (GetThreadGroupAffinity(thread, out var currentAffinity))
            {
                var maskBits = currentAffinity.Mask.ToUInt64();
                var lowestBit = maskBits != 0 ? (maskBits & unchecked(0UL - maskBits)) : 1UL;
                var target = new GROUP_AFFINITY
                {
                    Mask = (UIntPtr)lowestBit,
                    Group = currentAffinity.Group
                };

                if (SetThreadGroupAffinity(thread, ref target, out prevAffinity))
                {
                    pinned = true;
                    pinnedGroup = target.Group;
                    pinnedMask = lowestBit;
                    aperf = PawnIo.ReadAmdMsr(MsrAperfRo);
                    mperf = PawnIo.ReadAmdMsr(MsrMperfRo);
                }
            }
        }
        finally
        {
            if (pinned)
                SetThreadGroupAffinity(thread, ref prevAffinity, out _);
            Thread.EndThreadAffinity();
        }

        if (!pinned || aperf is not { } a || mperf is not { } m)
        {
            _lastAperf = null;
            _lastMperf = null;
            _lastPinnedGroup = null;
            _lastPinnedMask = 0;
            return null;
        }

        int? clock = null;
        if (_lastPinnedGroup == pinnedGroup && _lastPinnedMask == pinnedMask &&
            _lastAperf is { } pa && _lastMperf is { } pm)
        {
            clock = ComputeEffectiveClockMhz(pa, a, pm, m, baseMhz);
        }

        _lastPinnedGroup = pinnedGroup;
        _lastPinnedMask = pinnedMask;
        _lastAperf = a;
        _lastMperf = m;
        return clock;
    }

    private static int GetNominalBaseMhz()
    {
        if (_nominalBaseMhz is { } cached) return cached;

        try
        {
            var count = Math.Max(1, Environment.ProcessorCount);
            var size = Marshal.SizeOf<PROCESSOR_POWER_INFORMATION>() * count;
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                const int processorInformationLevel = 11;
                if (CallNtPowerInformation(processorInformationLevel, IntPtr.Zero, 0, buffer, size) == 0)
                {
                    var info = Marshal.PtrToStructure<PROCESSOR_POWER_INFORMATION>(buffer);
                    if (info.MaxMhz is >= 800 and <= 6000)
                    {
                        _nominalBaseMhz = (int)info.MaxMhz;
                        return _nominalBaseMhz.Value;
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch (Exception ex)
        {
            Logger.Warn("AMD Telemetry: could not query base CPU clock.", ex);
        }

        _nominalBaseMhz = 0;
        return 0;
    }

    /// <summary>Zero-driver CPU effective frequency estimate via Windows Processor Performance counter.</summary>
    public static int? ReadWindowsClockMhz()
    {
        if (SimulationRuntime.ActiveBackend is { } sim)
            return sim.CpuClockMhz;

        lock (Gate) return ReadWindowsClockMhzLocked();
    }

    private static int? ReadWindowsClockMhzLocked()
    {
        var baseMhz = GetNominalBaseMhz();
        if (baseMhz <= 0) return null;

        try
        {
            if (!_perfCounterInitAttempted)
            {
                _perfCounterInitAttempted = true;
                _perfCounter = new PerformanceCounter("Processor Information", "% Processor Performance", "_Total");
                _ = _perfCounter.NextValue();
            }

            if (_perfCounter is not null)
            {
                var pct = _perfCounter.NextValue();
                if (pct is > 5f and < 250f)
                {
                    var mhz = (int)Math.Round(baseMhz * (pct / 100.0));
                    if (mhz is >= 300 and <= 6500) return mhz;
                }
            }
        }
        catch
        {
            // Fall through to CallNtPowerInformation CurrentMhz.
        }

        try
        {
            var count = Math.Max(1, Environment.ProcessorCount);
            var size = Marshal.SizeOf<PROCESSOR_POWER_INFORMATION>() * count;
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                if (CallNtPowerInformation(11, IntPtr.Zero, 0, buffer, size) == 0)
                {
                    var info = Marshal.PtrToStructure<PROCESSOR_POWER_INFORMATION>(buffer);
                    if (info.CurrentMhz is >= 300 and <= 6500)
                        return (int)info.CurrentMhz;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch { }

        return null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESSOR_POWER_INFORMATION
    {
        public uint Number;
        public uint MaxMhz;
        public uint CurrentMhz;
        public uint MhzLimit;
        public uint MaxIdleState;
        public uint CurrentIdleState;
    }

    [DllImport("powrprof.dll")]
    private static extern int CallNtPowerInformation(
        int informationLevel, IntPtr inputBuffer, int inputBufferLength,
        IntPtr outputBuffer, int outputBufferLength);

    [StructLayout(LayoutKind.Sequential)]
    private struct GROUP_AFFINITY
    {
        public UIntPtr Mask;
        public ushort Group;
        public ushort Reserved0;
        public ushort Reserved1;
        public ushort Reserved2;
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetThreadGroupAffinity(IntPtr hThread, out GROUP_AFFINITY groupAffinity);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetThreadGroupAffinity(
        IntPtr hThread, ref GROUP_AFFINITY groupAffinity, out GROUP_AFFINITY previousGroupAffinity);
}
