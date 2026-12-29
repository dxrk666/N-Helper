using System;
using System.Collections.Generic;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using NHelper.Diagnostics;
using NHelper.Simulation;

namespace NHelper.Managers;

[Flags]
public enum TuningDomains
{
    None = 0,
    GpuOc = 1,
    AmdSmu = 2,
    AmdCo = 4
}

/// <summary>
/// Crash protection (inspired by OpenSense's TurnedOffAfterCrash):
/// Marks active GPU OC, AMD SMU, or Curve Optimizer overrides in independent per-domain registry
/// keys whose values hold the Windows boot epoch UTC string when that domain was armed.
/// - On both a manual tray exit (<c>Exit</c>) and a Windows shutdown (<c>SessionEnded</c>), all active
///   dirty domains (<c>GpuOc | AmdSmu | AmdCo</c>) stay armed and <c>CrashGuard_ManualExit</c>
///   records <c>&lt;exitUtc&gt;|&lt;latestEvent41RecordId&gt;</c> so a normal Windows shutdown will
///   NOT false-trip, while an actual unexpected shutdown / BSOD during shutdown or after tray exit
///   (Windows Event Log <c>Kernel-Power</c> EventID 41) still triggers automatic recovery.
/// - If the tray simply restarts inside the same Windows session, the per-domain boot epoch matches
///   and protection stays armed without tripping.
/// </summary>
public static class CrashGuard
{
    internal const string DirtyKey = "CrashGuard_ActiveDirty"; // legacy v0.22.1 bitmask (read-compat only)
    internal const string DirtyGpuOcKey = "CrashGuard_Dirty_GpuOc";
    internal const string DirtyAmdSmuKey = "CrashGuard_Dirty_AmdSmu";
    internal const string DirtyAmdCoKey = "CrashGuard_Dirty_AmdCo";
    internal const string BootUtcKey = "CrashGuard_BootUtc"; // legacy v0.22.2 shared boot epoch (read-compat only)
    internal const string ManualExitKey = "CrashGuard_ManualExit";
    internal const string TrippedKey = "CrashGuard_Tripped";

    internal const double SameBootToleranceSeconds = 90.0;
    internal static readonly TimeSpan ExistingMarkerReuseWindow = TimeSpan.FromMinutes(5);

    public static TuningDomains ActiveDirty
    {
        get
        {
            var result = TuningDomains.None;
            if (TryReadDomainDirty(TuningDomains.GpuOc, out _)) result |= TuningDomains.GpuOc;
            if (TryReadDomainDirty(TuningDomains.AmdSmu, out _)) result |= TuningDomains.AmdSmu;
            if (TryReadDomainDirty(TuningDomains.AmdCo, out _)) result |= TuningDomains.AmdCo;
            return result;
        }
    }

    public static TuningDomains TrippedDomains => (TuningDomains)SettingsManager.Get(TrippedKey, 0);

    public static bool HasWarningBanner => TrippedDomains != TuningDomains.None;

    public static void MarkActive(TuningDomains domain) => MarkActive(domain, CurrentBootEpochUtc());

    internal static void MarkActive(TuningDomains domain, DateTime bootEpochUtc)
    {
        if (domain == TuningDomains.None) return;

        var stamp = bootEpochUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
        if (domain.HasFlag(TuningDomains.GpuOc)) SettingsManager.Save(DirtyGpuOcKey, stamp);
        if (domain.HasFlag(TuningDomains.AmdSmu)) SettingsManager.Save(DirtyAmdSmuKey, stamp);
        if (domain.HasFlag(TuningDomains.AmdCo)) SettingsManager.Save(DirtyAmdCoKey, stamp);
    }

    public static void MarkClean(TuningDomains domain)
    {
        if (domain == TuningDomains.None) return;

        if (domain.HasFlag(TuningDomains.GpuOc)) SettingsManager.Delete(DirtyGpuOcKey);
        if (domain.HasFlag(TuningDomains.AmdSmu)) SettingsManager.Delete(DirtyAmdSmuKey);
        if (domain.HasFlag(TuningDomains.AmdCo)) SettingsManager.Delete(DirtyAmdCoKey);

        var legacy = (TuningDomains)SettingsManager.Get(DirtyKey, 0);
        if ((legacy & domain) != TuningDomains.None)
        {
            var updated = legacy & ~domain;
            if (updated == TuningDomains.None) SettingsManager.Delete(DirtyKey);
            else SettingsManager.Save(DirtyKey, (int)updated);
        }
    }

