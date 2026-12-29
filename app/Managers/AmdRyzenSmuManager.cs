using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NHelper.Diagnostics;
using NHelper.Enums;
using NHelper.Simulation;
using NHelper.Localization;

namespace NHelper.Managers;

public readonly record struct AmdSmuLimits(int StapmWatts, int SlowPptWatts, int FastPptWatts, int TempLimitC);

public readonly record struct AmdSmuBaselineSnapshot(
    int StapmWatts,
    int SlowWatts,
    int FastWatts,
    int? TempLimitC);

public readonly record struct AmdSmuPreset(string Key, AmdSmuLimits Limits);

public readonly record struct AmdSmuApplyResult(
    bool Ok,
    string Message,
    AmdSmuLimits Applied = default,
    bool PartialSuccess = false,
    int AppliedCount = 0,
    int TotalCount = 0)
{
    public AmdSmuApplyResult(bool ok, string message, bool partialSuccess, int appliedCount = 0, int totalCount = 0)
        : this(ok, message, default(AmdSmuLimits), partialSuccess, appliedCount, totalCount)
    {
    }
}

public readonly record struct AmdCoApplyResult(bool Ok, string Message, int AppliedOffset);

/// <summary>
/// Safe AMD Ryzen mobile APU power & thermal limit manager (Phoenix / Hawk Point / Rembrandt /
/// Cezanne / Renoir / Strix Point — including Ryzen 7 8845HS) operating exclusively through
/// signed PawnIO RyzenSMU.bin without WinRing0.
///
/// Safety guarantees:
/// - Opt-in OFF by default (ManageAmdSmu = 0).
/// - Strict clamping: STAPM 15..54 W, Slow PPT STAPM..54 W, Fast PPT Slow..65 W, Temp 70..95 C.
/// - Verifies live MP1 mailbox with read-only GetSmuVersion (0x02) before writing any limit.
/// - Protected by CrashGuard (auto-disables on next boot after BSOD/hard power loss).
/// </summary>
public static class AmdRyzenSmuManager
{
    public const int MinWatts = 15;
    public const int MaxSustainedWatts = 54;
    public const int MaxFastWatts = 65;
    public const int MinTempC = 70;
    public const int MaxTempC = 95;
    internal const int StockMinWatts = 5;
    internal const int StockMaxSustainedWatts = 150;
    internal const int StockMaxFastWatts = 200;
    internal const int StockMinTempC = 50;
    internal const int StockMaxTempC = 105;

    // Safe All-Core Curve Optimizer envelope for Ryzen 7 8845HS (undervolt only, never positive).
    public const int MinCoOffset = -30;
    public const int MaxCoOffset = 0;
    public const string CoOffsetKey = "AmdCoOffset";

    public static readonly IReadOnlyList<AmdSmuPreset> Presets = new AmdSmuPreset[]
    {
        new("Cool",        new AmdSmuLimits(25, 30, 35, 78)),
        new("Quiet",       new AmdSmuLimits(35, 42, 48, 85)),
        new("Balanced",    new AmdSmuLimits(45, 50, 58, 90)),
        new("Performance", new AmdSmuLimits(45, 50, 60, 90)),
        new("Max",         new AmdSmuLimits(54, 54, 65, 93))
    };

    // Mobile APU MP1 mailbox (Renoir / Lucienne / Cezanne / Rembrandt / Phoenix / Hawk Point / Strix).
    internal const uint Mp1AddrMsg = 0x03B10528;
    internal const uint Mp1AddrRspRenoirCezanne = 0x03B10564;
    internal const uint Mp1AddrRspDefault = 0x03B10578;
    internal const uint Mp1AddrArg0 = 0x03B10998;

    internal const uint Mp1CmdGetSmuVersion = 0x02;
    internal const uint Mp1CmdSetStapmLimit = 0x14;
    internal const uint Mp1CmdSetFastLimit = 0x15;
    internal const uint Mp1CmdSetSlowLimit = 0x16;
    internal const uint Mp1CmdSetTctlTemp = 0x19;
    internal const uint Mp1CmdSetAllCoreCoCezanne = 0x55;
    internal const uint Mp1CmdSetAllCoreCoDefault = 0x4C;
    internal const uint PsmuCmdSetStapmFallback = 0x31;

    internal readonly record struct SmuFamilyProfile(uint Mp1AddrRsp, uint? Mp1CmdSetAllCoreCo);

    internal enum Mp1CommandOutcome
    {
        Ok,
        BusyOrTimeout,
        Rejected,
        IoError,
        Canceled
    }

    internal readonly record struct Mp1CommandResult(Mp1CommandOutcome Outcome, uint Response)
    {
        public bool IsOk => Outcome == Mp1CommandOutcome.Ok;
        public bool IsBusyOrTimeout => Outcome == Mp1CommandOutcome.BusyOrTimeout;
        public bool IsCanceled => Outcome == Mp1CommandOutcome.Canceled;
        public bool IsExplicitRejection =>
            Outcome == Mp1CommandOutcome.Rejected && Response != 0 && Response != SmuStatusOk;
    }

    internal sealed record SmuIoOps(
        Func<int?> GetCodeName,
        Func<Func<Mp1CommandResult>, int, Mp1CommandResult?> WithPciLock,
        Func<uint, uint?> ReadRegister,
        Func<uint, uint, bool> WriteRegister,
        Func<uint, uint, ulong[]?> SendRsmuCommand,
        Action<int> SleepMs,
        bool BypassEnvironmentChecks = false,
        Func<int, CancellationToken, bool>? WaitBusyRetryMs = null,
        Func<float[]?>? ReadPmTable = null,
        Func<uint?>? GetPmTableVersion = null);

    internal static readonly SmuIoOps DefaultIoOps = new(
        GetCodeName: PawnIo.GetRyzenCodeName,
        WithPciLock: static (action, timeoutMs) => PawnIo.WithPciLock<Mp1CommandResult?>(() => action(), timeoutMs),
        ReadRegister: PawnIo.ReadRyzenSmuRegister,
        WriteRegister: PawnIo.WriteRyzenSmuRegister,
        SendRsmuCommand: static (cmd, arg0) => PawnIo.SendRyzenRsmuCommand(cmd, arg0),
        SleepMs: static ms => { if (!SimulationRuntime.IsActive) Thread.Sleep(ms); },
        BypassEnvironmentChecks: false,
        ReadPmTable: static () => PawnIo.ReadRyzenPmTable(32, ignorePollingSuppression: true),
        GetPmTableVersion: static () => PawnIo.RyzenPmTableVersion);

