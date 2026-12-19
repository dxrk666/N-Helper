using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using NHelper.Diagnostics;
using NHelper.Enums;
using NHelper.Localization;

namespace NHelper.Managers;

public readonly record struct AmdSmuLimits(int StapmWatts, int SlowPptWatts, int FastPptWatts, int TempLimitC);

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
    private const uint PsmuCmdSetStapmFallback = 0x31;

    internal readonly record struct SmuFamilyProfile(uint Mp1AddrRsp, uint? Mp1CmdSetAllCoreCo);

    internal static SmuFamilyProfile ResolveSmuProfile(int? codeName) => codeName switch
    {
        1 or 22 => new SmuFamilyProfile(Mp1AddrRspRenoirCezanne, Mp1CmdSetAllCoreCo: null),
        13 => new SmuFamilyProfile(Mp1AddrRspRenoirCezanne, Mp1CmdSetAllCoreCo: Mp1CmdSetAllCoreCoCezanne),
        _ => new SmuFamilyProfile(Mp1AddrRspDefault, Mp1CmdSetAllCoreCo: Mp1CmdSetAllCoreCoDefault)
    };

    private const uint SmuStatusOk = 0x01;
    private const int MaxRetries = 1024;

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

    private static readonly object Gate = new();
    private static (uint RspAddr, bool Ok)? _mp1Verification;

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
        lock (Gate) _mp1Verification = null;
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

    public static Task<AmdSmuApplyResult> ApplyAsync(PowerProfile profile, bool onBattery, AmdSmuLimits limits, string trigger) =>
        Task.Run(() => Apply(profile, onBattery, limits, trigger));

    public static Task<AmdSmuApplyResult> ReapplyIfManagedAsync(PowerProfile profile, bool onBattery, string trigger) =>
        Task.Run(() =>
        {
            var savedCo = LoadCoOffset();
            if (savedCo < 0 && PawnIo.HasAmdCpu && !PawnIo.IsAntiCheatPaused && PawnIo.IsInstalled)
                _ = ApplyCurveOptimizer(savedCo, trigger);

            if (!IsManaged)
                return new AmdSmuApplyResult(false, Loc.Get("NH_SmuMgmtOff"), GetDefaultLimits(profile, onBattery));

            if (!HasSavedFor(profile, onBattery))
                return new AmdSmuApplyResult(true, Loc.Get("NH_SmuNoCustomSaved"), GetDefaultLimits(profile, onBattery));

            return Apply(profile, onBattery, LoadFor(profile, onBattery), trigger);
        });

    public static Task<AmdCoApplyResult> ApplyCurveOptimizerAsync(int rawOffset, string trigger) =>
        Task.Run(() => ApplyCurveOptimizer(rawOffset, trigger));

    public static AmdCoApplyResult ApplyCurveOptimizer(int rawOffset, string trigger)
    {
        var offset = ClampCoOffset(rawOffset);

        if (!PawnIo.HasAmdCpu)
            return new AmdCoApplyResult(false, Loc.Get("NH_SmuAmdCpuRequired"), offset);

        if (PawnIo.IsAntiCheatPaused)
            return new AmdCoApplyResult(false, Loc.Get("NH_SmuPawnIoPaused"), offset);

        if (!PawnIo.IsInstalled || !PawnIo.AnswersRyzenSmu)
            return new AmdCoApplyResult(false, Loc.Get("NH_SmuPawnIoMissing"), offset);

        lock (Gate)
        {
            var codeName = PawnIo.GetRyzenCodeName();
            if (codeName is not { } cn || !IsSupportedCodeName(cn))
            {
                return new AmdCoApplyResult(false,
                    Loc.Format("NH_SmuUnsupportedFamily", codeName?.ToString() ?? "?"),
                    offset);
            }

            var smuProfile = ResolveSmuProfile(cn);
            if (smuProfile.Mp1CmdSetAllCoreCo is not { } coCmd)
                return new AmdCoApplyResult(false, Loc.Format("NH_SmuCoUnsupportedFamily", cn), LoadCoOffset());

            if (!VerifyMp1MailboxLocked(smuProfile.Mp1AddrRsp))
            {
                return new AmdCoApplyResult(false,
                    Loc.Get("NH_SmuMailboxNoAnswer"),
                    offset);
            }

            var wasDirty = CrashGuard.ActiveDirty.HasFlag(TuningDomains.AmdCo);
            if (offset < 0) CrashGuard.MarkActive(TuningDomains.AmdCo);

            var arg = EncodeAllCoreCoArg(offset);
            var ok = SendMp1CommandLocked(smuProfile.Mp1AddrRsp, coCmd, arg);
            Logger.Info($"AMD SMU CO [{trigger}]: codeName={cn}, rsp=0x{smuProfile.Mp1AddrRsp:X8}, cmd=0x{coCmd:X2}, offset={offset} (arg=0x{arg:X8}, ok={ok}).");

            if (!ok)
            {
                if (offset < 0 && !wasDirty) CrashGuard.MarkClean(TuningDomains.AmdCo);
                return new AmdCoApplyResult(false,
                    Loc.Format("NH_SmuCoRejected", $"0x{coCmd:X2}"),
                    LoadCoOffset());
            }

            SaveCoOffset(offset);
            return new AmdCoApplyResult(true,
                offset == 0
                    ? Loc.Get("NH_SmuCoResetStock")
                    : Loc.Format("NH_SmuCoApplied", offset),
                offset);
        }
    }

    public static AmdSmuApplyResult Apply(PowerProfile profile, bool onBattery, AmdSmuLimits rawLimits, string trigger)
    {
        var limits = NormalizeAndClamp(rawLimits);

        if (!PawnIo.HasAmdCpu)
            return new AmdSmuApplyResult(false, Loc.Get("NH_SmuAmdCpuRequired"), limits);

        if (PawnIo.IsAntiCheatPaused)
            return new AmdSmuApplyResult(false, Loc.Get("NH_SmuPawnIoPaused"), limits);

        if (!PawnIo.IsInstalled || !PawnIo.AnswersRyzenSmu)
            return new AmdSmuApplyResult(false, Loc.Get("NH_SmuPawnIoMissing"), limits);

        lock (Gate)
        {
            var codeName = PawnIo.GetRyzenCodeName();
            if (codeName is not { } cn || !IsSupportedCodeName(cn))
            {
                Logger.Warn($"AMD SMU: unsupported Ryzen codename ({codeName?.ToString() ?? "null"}).");
                return new AmdSmuApplyResult(false, Loc.Format("NH_SmuUnsupportedFamily", codeName?.ToString() ?? "?"), limits);
            }

            var smuProfile = ResolveSmuProfile(cn);
            if (!VerifyMp1MailboxLocked(smuProfile.Mp1AddrRsp))
            {
                return new AmdSmuApplyResult(false,
                    Loc.Get("NH_SmuMailboxNoAnswer"), limits);
            }

            var wasDirty = CrashGuard.ActiveDirty.HasFlag(TuningDomains.AmdSmu);
            CrashGuard.MarkActive(TuningDomains.AmdSmu);

            var stapmMw = (uint)(limits.StapmWatts * 1000);
            var slowMw = (uint)(limits.SlowPptWatts * 1000);
            var fastMw = (uint)(limits.FastPptWatts * 1000);
            var tempC = (uint)limits.TempLimitC;

            var stapmOk = SendMp1CommandLocked(smuProfile.Mp1AddrRsp, Mp1CmdSetStapmLimit, stapmMw);
            if (!stapmOk)
            {
                Logger.Info("AMD SMU: MP1 STAPM 0x14 rejected; trying PSMU 0x31 fallback.");
                stapmOk = PawnIo.SendRyzenRsmuCommand(PsmuCmdSetStapmFallback, stapmMw) is not null;
            }

            var slowOk = SendMp1CommandLocked(smuProfile.Mp1AddrRsp, Mp1CmdSetSlowLimit, slowMw);
            var fastOk = SendMp1CommandLocked(smuProfile.Mp1AddrRsp, Mp1CmdSetFastLimit, fastMw);
            var tempOk = SendMp1CommandLocked(smuProfile.Mp1AddrRsp, Mp1CmdSetTctlTemp, tempC);

            var okCount = (stapmOk ? 1 : 0) + (slowOk ? 1 : 0) + (fastOk ? 1 : 0) + (tempOk ? 1 : 0);
            Logger.Info($"AMD SMU [{trigger}] ({profile}/{(onBattery ? "DC" : "AC")}, codeName={cn}, rsp=0x{smuProfile.Mp1AddrRsp:X8}): " +
                        $"STAPM={limits.StapmWatts}W({stapmOk}), Slow={limits.SlowPptWatts}W({slowOk}), " +
                        $"Fast={limits.FastPptWatts}W({fastOk}), Temp={limits.TempLimitC}C({tempOk}), ok={okCount}/4.");

            return FinalizeLimitWrites(
                limits,
                stapmOk,
                slowOk,
                fastOk,
                tempOk,
                wasDirty,
                () => CrashGuard.MarkClean(TuningDomains.AmdSmu));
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

    private static bool VerifyMp1MailboxLocked(uint mp1AddrRsp)
    {
        if (_mp1Verification is { } v && v.RspAddr == mp1AddrRsp && v.Ok) return true;

        var ok = SendMp1CommandLocked(mp1AddrRsp, Mp1CmdGetSmuVersion, 0);
        _mp1Verification = (mp1AddrRsp, ok);
        Logger.Info($"AMD SMU: MP1 mailbox probe (0x{Mp1AddrMsg:X8}/0x{mp1AddrRsp:X8}/0x{Mp1AddrArg0:X8}) = {ok}.");
        return ok;
    }

    /// <summary>
    /// Executes an AMD MP1 SMU mailbox handshake under <c>Global\Access_PCI</c>:
    /// <c>mp1AddrRsp == 0</c> means the mailbox is busy; any non-zero value means idle/ready
    /// (<c>0x01</c> = OK). We clear <c>mp1AddrRsp</c> to 0, write the 6 argument slots and command ID,
    /// and poll until <c>mp1AddrRsp</c> becomes non-zero. <c>Thread.Sleep</c> is intentionally omitted
    /// while holding <c>Global\Access_PCI</c> so we never stall HWiNFO/monitoring tools across processes.
    /// </summary>
    private static bool SendMp1CommandLocked(uint mp1AddrRsp, uint command, uint arg0)
    {
        return PawnIo.WithPciLock(() =>
        {
            // 1. Wait until response register is non-zero (mailbox idle).
            uint rsp = 0;
            for (var i = 0; i < MaxRetries; i++)
            {
                var r = PawnIo.ReadRyzenSmuRegister(mp1AddrRsp);
                if (r is null) return false;
                rsp = r.Value;
                if (rsp != 0) break;
            }
            if (rsp == 0) return false;

            // 2. Clear response register.
            if (!PawnIo.WriteRyzenSmuRegister(mp1AddrRsp, 0)) return false;

            // 3. Write 6 argument slots (arg0 + zeroes).
            if (!PawnIo.WriteRyzenSmuRegister(Mp1AddrArg0, arg0)) return false;
            for (uint slot = 1; slot < 6; slot++)
            {
                if (!PawnIo.WriteRyzenSmuRegister(Mp1AddrArg0 + slot * 4, 0)) return false;
            }

            // 4. Dispatch command ID.
            if (!PawnIo.WriteRyzenSmuRegister(Mp1AddrMsg, command)) return false;

            // 5. Poll for completion.
            rsp = 0;
            for (var i = 0; i < MaxRetries; i++)
            {
                var r = PawnIo.ReadRyzenSmuRegister(mp1AddrRsp);
                if (r is null) return false;
                rsp = r.Value;
                if (rsp != 0) break;
            }

            return rsp == SmuStatusOk;
        }, timeoutMs: 750);
    }

    private static string KeyPrefix(PowerProfile profile, bool onBattery) =>
        $"AmdSmu_{profile}_{(onBattery ? "DC" : "AC")}";
}