    public static void MarkAllClean()
    {
        SettingsManager.Delete(DirtyGpuOcKey);
        SettingsManager.Delete(DirtyAmdSmuKey);
        SettingsManager.Delete(DirtyAmdCoKey);
        SettingsManager.Delete(DirtyKey);
        SettingsManager.Delete(BootUtcKey);
        SettingsManager.Delete(ManualExitKey);
    }

    /// <summary>
    /// Called on manual Tray Exit (right-click -> Exit). Keeps all active dirty tuning domains
    /// (<c>GpuOc | AmdSmu | AmdCo</c>) armed and records
    /// <c>&lt;exitUtc&gt;|&lt;latestEvent41RecordId&gt;</c> in <c>ManualExitKey</c> so a
    /// normal Windows shutdown afterward won't false-trip (even if a prior boot had BSOD EventID 41
    /// logged during this boot's startup), while an actual crash still triggers recovery.
    /// </summary>
    public static void MarkCleanOnManualTrayExit()
    {
        if (SimulationRuntime.IsActive)
            return;

        MarkGracefulExitForEvent41Check(
            getActiveDirty: () => ActiveDirty,
            queryLatestEvent41RecordId: QueryLatestKernelPower41RecordId,
            getExistingMarker: () => SettingsManager.Get(ManualExitKey, string.Empty),
            saveSetting: SettingsManager.Save,
            deleteSetting: SettingsManager.Delete,
            utcNow: () => DateTime.UtcNow);
    }

    internal static void MarkCleanOnManualTrayExit(
        Func<TuningDomains> getActiveDirty,
        Func<long?> queryLatestEvent41RecordId,
        Action<TuningDomains> markClean,
        Action<string, object> saveSetting,
        Action<string> deleteSetting,
        Func<DateTime> utcNow,
        Func<string?>? getExistingMarker = null)
    {
        var active = getActiveDirty();
        var remaining = ApplyManualTrayExit(active);
        var toClean = active & ~remaining;
        if (toClean != TuningDomains.None)
            markClean(toClean);

        MarkGracefulExitForEvent41Check(
            getActiveDirty: () => remaining,
            queryLatestEvent41RecordId: queryLatestEvent41RecordId,
            getExistingMarker: getExistingMarker,
            saveSetting: saveSetting,
            deleteSetting: deleteSetting,
            utcNow: utcNow);
    }

    /// <summary>
    /// Called on Windows <c>SessionEnded</c> (shutdown / restart / logoff). Keeps all active
    /// dirty tuning domains (<c>GpuOc | AmdSmu | AmdCo</c>) armed under <c>Kernel-Power</c>
    /// EventID 41 verification so clean shutdowns produce zero false positives while a BSOD
    /// during Windows shutdown still recovers on next boot.
    /// </summary>
    public static void MarkSessionEnded()
    {
        if (SimulationRuntime.IsActive)
            return;

        MarkGracefulExitForEvent41Check(
            getActiveDirty: () => ActiveDirty,
            queryLatestEvent41RecordId: QueryLatestKernelPower41RecordId,
            getExistingMarker: () => SettingsManager.Get(ManualExitKey, string.Empty),
            saveSetting: SettingsManager.Save,
            deleteSetting: SettingsManager.Delete,
            utcNow: () => DateTime.UtcNow);
    }

    internal static void MarkSessionEnded(
        Func<TuningDomains> getActiveDirty,
        Func<long?> queryLatestEvent41RecordId,
        Func<string?> getExistingMarker,
        Action<string, object> saveSetting,
        Action<string> deleteSetting,
        Func<DateTime> utcNow) =>
        MarkGracefulExitForEvent41Check(
            getActiveDirty,
            queryLatestEvent41RecordId,
            getExistingMarker,
            saveSetting,
            deleteSetting,
            utcNow);