    internal static SmuFamilyProfile ResolveSmuProfile(int? codeName) => codeName switch
    {
        1 or 22 => new SmuFamilyProfile(Mp1AddrRspRenoirCezanne, Mp1CmdSetAllCoreCo: null),
        13 => new SmuFamilyProfile(Mp1AddrRspRenoirCezanne, Mp1CmdSetAllCoreCo: Mp1CmdSetAllCoreCoCezanne),
        _ => new SmuFamilyProfile(Mp1AddrRspDefault, Mp1CmdSetAllCoreCo: Mp1CmdSetAllCoreCoDefault)
    };

    internal const uint SmuStatusOk = 0x01;
    private const int MaxRetries = 1024;
    internal const int Mp1BusyRetryDelayMs = 300;
    internal const int Mp1BusyMaxRetries = 2;

    // Matching CodeName enum indices from PawnIO.Modules RyzenSMU.p (v0.2.12).
    private static readonly HashSet<int> SupportedMobileCodeNames = new()
    {
        1,  // CPU_Renoir
        10, // CPU_Rembrandt
        13, // CPU_Cezanne
        22, // CPU_Lucienne
        23, // CPU_Phoenix (Ryzen 7040 / 8845HS Model 0x75)
        24, // CPU_Phoenix2
        30, // CPU_HawkPoint (Model 0x7C)
        31, // CPU_StrixPoint
        32, // CPU_StrixHalo
        33, // CPU_KrackanPoint
        34, // CPU_KrackanPoint2
    };

    // Mobile families confirmed to support MP1 0x14 (SetStapmLimit) natively.
    private static readonly HashSet<int> ConfirmedMp1StapmFamilies = new()
    {
        23, // CPU_Phoenix (Ryzen 7040 / 8845HS Model 0x75)
        24, // CPU_Phoenix2
        30, // CPU_HawkPoint (Model 0x7C)
    };

    private static readonly object Gate = new();
    private static readonly object BaselineGate = new();
    private static (uint RspAddr, bool Ok)? _mp1Verification;
    private static readonly HashSet<int> _confirmedMp1StapmCodeNames = new();
    private static AmdSmuBaselineSnapshot? _stockBaseline;
    private static bool _hasAppliedCustomLimits;

    public static AmdSmuBaselineSnapshot? StockBaseline
    {
        get { lock (BaselineGate) return _stockBaseline; }
    }

    public static bool HasAppliedCustomLimits
    {
        get { lock (BaselineGate) return _hasAppliedCustomLimits; }
    }

    internal static void ResetBaselineStateForTest()
    {
        lock (BaselineGate)
        {
            _stockBaseline = null;
            _hasAppliedCustomLimits = false;
        }
    }

    internal static void SetHasAppliedCustomLimitsForTest(bool applied)
    {
        lock (BaselineGate)
        {
            _hasAppliedCustomLimits = applied;
        }
    }

    /// <summary>
    /// Applies wide sanity bounds for OEM stock PM table baselines (STAPM/Slow 5..150W,
    /// Fast 5..200W, Temp 50..105C) without clamping true stock limits (e.g. ANV16-41 65/45/65W @ 95C)
    /// into the custom-override envelope or forcing Slow &gt;= STAPM.
    /// </summary>
    internal static AmdSmuLimits NormalizeStockBaseline(AmdSmuLimits limits) =>
        new(
            StapmWatts: Math.Clamp(limits.StapmWatts, StockMinWatts, StockMaxSustainedWatts),
            SlowPptWatts: Math.Clamp(limits.SlowPptWatts, StockMinWatts, StockMaxSustainedWatts),
            FastPptWatts: Math.Clamp(limits.FastPptWatts, StockMinWatts, StockMaxFastWatts),
            TempLimitC: Math.Clamp(limits.TempLimitC, StockMinTempC, StockMaxTempC));

    internal static bool TryCaptureStockBaseline(
        double? stapmW,
        double? slowW,
        double? fastW,
        double? tempLimitC = null)
    {
        if (stapmW is not { } s || slowW is not { } sl || fastW is not { } f)
            return false;

        if (!double.IsFinite(s) || !double.IsFinite(sl) || !double.IsFinite(f) ||
            s < StockMinWatts || sl < StockMinWatts || f < StockMinWatts)
        {
            return false;
        }

        int? normalizedTemp = tempLimitC is { } t && double.IsFinite(t) && t is >= StockMinTempC and <= StockMaxTempC
            ? Math.Clamp((int)Math.Round(t), StockMinTempC, StockMaxTempC)
            : null;

        var normalized = NormalizeStockBaseline(new AmdSmuLimits(
            (int)Math.Round(s),
            (int)Math.Round(sl),
            (int)Math.Round(f),
            normalizedTemp ?? MaxTempC));

        AmdSmuBaselineSnapshot captured;
        lock (BaselineGate)
        {
            if (_stockBaseline.HasValue || _hasAppliedCustomLimits)
                return false;

            captured = new AmdSmuBaselineSnapshot(
                normalized.StapmWatts,
                normalized.SlowPptWatts,
                normalized.FastPptWatts,
                normalizedTemp);
            _stockBaseline = captured;
        }

        Logger.Info(
            $"AMD SMU: captured stock PM table baseline " +
            $"(STAPM={captured.StapmWatts}W, Slow={captured.SlowWatts}W, Fast={captured.FastWatts}W" +
            $"{(captured.TempLimitC is { } tc ? $", Temp={tc}C" : "")}).");
        return true;
    }

    internal static AmdSmuLimits GetRestoreBaselineLimits(PowerProfile profile, bool onBattery)
    {
        AmdSmuBaselineSnapshot? snapshot;
        lock (BaselineGate)
        {
            snapshot = _stockBaseline;
        }

        if (snapshot is { } snap)
        {
            var defaultTemp = GetDefaultLimits(profile, onBattery).TempLimitC;
            return NormalizeStockBaseline(new AmdSmuLimits(
                snap.StapmWatts,
                snap.SlowWatts,
                snap.FastWatts,
                snap.TempLimitC ?? defaultTemp));
        }

        return GetDefaultLimits(profile, onBattery);
    }

    public static bool IsManaged
    {
        get => SettingsManager.Get("ManageAmdSmu", 0) == 1;
        set
        {
            SettingsManager.Save("ManageAmdSmu", value ? 1 : 0);
            if (!value) CrashGuard.MarkClean(TuningDomains.AmdSmu);
        }
    }

    public static bool IsSupportedCodeName(int codeName) => SupportedMobileCodeNames.Contains(codeName);

    internal static bool IsMp1StapmConfirmedByFamily(int codeName) =>
        ConfirmedMp1StapmFamilies.Contains(codeName);

    private static bool IsMp1StapmConfirmedLocked(int codeName) =>
        IsMp1StapmConfirmedByFamily(codeName) || _confirmedMp1StapmCodeNames.Contains(codeName);

    internal static bool ShouldAllowPsmuStapmFallback(int codeName, Mp1CommandResult stapmResult)
    {
        if (!stapmResult.IsExplicitRejection) return false;
        lock (Gate)
        {
            return !IsMp1StapmConfirmedLocked(codeName);
        }
    }

    public static bool TryGetPreset(string? key, out AmdSmuLimits limits)
    {
        if (!string.IsNullOrWhiteSpace(key))
        {
            foreach (var preset in Presets)
            {
                if (string.Equals(preset.Key, key.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    limits = preset.Limits;
                    return true;
                }
            }
        }

        limits = default;
        return false;
    }

    public static int ClampCoOffset(int offset) => Math.Clamp(offset, MinCoOffset, MaxCoOffset);

    /// <summary>
    /// Encodes a negative Curve Optimizer offset for MP1 SetAllCoreCO (Cezanne 0x55, Phoenix / Hawk Point 0x4C):
    /// 0 -> 0x00000000, negative N -> 0x100000 + N (20-bit two's complement, e.g. -30 -> 0x000FFFE2).
    /// </summary>
    public static uint EncodeAllCoreCoArg(int rawOffset)
    {
        var clamped = ClampCoOffset(rawOffset);
        return clamped == 0 ? 0u : unchecked((uint)(0x100000 + clamped));
    }

    public static int LoadCoOffset() => ClampCoOffset(SettingsManager.Get(CoOffsetKey, 0));

    public static void SaveCoOffset(int offset)
    {
        var clamped = ClampCoOffset(offset);
        SettingsManager.Save(CoOffsetKey, clamped);
        if (clamped == 0) CrashGuard.MarkClean(TuningDomains.AmdCo);
    }

    /// <summary>
    /// Clamps limits strictly inside the safe mobile Ryzen 7 8845HS envelope and enforces
    /// STAPM &lt;= Slow PPT &lt;= Fast PPT.
    /// </summary>
    public static AmdSmuLimits NormalizeAndClamp(AmdSmuLimits input)
    {
        var stapm = Math.Clamp(input.StapmWatts, MinWatts, MaxSustainedWatts);
        var slow = Math.Clamp(input.SlowPptWatts, stapm, MaxSustainedWatts);
        var fast = Math.Clamp(input.FastPptWatts, slow, MaxFastWatts);
        var temp = Math.Clamp(input.TempLimitC, MinTempC, MaxTempC);
        return new AmdSmuLimits(stapm, slow, fast, temp);
    }

    public static AmdSmuLimits GetDefaultLimits(PowerProfile profile, bool onBattery)
    {
        if (onBattery)
        {
            return profile switch
            {
                PowerProfile.Eco => new(15, 18, 22, 75),
                PowerProfile.Quiet => new(18, 22, 28, 78),
                PowerProfile.Balanced => new(25, 30, 35, 82),
                _ => new(30, 35, 42, 85)
            };
        }

        return profile switch
        {
            PowerProfile.Eco => new(15, 18, 22, 75),
            PowerProfile.Quiet => new(25, 30, 35, 80),
            PowerProfile.Balanced => new(35, 42, 48, 85),
            PowerProfile.Performance => new(45, 50, 58, 90),
            PowerProfile.Turbo => new(54, 54, 65, 93),
            _ => new(35, 42, 48, 85)
        };
    }

    public static AmdSmuLimits LoadFor(PowerProfile profile, bool onBattery)
    {
        var def = GetDefaultLimits(profile, onBattery);
        var prefix = KeyPrefix(profile, onBattery);
        return NormalizeAndClamp(new AmdSmuLimits(
            SettingsManager.Get($"{prefix}_Stapm", def.StapmWatts),
            SettingsManager.Get($"{prefix}_Slow", def.SlowPptWatts),
            SettingsManager.Get($"{prefix}_Fast", def.FastPptWatts),
            SettingsManager.Get($"{prefix}_Temp", def.TempLimitC)));
    }

    public static void SaveFor(PowerProfile profile, bool onBattery, AmdSmuLimits limits)
    {
        var clean = NormalizeAndClamp(limits);
        var prefix = KeyPrefix(profile, onBattery);
        SettingsManager.Save($"{prefix}_Stapm", clean.StapmWatts);
        SettingsManager.Save($"{prefix}_Slow", clean.SlowPptWatts);
        SettingsManager.Save($"{prefix}_Fast", clean.FastPptWatts);
        SettingsManager.Save($"{prefix}_Temp", clean.TempLimitC);
        SettingsManager.Save($"{prefix}_Custom", 1);
    }

    public static void ClearSavedFor(PowerProfile profile, bool onBattery)
    {
        var prefix = KeyPrefix(profile, onBattery);
        SettingsManager.Delete($"{prefix}_Stapm");
        SettingsManager.Delete($"{prefix}_Slow");
        SettingsManager.Delete($"{prefix}_Fast");
        SettingsManager.Delete($"{prefix}_Temp");
        SettingsManager.Delete($"{prefix}_Custom");
    }

    public static bool HasSavedFor(PowerProfile profile, bool onBattery) =>
        SettingsManager.Get($"{KeyPrefix(profile, onBattery)}_Custom", 0) == 1;

    public static void ResetVerificationCache()
    {
        lock (Gate)
        {
            _mp1Verification = null;
            _confirmedMp1StapmCodeNames.Clear();
        }
    }

    internal static bool? Mp1VerifiedForTest
    {
        get { lock (Gate) return _mp1Verification?.Ok; }
        set { lock (Gate) _mp1Verification = value is { } ok ? (Mp1AddrRspDefault, ok) : null; }
    }

    internal static bool IsMp1VerifiedFor(uint mp1AddrRsp)
    {
        lock (Gate) return _mp1Verification is { } v && v.RspAddr == mp1AddrRsp && v.Ok;
    }

    public static Task<AmdSmuApplyResult> ApplyAsync(
        PowerProfile profile,
        bool onBattery,
        AmdSmuLimits limits,
        string trigger,
        CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested)
            return Task.FromResult(new AmdSmuApplyResult(false, "Canceled", NormalizeAndClamp(limits)));

        return Task.Run(() => Apply(profile, onBattery, limits, trigger, ct), CancellationToken.None);
    }