    internal static void MarkGracefulExitForEvent41Check(
        Func<TuningDomains> getActiveDirty,
        Func<long?> queryLatestEvent41RecordId,
        Func<string?>? getExistingMarker,
        Action<string, object> saveSetting,
        Action<string> deleteSetting,
        Func<DateTime> utcNow)
    {
        var remaining = ApplyManualTrayExit(getActiveDirty());
        if (remaining == TuningDomains.None)
        {
            deleteSetting(ManualExitKey);
            return;
        }

        var exitUtc = utcNow().ToUniversalTime();
        var baselineRecordId = queryLatestEvent41RecordId();

        // During Windows shutdown, OnSessionEnded() records a baseline before _engine.Dispose() runs
        // MarkCleanOnManualTrayExit() (or vice versa in other exit paths). Never overwrite or weaken
        // a fresh marker written moments earlier if EventLog is now stopping or returns a lower RecordId.
        if (getExistingMarker is not null)
        {
            var existing = ParseManualExitMarker(getExistingMarker());
            if (existing.IsManualExit && existing.ExitUtc is { } existingExitUtc)
            {
                var delta = exitUtc - existingExitUtc;
                if (delta >= -TimeSpan.FromSeconds(5) && delta <= ExistingMarkerReuseWindow)
                {
                    if (baselineRecordId is null)
                    {
                        exitUtc = existingExitUtc;
                        if (existing.BaselineEvent41RecordId is { } preservedId)
                            baselineRecordId = preservedId;
                    }
                    else if (existing.BaselineEvent41RecordId is { } preservedId &&
                             baselineRecordId is { } newId &&
                             newId <= preservedId)
                    {
                        baselineRecordId = preservedId;
                    }
                }
            }
        }

        var marker = FormatManualExitMarker(exitUtc, baselineRecordId);
        saveSetting(ManualExitKey, marker);
    }

    internal readonly record struct ManualExitMarker(
        bool IsManualExit,
        DateTime? ExitUtc,
        long? BaselineEvent41RecordId);

    internal static string FormatManualExitMarker(DateTime exitUtc, long? latestEvent41RecordId)
    {
        var iso = exitUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
        return latestEvent41RecordId is { } id ? $"{iso}|{id}" : $"{iso}|?";
    }

    internal static ManualExitMarker ParseManualExitMarker(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || string.Equals(raw.Trim(), "0", StringComparison.Ordinal))
            return new ManualExitMarker(false, null, null);

        var trimmed = raw.Trim();
        if (string.Equals(trimmed, "1", StringComparison.Ordinal))
            return new ManualExitMarker(true, null, null);