    public static AmdSmuApplyResult RestoreBaseline(
        PowerProfile profile,
        bool onBattery,
        AmdSmuLimits baselineLimits,
        string trigger,
        CancellationToken ct = default) =>
        ApplyCore(profile, onBattery, baselineLimits, trigger, DefaultIoOps, ct, marksCustomOverride: false);

    public static Task<AmdSmuApplyResult> RestoreBaselineAsync(
        PowerProfile profile,
        bool onBattery,
        AmdSmuLimits baselineLimits,
        string trigger,
        CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested)
            return Task.FromResult(new AmdSmuApplyResult(false, "Canceled", NormalizeStockBaseline(baselineLimits)));

        return Task.Run(() => RestoreBaseline(profile, onBattery, baselineLimits, trigger, ct), CancellationToken.None);
    }

    public static Task<AmdSmuApplyResult> ReapplyIfManagedAsync(
        PowerProfile profile,
        bool onBattery,
        string trigger,
        CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested)
            return Task.FromResult(new AmdSmuApplyResult(false, "Canceled", GetRestoreBaselineLimits(profile, onBattery)));

        return Task.Run(
            () => ReapplyIfManagedCore(
                profile,
                onBattery,
                trigger,
                loadCoOffset: LoadCoOffset,
                canRunHardware: static () => PawnIo.HasAmdCpu && !PawnIo.IsAntiCheatPaused && PawnIo.IsInstalled,
                applyCo: ApplyCurveOptimizer,
                isManaged: static () => IsManaged,
                hasSavedFor: HasSavedFor,
                loadFor: LoadFor,
                applyLimits: Apply,
                ct: ct,
                hasAppliedCustomLimits: static () => HasAppliedCustomLimits,
                getRestoreBaseline: GetRestoreBaselineLimits,
                isAntiCheatPaused: static () => PawnIo.IsAntiCheatPaused,
                applyBaseline: RestoreBaseline),
            CancellationToken.None);
    }

    internal static AmdSmuApplyResult ReapplyIfManagedCore(
        PowerProfile profile,
        bool onBattery,
        string trigger,
        Func<int> loadCoOffset,
        Func<bool> canRunHardware,
        Func<int, string, CancellationToken, AmdCoApplyResult> applyCo,
        Func<bool> isManaged,
        Func<PowerProfile, bool, bool> hasSavedFor,
        Func<PowerProfile, bool, AmdSmuLimits> loadFor,
        Func<PowerProfile, bool, AmdSmuLimits, string, CancellationToken, AmdSmuApplyResult> applyLimits,
        CancellationToken ct = default,
        Func<bool>? hasAppliedCustomLimits = null,
        Func<PowerProfile, bool, AmdSmuLimits>? getRestoreBaseline = null,
        Func<bool>? isAntiCheatPaused = null,
        Func<PowerProfile, bool, AmdSmuLimits, string, CancellationToken, AmdSmuApplyResult>? applyBaseline = null)
    {
        var getBaseline = getRestoreBaseline ?? GetRestoreBaselineLimits;
        if (ct.IsCancellationRequested)
            return new AmdSmuApplyResult(false, "Canceled", getBaseline(profile, onBattery));

        if ((isAntiCheatPaused ?? (static () => PawnIo.IsAntiCheatPaused))())
        {
            Logger.Info($"AMD SMU [{trigger}] ({profile}/{(onBattery ? "DC" : "AC")}): PawnIO paused in Anti-Cheat Mode; skipping SMU reapply/restore.");
            return new AmdSmuApplyResult(false, Loc.Get("NH_SmuPawnIoPaused"), getBaseline(profile, onBattery));
        }

        var savedCo = loadCoOffset();
        if (savedCo < 0 && canRunHardware())
            _ = applyCo(savedCo, trigger, ct);

        if (ct.IsCancellationRequested)
            return new AmdSmuApplyResult(false, "Canceled", getBaseline(profile, onBattery));

        bool managed = isManaged();
        bool hasSaved = managed && hasSavedFor(profile, onBattery);
        if (!hasSaved)
        {
            bool hasCustomApplied = (hasAppliedCustomLimits ?? (static () => HasAppliedCustomLimits))();
            if (hasCustomApplied)
            {
                var baseline = getBaseline(profile, onBattery);
                Logger.Info(
                    $"AMD SMU [{trigger}] ({profile}/{(onBattery ? "DC" : "AC")}): " +
                    $"no custom limits saved (managed={managed}); restoring stock baseline " +
                    $"({baseline.StapmWatts}W / {baseline.SlowPptWatts}W / {baseline.FastPptWatts}W @ {baseline.TempLimitC}C).");

                if (ct.IsCancellationRequested)
                    return new AmdSmuApplyResult(false, "Canceled", baseline);

                var restoreResult = applyBaseline != null
                    ? applyBaseline(profile, onBattery, baseline, trigger, ct)
                    : applyLimits(profile, onBattery, baseline, trigger, ct);

                if (restoreResult.Ok && !restoreResult.PartialSuccess && applyBaseline == null && hasAppliedCustomLimits == null)
                {
                    lock (BaselineGate)
                    {
                        _hasAppliedCustomLimits = false;
                    }
                }

                return restoreResult;
            }

            if (!managed)
                return new AmdSmuApplyResult(false, Loc.Get("NH_SmuMgmtOff"), getBaseline(profile, onBattery));

            Logger.Info($"AMD SMU [{trigger}] ({profile}/{(onBattery ? "DC" : "AC")}): no custom limits saved; skipping reapply.");
            return new AmdSmuApplyResult(true, Loc.Get("NH_SmuNoCustomSaved"), getBaseline(profile, onBattery));
        }

        if (ct.IsCancellationRequested)
            return new AmdSmuApplyResult(false, "Canceled", getBaseline(profile, onBattery));

        return applyLimits(profile, onBattery, loadFor(profile, onBattery), trigger, ct);
    }

    public static Task<AmdCoApplyResult> ApplyCurveOptimizerAsync(
        int rawOffset,
        string trigger,
        CancellationToken ct = default)
    {
        var offset = ClampCoOffset(rawOffset);
        if (ct.IsCancellationRequested)
            return Task.FromResult(new AmdCoApplyResult(false, "Canceled", offset));

        return Task.Run(() => ApplyCurveOptimizer(rawOffset, trigger, ct), CancellationToken.None);
    }

    public static AmdCoApplyResult ApplyCurveOptimizer(int rawOffset, string trigger, CancellationToken ct = default) =>
        ApplyCurveOptimizerCore(rawOffset, trigger, DefaultIoOps, ct);

    internal static AmdCoApplyResult ApplyCurveOptimizerCore(
        int rawOffset,
        string trigger,
        SmuIoOps io,
        CancellationToken ct = default)
    {
        var offset = ClampCoOffset(rawOffset);

        if (ct.IsCancellationRequested)
            return new AmdCoApplyResult(false, "Canceled", offset);

        if (!io.BypassEnvironmentChecks)
        {
            if (!PawnIo.HasAmdCpu)
                return new AmdCoApplyResult(false, Loc.Get("NH_SmuAmdCpuRequired"), offset);

            if (PawnIo.IsAntiCheatPaused)
                return new AmdCoApplyResult(false, Loc.Get("NH_SmuPawnIoPaused"), offset);

            if (!PawnIo.IsInstalled || !PawnIo.AnswersRyzenSmu)
                return new AmdCoApplyResult(false, Loc.Get("NH_SmuPawnIoMissing"), offset);

            if (ct.IsCancellationRequested)
                return new AmdCoApplyResult(false, "Canceled", offset);
        }

        using var pollingScope = io.BypassEnvironmentChecks ? null : PawnIo.BeginSmuPollingSuppressionScope();

        lock (Gate)
        {
            if (ct.IsCancellationRequested)
                return new AmdCoApplyResult(false, "Canceled", offset);

            var codeName = io.GetCodeName();
            if (codeName is not { } cn || !IsSupportedCodeName(cn))
            {
                return new AmdCoApplyResult(false,
                    Loc.Format("NH_SmuUnsupportedFamily", codeName?.ToString() ?? "?"),
                    offset);
            }

            var smuProfile = ResolveSmuProfile(cn);
            if (smuProfile.Mp1CmdSetAllCoreCo is not { } coCmd)
                return new AmdCoApplyResult(false, Loc.Format("NH_SmuCoUnsupportedFamily", cn), io.BypassEnvironmentChecks ? offset : LoadCoOffset());

            if (ct.IsCancellationRequested)
                return new AmdCoApplyResult(false, "Canceled", offset);

            var (verified, verifyCanceled) = VerifyMp1MailboxLocked(smuProfile.Mp1AddrRsp, io, ct);
            if (verifyCanceled || ct.IsCancellationRequested)
                return new AmdCoApplyResult(false, "Canceled", offset);
            if (!verified)
            {
                return new AmdCoApplyResult(false,
                    Loc.Get("NH_SmuMailboxNoAnswer"),
                    offset);
            }

            var wasDirty = !io.BypassEnvironmentChecks && CrashGuard.ActiveDirty.HasFlag(TuningDomains.AmdCo);
            if (!io.BypassEnvironmentChecks && offset < 0)
                CrashGuard.MarkActive(TuningDomains.AmdCo);

            var arg = EncodeAllCoreCoArg(offset);
            var res = SendMp1CommandCore(smuProfile.Mp1AddrRsp, coCmd, arg, io, ct);
            if (res.IsCanceled)
            {
                if (!io.BypassEnvironmentChecks && offset < 0 && !wasDirty)
                    CrashGuard.MarkClean(TuningDomains.AmdCo);
                return new AmdCoApplyResult(false, "Canceled", offset);
            }

            var ok = res.IsOk;
            Logger.Info($"AMD SMU CO [{trigger}]: codeName={cn}, rsp=0x{smuProfile.Mp1AddrRsp:X8}, cmd=0x{coCmd:X2}, offset={offset} (arg=0x{arg:X8}, ok={ok}, outcome={res.Outcome}, rsp=0x{res.Response:X}).");

            if (!ok)
            {
                if (!io.BypassEnvironmentChecks && offset < 0 && !wasDirty)
                    CrashGuard.MarkClean(TuningDomains.AmdCo);
                return new AmdCoApplyResult(false,
                    Loc.Format("NH_SmuCoRejected", $"0x{coCmd:X2}"),
                    io.BypassEnvironmentChecks ? offset : LoadCoOffset());
            }

            if (!io.BypassEnvironmentChecks)
                SaveCoOffset(offset);
            return new AmdCoApplyResult(true,
                offset == 0
                    ? Loc.Get("NH_SmuCoResetStock")
                    : Loc.Format("NH_SmuCoApplied", offset),
                offset);
        }
    }

    public static AmdSmuApplyResult Apply(
        PowerProfile profile,
        bool onBattery,
        AmdSmuLimits rawLimits,
        string trigger,
        CancellationToken ct = default) =>
        ApplyCore(profile, onBattery, rawLimits, trigger, DefaultIoOps, ct, marksCustomOverride: true);

    internal static AmdSmuApplyResult ApplyCore(
        PowerProfile profile,
        bool onBattery,
        AmdSmuLimits rawLimits,
        string trigger,
        SmuIoOps io,
        CancellationToken ct = default,
        bool marksCustomOverride = true)
    {
        var limits = marksCustomOverride
            ? NormalizeAndClamp(rawLimits)
            : NormalizeStockBaseline(rawLimits);

        if (ct.IsCancellationRequested)
            return new AmdSmuApplyResult(false, "Canceled", limits, PartialSuccess: false, AppliedCount: 0, TotalCount: 4);

        if (!io.BypassEnvironmentChecks)
        {
            if (!PawnIo.HasAmdCpu)
                return new AmdSmuApplyResult(false, Loc.Get("NH_SmuAmdCpuRequired"), limits);

            if (PawnIo.IsAntiCheatPaused)
                return new AmdSmuApplyResult(false, Loc.Get("NH_SmuPawnIoPaused"), limits);

            if (!PawnIo.IsInstalled || !PawnIo.AnswersRyzenSmu)
                return new AmdSmuApplyResult(false, Loc.Get("NH_SmuPawnIoMissing"), limits);

            if (ct.IsCancellationRequested)
                return new AmdSmuApplyResult(false, "Canceled", limits, PartialSuccess: false, AppliedCount: 0, TotalCount: 4);
        }

        // Capture stock PM table baseline BEFORE entering SMU polling suppression scope.
        // Uses ignorePollingSuppression=true so deferred startup/app-profile SMU applies running
        // inside ScheduleDeferredAmdSmu's suppression scope still snapshot stock limits first
        // (after the 800 ms EC settle delay has elapsed and before any MP1 write starts), while
        // IsAntiCheatPaused remains strictly enforced.
        if (marksCustomOverride && !HasAppliedCustomLimits && StockBaseline is null)
        {
            bool canReadPmTable = io.BypassEnvironmentChecks
                ? io.ReadPmTable != null
                : !PawnIo.IsAntiCheatPaused && PawnIo.IsInstalled;
            if (canReadPmTable)
            {
                var readPm = io.ReadPmTable ?? (static () => PawnIo.ReadRyzenPmTable(32, ignorePollingSuppression: true));
                var pmFloats = readPm();
                if (pmFloats is { Length: >= 6 })
                {
                    var (stapmW, slowW, fastW) = AmdCpuTelemetry.ParsePmTableLimits(pmFloats);
                    var tableVersion = (io.GetPmTableVersion ?? (static () => PawnIo.RyzenPmTableVersion))();
                    var tempLimitC = AmdCpuTelemetry.ParsePmTableTempLimit(pmFloats, tableVersion);
                    TryCaptureStockBaseline(stapmW, slowW, fastW, tempLimitC);
                }
            }
        }

        using var pollingScope = io.BypassEnvironmentChecks ? null : PawnIo.BeginSmuPollingSuppressionScope();

        lock (Gate)
        {
            if (ct.IsCancellationRequested)
                return new AmdSmuApplyResult(false, "Canceled", limits, PartialSuccess: false, AppliedCount: 0, TotalCount: 4);

            var codeName = io.GetCodeName();
            if (codeName is not { } cn || !IsSupportedCodeName(cn))
            {
                Logger.Warn($"AMD SMU: unsupported Ryzen codename ({codeName?.ToString() ?? "null"}).");
                return new AmdSmuApplyResult(false, Loc.Format("NH_SmuUnsupportedFamily", codeName?.ToString() ?? "?"), limits);
            }

            var smuProfile = ResolveSmuProfile(cn);

            if (ct.IsCancellationRequested)
                return new AmdSmuApplyResult(false, "Canceled", limits, PartialSuccess: false, AppliedCount: 0, TotalCount: 4);

            var (verified, verifyCanceled) = VerifyMp1MailboxLocked(smuProfile.Mp1AddrRsp, io, ct);
            if (verifyCanceled || ct.IsCancellationRequested)
                return new AmdSmuApplyResult(false, "Canceled", limits, PartialSuccess: false, AppliedCount: 0, TotalCount: 4);
            if (!verified)
            {
                return new AmdSmuApplyResult(false,
                    Loc.Get("NH_SmuMailboxNoAnswer"), limits);
            }

            var wasDirty = !io.BypassEnvironmentChecks && CrashGuard.ActiveDirty.HasFlag(TuningDomains.AmdSmu);
            if (!io.BypassEnvironmentChecks)
                CrashGuard.MarkActive(TuningDomains.AmdSmu);

            var stapmMw = (uint)(limits.StapmWatts * 1000);
            var slowMw = (uint)(limits.SlowPptWatts * 1000);
            var fastMw = (uint)(limits.FastPptWatts * 1000);
            var tempC = (uint)limits.TempLimitC;

            bool stapmOk = false;
            bool aborted = false;
            bool canceled = false;
            string? abortReason = null;

            if (ct.IsCancellationRequested)
            {
                canceled = true;
                aborted = true;
                abortReason = "canceled";
            }
            else
            {
                var stapmRes = SendMp1CommandCore(smuProfile.Mp1AddrRsp, Mp1CmdSetStapmLimit, stapmMw, io, ct);
                if (stapmRes.IsOk)
                {
                    stapmOk = true;
                    _confirmedMp1StapmCodeNames.Add(cn);
                }
                else if (stapmRes.IsCanceled)
                {
                    canceled = true;
                    aborted = true;
                    abortReason = "canceled";
                }
                else if (stapmRes.IsBusyOrTimeout)
                {
                    aborted = true;
                    abortReason = "busy/timeout";
                }
                else if (stapmRes.Outcome == Mp1CommandOutcome.IoError)
                {
                    aborted = true;
                    abortReason = "io-error";
                }
                else if (ShouldAllowPsmuStapmFallback(cn, stapmRes))
                {
                    if (ct.IsCancellationRequested)
                    {
                        canceled = true;
                        aborted = true;
                        abortReason = "canceled";
                    }
                    else
                    {
                        Logger.Info($"AMD SMU: MP1 STAPM 0x14 explicitly rejected (rsp=0x{stapmRes.Response:X}); trying PSMU 0x31 fallback.");
                        stapmOk = io.SendRsmuCommand(PsmuCmdSetStapmFallback, stapmMw) is not null;
                    }
                }
                else if (stapmRes.IsExplicitRejection)
                {
                    Logger.Warn($"AMD SMU: MP1 STAPM 0x14 rejected (rsp=0x{stapmRes.Response:X}) on confirmed family codeName={cn}; skipping PSMU 0x31 fallback.");
                }
            }

            bool slowOk = false;
            if (!aborted)
            {
                if (ct.IsCancellationRequested)
                {
                    canceled = true;
                    aborted = true;
                    abortReason = "canceled";
                }
                else
                {
                    var slowRes = SendMp1CommandCore(smuProfile.Mp1AddrRsp, Mp1CmdSetSlowLimit, slowMw, io, ct);
                    slowOk = slowRes.IsOk;
                    if (slowRes.IsCanceled) { canceled = true; aborted = true; abortReason = "canceled"; }
                    else if (slowRes.IsBusyOrTimeout) { aborted = true; abortReason = "busy/timeout"; }
                    else if (slowRes.Outcome == Mp1CommandOutcome.IoError) { aborted = true; abortReason = "io-error"; }
                }
            }

            bool fastOk = false;
            if (!aborted)
            {
                if (ct.IsCancellationRequested)
                {
                    canceled = true;
                    aborted = true;
                    abortReason = "canceled";
                }
                else
                {
                    var fastRes = SendMp1CommandCore(smuProfile.Mp1AddrRsp, Mp1CmdSetFastLimit, fastMw, io, ct);
                    fastOk = fastRes.IsOk;
                    if (fastRes.IsCanceled) { canceled = true; aborted = true; abortReason = "canceled"; }
                    else if (fastRes.IsBusyOrTimeout) { aborted = true; abortReason = "busy/timeout"; }
                    else if (fastRes.Outcome == Mp1CommandOutcome.IoError) { aborted = true; abortReason = "io-error"; }
                }
            }

            bool tempOk = false;
            if (!aborted)
            {
                if (ct.IsCancellationRequested)
                {
                    canceled = true;
                    aborted = true;
                    abortReason = "canceled";
                }
                else
                {
                    var tempRes = SendMp1CommandCore(smuProfile.Mp1AddrRsp, Mp1CmdSetTctlTemp, tempC, io, ct);
                    tempOk = tempRes.IsOk;
                    if (tempRes.IsCanceled) { canceled = true; aborted = true; abortReason = "canceled"; }
                    else if (tempRes.IsBusyOrTimeout) { aborted = true; abortReason = "busy/timeout"; }
                    else if (tempRes.Outcome == Mp1CommandOutcome.IoError) { aborted = true; abortReason = "io-error"; }
                }
            }

            var okCount = (stapmOk ? 1 : 0) + (slowOk ? 1 : 0) + (fastOk ? 1 : 0) + (tempOk ? 1 : 0);

            if (canceled && okCount == 0)
            {
                if (!wasDirty && !io.BypassEnvironmentChecks)
                    CrashGuard.MarkClean(TuningDomains.AmdSmu);
                return new AmdSmuApplyResult(
                    Ok: false,
                    Message: "Canceled",
                    Applied: limits,
                    PartialSuccess: false,
                    AppliedCount: 0,
                    TotalCount: 4);
            }

            Logger.Info($"AMD SMU [{trigger}] ({profile}/{(onBattery ? "DC" : "AC")}, codeName={cn}, rsp=0x{smuProfile.Mp1AddrRsp:X8}): " +
                        $"STAPM={limits.StapmWatts}W({stapmOk}), Slow={limits.SlowPptWatts}W({slowOk}), " +
                        $"Fast={limits.FastPptWatts}W({fastOk}), Temp={limits.TempLimitC}C({tempOk}), ok={okCount}/4" +
                        $"{(abortReason is not null ? $" [aborted: {abortReason}]" : "")}.");

            var finalResult = FinalizeLimitWrites(
                limits,
                stapmOk,
                slowOk,
                fastOk,
                tempOk,
                wasDirty,
                io.BypassEnvironmentChecks
                    ? static () => { }
                    : static () => CrashGuard.MarkClean(TuningDomains.AmdSmu));

            if (marksCustomOverride)
            {
                if (okCount > 0)
                {
                    lock (BaselineGate)
                    {
                        _hasAppliedCustomLimits = true;
                    }
                }
            }
            else if (okCount == 4)
            {
                lock (BaselineGate)
                {
                    _hasAppliedCustomLimits = false;
                }
            }

            return finalResult;
        }
    }

    internal static AmdSmuApplyResult FinalizeLimitWrites(
        AmdSmuLimits limits,
        bool stapmOk,
        bool slowOk,
        bool fastOk,
        bool tempOk,
        bool wasDirty,
        Action disarmCrashGuard)
    {
        const int totalCount = 4;
        var okCount = (stapmOk ? 1 : 0) + (slowOk ? 1 : 0) + (fastOk ? 1 : 0) + (tempOk ? 1 : 0);

        if (okCount == totalCount)
        {
            return new AmdSmuApplyResult(
                Ok: true,
                Message: Loc.Format(
                    "NH_SmuAppliedLimits",
                    limits.StapmWatts,
                    limits.SlowPptWatts,
                    limits.FastPptWatts,
                    limits.TempLimitC),
                Applied: limits,
                PartialSuccess: false,
                AppliedCount: totalCount,
                TotalCount: totalCount);
        }

        if (okCount > 0)
        {
            static string Flag(bool ok) => ok ? "OK" : "—";

            // Keep CrashGuard.ActiveDirty (TuningDomains.AmdSmu) armed because 1..3 registers were written to silicon.
            return new AmdSmuApplyResult(
                Ok: true,
                Message: Loc.Format(
                    "NH_SmuPartiallyApplied",
                    okCount,
                    totalCount,
                    Flag(stapmOk),
                    Flag(slowOk),
                    Flag(fastOk),
                    Flag(tempOk)),
                Applied: limits,
                PartialSuccess: true,
                AppliedCount: okCount,
                TotalCount: totalCount);
        }

        if (!wasDirty)
            disarmCrashGuard();

        return new AmdSmuApplyResult(
            Ok: false,
            Message: Loc.Get("NH_SmuRejectedAll"),
            Applied: limits,
            PartialSuccess: false,
            AppliedCount: 0,
            TotalCount: totalCount);
    }

    private static (bool Verified, bool Canceled) VerifyMp1MailboxLocked(uint mp1AddrRsp, SmuIoOps io, CancellationToken ct = default)
    {
        if (_mp1Verification is { } v && v.RspAddr == mp1AddrRsp && v.Ok) return (true, false);
        if (ct.IsCancellationRequested) return (false, true);

        var res = SendMp1CommandCore(mp1AddrRsp, Mp1CmdGetSmuVersion, 0, io, ct);
        if (res.IsCanceled)
            return (false, true);

        var ok = res.IsOk;
        _mp1Verification = (mp1AddrRsp, ok);
        Logger.Info($"AMD SMU: MP1 mailbox probe (0x{Mp1AddrMsg:X8}/0x{mp1AddrRsp:X8}/0x{Mp1AddrArg0:X8}) = {ok} (outcome={res.Outcome}, rsp=0x{res.Response:X}).");
        return (ok, false);
    }

    /// <summary>
    /// Executes an AMD MP1 SMU mailbox handshake under <c>Global\Access_PCI</c>:
    /// <c>mp1AddrRsp == 0</c> means the mailbox is busy; any non-zero value means idle/ready
    /// (<c>0x01</c> = OK). Before writing anything, we read <c>mp1AddrRsp</c> once: if busy (0),
    /// we immediately release <c>Global\Access_PCI</c> without writing, wait <see cref="Mp1BusyRetryDelayMs"/>
    /// outside the lock (cancellably via <paramref name="ct"/>), and retry up to <see cref="Mp1BusyMaxRetries"/> times.
    /// When idle, we clear <c>mp1AddrRsp</c> to 0, write the 6 argument slots and command ID, and poll until non-zero.
    /// A post-dispatch timeout returns <see cref="Mp1CommandOutcome.BusyOrTimeout"/> immediately without retrying.
    /// </summary>
    internal static Mp1CommandResult SendMp1CommandCore(
        uint mp1AddrRsp,
        uint command,
        uint arg0,
        SmuIoOps io,
        CancellationToken ct = default)
    {
        for (var attempt = 0; attempt <= Mp1BusyMaxRetries; attempt++)
        {
            if (ct.IsCancellationRequested)
                return new Mp1CommandResult(Mp1CommandOutcome.Canceled, 0);

            var preWriteBusy = false;
            var lockedResult = io.WithPciLock(() =>
            {
                // 1. Pre-write check: read response register ONCE before writing anything.
                var pre = io.ReadRegister(mp1AddrRsp);
                if (pre is null)
                    return new Mp1CommandResult(Mp1CommandOutcome.IoError, 0);

                if (pre.Value == 0)
                {
                    preWriteBusy = true;
                    return new Mp1CommandResult(Mp1CommandOutcome.BusyOrTimeout, 0);
                }

                // 2. Clear response register.
                if (!io.WriteRegister(mp1AddrRsp, 0))
                    return new Mp1CommandResult(Mp1CommandOutcome.IoError, 0);

                // 3. Write 6 argument slots (arg0 + zeroes).
                if (!io.WriteRegister(Mp1AddrArg0, arg0))
                    return new Mp1CommandResult(Mp1CommandOutcome.IoError, 0);
                for (uint slot = 1; slot < 6; slot++)
                {
                    if (!io.WriteRegister(Mp1AddrArg0 + slot * 4, 0))
                        return new Mp1CommandResult(Mp1CommandOutcome.IoError, 0);
                }

                // 4. Dispatch command ID.
                if (!io.WriteRegister(Mp1AddrMsg, command))
                    return new Mp1CommandResult(Mp1CommandOutcome.IoError, 0);

                // 5. Poll for completion.
                uint rsp = 0;
                for (var i = 0; i < MaxRetries; i++)
                {
                    var r = io.ReadRegister(mp1AddrRsp);
                    if (r is null)
                        return new Mp1CommandResult(Mp1CommandOutcome.IoError, 0);
                    rsp = r.Value;
                    if (rsp != 0) break;
                }

                if (rsp == 0)
                    return new Mp1CommandResult(Mp1CommandOutcome.BusyOrTimeout, 0);

                return rsp == SmuStatusOk
                    ? new Mp1CommandResult(Mp1CommandOutcome.Ok, rsp)
                    : new Mp1CommandResult(Mp1CommandOutcome.Rejected, rsp);
            }, 750);

            // Global\Access_PCI is released before any retry sleep.
            if (lockedResult is null || preWriteBusy)
            {
                if (ct.IsCancellationRequested)
                    return new Mp1CommandResult(Mp1CommandOutcome.Canceled, 0);

                if (attempt < Mp1BusyMaxRetries)
                {
                    if (io.WaitBusyRetryMs != null)
                    {
                        if (io.WaitBusyRetryMs(Mp1BusyRetryDelayMs, ct) || ct.IsCancellationRequested)
                            return new Mp1CommandResult(Mp1CommandOutcome.Canceled, 0);
                    }
                    else if (ct.CanBeCanceled)
                    {
                        bool signaled;
                        try
                        {
                            signaled = ct.WaitHandle.WaitOne(Mp1BusyRetryDelayMs);
                        }
                        catch (ObjectDisposedException)
                        {
                            return new Mp1CommandResult(Mp1CommandOutcome.Canceled, 0);
                        }

                        if (signaled || ct.IsCancellationRequested)
                            return new Mp1CommandResult(Mp1CommandOutcome.Canceled, 0);
                    }
                    else
                    {
                        io.SleepMs(Mp1BusyRetryDelayMs);
                    }

                    continue;
                }

                if (lockedResult is null)
                    Logger.Warn($"AMD SMU: Global\\Access_PCI mutex busy/timeout before cmd=0x{command:X2} on 0x{mp1AddrRsp:X8} after {Mp1BusyMaxRetries} retries; aborting.");
                else
                    Logger.Warn($"AMD SMU: MP1 mailbox busy (rsp=0x0) before cmd=0x{command:X2} on 0x{mp1AddrRsp:X8} after {Mp1BusyMaxRetries} retries; aborting.");

                return new Mp1CommandResult(Mp1CommandOutcome.BusyOrTimeout, 0);
            }

            var result = lockedResult.Value;
            if (result.IsBusyOrTimeout)
            {
                Logger.Warn($"AMD SMU: MP1 cmd=0x{command:X2} timed out waiting for response (rsp=0x0) on 0x{mp1AddrRsp:X8}; aborting series.");
                return result;
            }

            return result;
        }

        return new Mp1CommandResult(Mp1CommandOutcome.BusyOrTimeout, 0);
    }

    private static string KeyPrefix(PowerProfile profile, bool onBattery) =>
        $"AmdSmu_{profile}_{(onBattery ? "DC" : "AC")}";
}