        var parts = trimmed.Split('|');
        var exitUtc = TryParseUtc(parts[0]);
        long? baselineId = null;
        if (parts.Length >= 2 && long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedId))
            baselineId = parsedId;

        return exitUtc.HasValue || baselineId.HasValue
            ? new ManualExitMarker(true, exitUtc, baselineId)
            : new ManualExitMarker(true, null, null);
    }

    /// <summary>
    /// Pure helper verifying whether a Kernel-Power EventID 41 represents a crash AFTER a manual
    /// tray exit rather than a stale EventID 41 logged during the current boot's startup from an
    /// earlier boot's BSOD.
    /// </summary>
    internal static bool IsEvent41NewerThanMarker(
        DateTime eventCreatedUtc,
        long? eventRecordId,
        DateTime domainBootUtc,
        ManualExitMarker marker)
    {
        if (marker.BaselineEvent41RecordId is { } baseId && eventRecordId is { } evtId)
            return evtId > baseId;

        if (marker.ExitUtc is { } exitUtc)
            return eventCreatedUtc > exitUtc;

        // Legacy v0.22.3 marker ("1") without timestamp/recordId: require event strictly after boot.
        return eventCreatedUtc > domainBootUtc;
    }

    /// <summary>Pure helper describing which dirty domains stay armed after a manual tray exit.</summary>
    internal static TuningDomains ApplyManualTrayExit(TuningDomains active) => active;

    /// <summary>
    /// Evaluates per-domain dirty state on tray startup. Returns which tuning domains were disabled
    /// due to an unclean shutdown (BSOD / power loss).
    /// </summary>
    public static TuningDomains CheckAndRecoverOnBoot() =>
        SimulationRuntime.IsActive
            ? TuningDomains.None
            : CheckAndRecoverOnBoot(CurrentBootEpochUtc(), unexpectedShutdownProbe: null);

    internal static TuningDomains CheckAndRecoverOnBoot(
        DateTime currentBootUtc,
        Func<DateTime, bool>? unexpectedShutdownProbe = null)
    {
        var marker = ParseManualExitMarker(SettingsManager.Get(ManualExitKey, string.Empty));
        var manualExit = marker.IsManualExit;
        Func<DateTime, bool> probe = unexpectedShutdownProbe ?? (bootUtc => HasUnexpectedShutdownAfter(bootUtc, marker));

        var staleToTrip = TuningDomains.None;
        var staleToClearCleanly = TuningDomains.None;
        var sameSessionArmed = TuningDomains.None;

        foreach (var domain in new[] { TuningDomains.GpuOc, TuningDomains.AmdSmu, TuningDomains.AmdCo })
        {
            if (!TryReadDomainDirty(domain, out var domainBootUtc))
                continue;

            switch (EvaluateDomainAtBoot(domainBootUtc, currentBootUtc, manualExit, probe))
            {
                case BootDomainAction.KeepArmedSameSession:
                    sameSessionArmed |= domain;
                    break;
                case BootDomainAction.ClearAfterNormalShutdown:
                    staleToClearCleanly |= domain;
                    break;
                case BootDomainAction.TripAndRecover:
                    staleToTrip |= domain;
                    break;
            }
        }

        // The tray is now running again and listening to SessionEnded.
        if (manualExit)
            SettingsManager.Delete(ManualExitKey);

        if (staleToClearCleanly != TuningDomains.None)
        {
            Logger.Info($"CrashGuard: clearing stale marks ({staleToClearCleanly}) after graceful exit / normal Windows shutdown.");
            MarkClean(staleToClearCleanly);
        }

        if (sameSessionArmed != TuningDomains.None && staleToTrip == TuningDomains.None)
        {
            Logger.Info($"CrashGuard: tray restarted within the same Windows boot session (dirty={sameSessionArmed}); keeping protection armed without tripping.");
            return TuningDomains.None;
        }

        if (staleToTrip == TuningDomains.None)
            return TuningDomains.None;

        var recovered = EvaluateCrashRecovery(staleToTrip);
        if (recovered.HasFlag(TuningDomains.GpuOc))
        {
            SettingsManager.Save("ManageGpuClocks", 0);
            Logger.Warn("CrashGuard: unclean shutdown detected while GPU OC was active — GPU tuning automatically disabled.");
        }

        if (recovered.HasFlag(TuningDomains.AmdSmu))
        {
            SettingsManager.Save("ManageAmdSmu", 0);
            Logger.Warn("CrashGuard: unclean shutdown detected while AMD SMU limits were active — AMD SMU tuning automatically disabled.");
        }

        if (recovered.HasFlag(TuningDomains.AmdCo))
        {
            SettingsManager.Save("AmdCoOffset", 0);
            Logger.Warn("CrashGuard: unclean shutdown detected while AMD Curve Optimizer was active — CO offset automatically reset to 0.");
        }

        SettingsManager.Save(TrippedKey, (int)(TrippedDomains | recovered));
        MarkClean(recovered);

        // Clean up legacy shared BootUtc key once no legacy bitmask entries remain.
        if ((TuningDomains)SettingsManager.Get(DirtyKey, 0) == TuningDomains.None)
            SettingsManager.Delete(BootUtcKey);

        return recovered;
    }

    // Primary boot-session mechanism: Windows Fast Startup (HiberbootEnabled) resumes from hiberfil.sys
    // across normal shutdowns, so BootId / Kernel-General EventID 12 are not drop-in replacements.
    internal static DateTime CurrentBootEpochUtc() =>
        DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);

    internal static DateTime? ReadSavedBootEpochUtc() =>
        TryParseUtc(SettingsManager.Get(BootUtcKey, string.Empty));

    internal static bool IsSameBootSession(DateTime? savedBootUtc, DateTime currentBootUtc,
        double toleranceSeconds = SameBootToleranceSeconds) =>
        savedBootUtc is { } saved && Math.Abs((currentBootUtc - saved).TotalSeconds) < toleranceSeconds;

    internal enum BootDomainAction
    {
        KeepArmedSameSession,
        ClearAfterNormalShutdown,
        TripAndRecover
    }

    /// <summary>Pure per-domain boot decision helper for deterministic unit testing.</summary>
    internal static BootDomainAction EvaluateDomainAtBoot(
        DateTime? domainBootUtc,
        DateTime currentBootUtc,
        bool manualExit,
        Func<DateTime, bool> unexpectedShutdownProbe)
    {
        if (IsSameBootSession(domainBootUtc, currentBootUtc))
            return BootDomainAction.KeepArmedSameSession;

        if (!manualExit)
            return BootDomainAction.TripAndRecover;

        return domainBootUtc is { } bootTime && unexpectedShutdownProbe(bootTime)
            ? BootDomainAction.TripAndRecover
            : BootDomainAction.ClearAfterNormalShutdown;
    }

    /// <summary>Pure state-transition helper for unit testing.</summary>
    internal static TuningDomains EvaluateCrashRecovery(TuningDomains dirtyAtBoot) => dirtyAtBoot;

    public static void DismissBanner()
    {
        SettingsManager.Save(TrippedKey, 0);
    }

    private static bool TryReadDomainDirty(TuningDomains domain, out DateTime? domainBootUtc)
    {
        domainBootUtc = null;
        var key = KeyFor(domain);
        if (key is not null)
        {
            var raw = SettingsManager.Get(key, string.Empty);
            if (!string.IsNullOrWhiteSpace(raw) && !string.Equals(raw, "0", StringComparison.Ordinal))
            {
                // v0.22.3 stores ISO UTC directly; v0.22.2 stored DWORD 1 + shared BootUtcKey.
                domainBootUtc = TryParseUtc(raw) ?? ReadSavedBootEpochUtc();
                return true;
            }
        }

        var legacy = (TuningDomains)SettingsManager.Get(DirtyKey, 0);
        if (legacy.HasFlag(domain))
        {
            domainBootUtc = ReadSavedBootEpochUtc();
            return true;
        }

        return false;
    }

    private static string? KeyFor(TuningDomains domain) => domain switch
    {
        TuningDomains.GpuOc => DirtyGpuOcKey,
        TuningDomains.AmdSmu => DirtyAmdSmuKey,
        TuningDomains.AmdCo => DirtyAmdCoKey,
        _ => null
    };

    private static DateTime? TryParseUtc(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return DateTime.TryParse(raw, CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed
            : null;
    }

    private static long? QueryLatestKernelPower41RecordId()
    {
        try
        {
            var query = new EventLogQuery(
                "System",
                PathType.LogName,
                "*[System[Provider[@Name='Microsoft-Windows-Kernel-Power'] and (EventID=41)]]")
            {
                ReverseDirection = true
            };

            using var reader = new EventLogReader(query);
            using var evt = reader.ReadEvent();
            // 0 means the System log was readable and contains no EventID 41 entries yet.
            return evt?.RecordId ?? 0L;
        }
        catch (Exception ex)
        {
            Logger.Warn("CrashGuard: could not read baseline Kernel-Power EventID 41 RecordId.", ex);
            return null;
        }
    }

    internal static bool EvaluateEvent41Stream(
        IEnumerable<(DateTime? TimeCreated, long? RecordId)> events,
        DateTime domainBootUtc,
        ManualExitMarker marker,
        int maxValidEvents = 5,
        int maxRawEvents = 50)
    {
        var rawChecked = 0;
        var validChecked = 0;

        using var enumerator = events.GetEnumerator();
        while (rawChecked < maxRawEvents && validChecked < maxValidEvents && enumerator.MoveNext())
        {
            rawChecked++;
            var (timeCreated, recordId) = enumerator.Current;
            if (timeCreated is not { } created)
                continue;

            validChecked++;
            var createdUtc = created.ToUniversalTime();
            if (IsEvent41NewerThanMarker(createdUtc, recordId, domainBootUtc, marker))
                return true;
        }

        return false;
    }

    private static IEnumerable<(DateTime? TimeCreated, long? RecordId)> ReadKernelPower41Events(EventLogReader reader)
    {
        while (true)
        {
            using var evt = reader.ReadEvent();
            if (evt is null) yield break;
            yield return (evt.TimeCreated, evt.RecordId);
        }
    }

    private static bool HasUnexpectedShutdownAfter(DateTime domainBootUtc, ManualExitMarker marker)
    {
        try
        {
            var query = new EventLogQuery(
                "System",
                PathType.LogName,
                "*[System[Provider[@Name='Microsoft-Windows-Kernel-Power'] and (EventID=41)]]")
            {
                ReverseDirection = true
            };

            using var reader = new EventLogReader(query);
            return EvaluateEvent41Stream(ReadKernelPower41Events(reader), domainBootUtc, marker);
        }
        catch (Exception ex)
        {
            Logger.Warn("CrashGuard: could not query Kernel-Power event log; assuming normal shutdown after graceful exit.", ex);
        }

        return false;
    }
}
