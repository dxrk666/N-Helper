using System;
using System.Collections.Generic;
using System.Linq;
using NHelper.Managers;
using Xunit;

namespace NHelper.Tests;

public class CrashGuardTests
{
    [Theory]
    [InlineData(TuningDomains.None, TuningDomains.None)]
    [InlineData(TuningDomains.GpuOc, TuningDomains.GpuOc)]
    [InlineData(TuningDomains.AmdSmu, TuningDomains.AmdSmu)]
    [InlineData(TuningDomains.GpuOc | TuningDomains.AmdSmu, TuningDomains.GpuOc | TuningDomains.AmdSmu)]
    public void EvaluateCrashRecovery_ReturnsExactDirtyDomains(TuningDomains dirty, TuningDomains expected)
    {
        Assert.Equal(expected, CrashGuard.EvaluateCrashRecovery(dirty));
    }

    [Fact]
    public void TuningDomains_BitFlagsComposeAndMaskIndependently()
    {
        var combined = TuningDomains.GpuOc | TuningDomains.AmdSmu | TuningDomains.AmdCo;
        Assert.True(combined.HasFlag(TuningDomains.GpuOc));
        Assert.True(combined.HasFlag(TuningDomains.AmdSmu));
        Assert.True(combined.HasFlag(TuningDomains.AmdCo));

        var withoutGpu = combined & ~TuningDomains.GpuOc;
        Assert.Equal(TuningDomains.AmdSmu | TuningDomains.AmdCo, withoutGpu);
    }

    [Fact]
    public void PerDomainRegistryKeys_AreDistinctForAtomicUpdates()
    {
        var keys = new[]
        {
            CrashGuard.DirtyGpuOcKey,
            CrashGuard.DirtyAmdSmuKey,
            CrashGuard.DirtyAmdCoKey,
            CrashGuard.BootUtcKey,
            CrashGuard.ManualExitKey,
            CrashGuard.TrippedKey
        };

        Assert.Equal(keys.Length, new System.Collections.Generic.HashSet<string>(keys, StringComparer.OrdinalIgnoreCase).Count);
    }

    [Fact]
    public void IsSameBootSession_MatchesWithinToleranceAndDetectsReboot()
    {
        var boot = new DateTime(2026, 12, 12, 6, 0, 0, DateTimeKind.Utc);

        Assert.True(CrashGuard.IsSameBootSession(boot, boot.AddSeconds(12)));
        Assert.True(CrashGuard.IsSameBootSession(boot, boot.AddSeconds(-45)));
        Assert.False(CrashGuard.IsSameBootSession(boot, boot.AddSeconds(95)));
        Assert.False(CrashGuard.IsSameBootSession(boot, boot.AddMinutes(10)));
        Assert.False(CrashGuard.IsSameBootSession(null, boot));
    }

    [Fact]
    public void ApplyManualTrayExit_DisarmsSafeAmdSmuWhileKeepingGpuOcAndAmdCoArmed()
    {
        var all = TuningDomains.GpuOc | TuningDomains.AmdSmu | TuningDomains.AmdCo;
        Assert.Equal(TuningDomains.GpuOc | TuningDomains.AmdCo, CrashGuard.ApplyManualTrayExit(all));
        Assert.Equal(TuningDomains.None, CrashGuard.ApplyManualTrayExit(TuningDomains.AmdSmu));
        Assert.Equal(TuningDomains.GpuOc, CrashGuard.ApplyManualTrayExit(TuningDomains.GpuOc));
    }

    [Fact]
    public void EvaluateDomainAtBoot_HandlesSameBootManualExitNormalShutdownAndBsod()
    {
        var boot1 = new DateTime(2026, 12, 12, 6, 0, 0, DateTimeKind.Utc);
        var boot2 = boot1.AddHours(2);

        // Same boot session -> always keep armed, never trip (even if manualExit was set).
        Assert.Equal(
            CrashGuard.BootDomainAction.KeepArmedSameSession,
            CrashGuard.EvaluateDomainAtBoot(boot1, boot1.AddSeconds(20), manualExit: false, _ => true));
        Assert.Equal(
            CrashGuard.BootDomainAction.KeepArmedSameSession,
            CrashGuard.EvaluateDomainAtBoot(boot1, boot1.AddSeconds(20), manualExit: true, _ => true));

        // Different boot while tray was running (manualExit=false) -> trip and recover.
        Assert.Equal(
            CrashGuard.BootDomainAction.TripAndRecover,
            CrashGuard.EvaluateDomainAtBoot(boot1, boot2, manualExit: false, _ => false));

        // Different boot after manual tray exit + normal Windows shutdown (no Kernel-Power 41) -> clear cleanly.
        Assert.Equal(
            CrashGuard.BootDomainAction.ClearAfterNormalShutdown,
            CrashGuard.EvaluateDomainAtBoot(boot1, boot2, manualExit: true, _ => false));

        // Different boot after manual tray exit + real BSOD (Kernel-Power 41 logged) -> trip and recover.
        Assert.Equal(
            CrashGuard.BootDomainAction.TripAndRecover,
            CrashGuard.EvaluateDomainAtBoot(boot1, boot2, manualExit: true, _ => true));
    }

    [Fact]
    public void ManualExitMarker_IgnoresPriorBootEvent41LoggedDuringCurrentBootStartup()
    {
        var boot1 = new DateTime(2026, 12, 12, 10, 0, 0, DateTimeKind.Utc);
        var priorBsodLoggedAtStartup = boot1.AddSeconds(8); // Windows logs Boot 0's EventID 41 during Boot 1 startup
        var manualExitUtc = boot1.AddMinutes(30);
        var boot2 = boot1.AddHours(2);

        var raw = CrashGuard.FormatManualExitMarker(manualExitUtc, latestEvent41RecordId: 5000);
        var marker = CrashGuard.ParseManualExitMarker(raw);

        Assert.True(marker.IsManualExit);
        Assert.Equal(manualExitUtc, marker.ExitUtc);
        Assert.Equal(5000L, marker.BaselineEvent41RecordId);

        // Prior boot's EventID 41 (same RecordId 5000, timestamp before manualExitUtc) MUST NOT trip.
        Assert.False(CrashGuard.IsEvent41NewerThanMarker(priorBsodLoggedAtStartup, 5000L, boot1, marker));
        Assert.False(CrashGuard.IsEvent41NewerThanMarker(priorBsodLoggedAtStartup, null, boot1, marker));

        // A real BSOD after manual exit produces a newer RecordId (5001) at Boot 2 startup -> MUST trip.
        Assert.True(CrashGuard.IsEvent41NewerThanMarker(boot2.AddSeconds(5), 5001L, boot1, marker));
        Assert.True(CrashGuard.IsEvent41NewerThanMarker(boot2.AddSeconds(5), null, boot1, marker));

        // Baseline RecordId = 0 (clean Event Log before manual exit) -> any new EventID 41 trips.
        var cleanMarker = CrashGuard.ParseManualExitMarker(CrashGuard.FormatManualExitMarker(manualExitUtc, 0L));
        Assert.True(CrashGuard.IsEvent41NewerThanMarker(boot2.AddSeconds(5), 42L, boot1, cleanMarker));

        // Legacy v0.22.3 "1" marker remains readable.
        var legacy = CrashGuard.ParseManualExitMarker("1");
        Assert.True(legacy.IsManualExit);
        Assert.Null(legacy.ExitUtc);
        Assert.Null(legacy.BaselineEvent41RecordId);
    }

    [Fact]
    public void EvaluateEvent41Stream_SkipsLeadingNullTimestampsWithoutBurningValidBudget()
    {
        var boot1 = new DateTime(2026, 12, 12, 10, 0, 0, DateTimeKind.Utc);
        var exitUtc = boot1.AddMinutes(30);
        var crashUtc = boot1.AddHours(1);
        var marker = CrashGuard.ParseManualExitMarker(CrashGuard.FormatManualExitMarker(exitUtc, 5000L));

        var events = Enumerable.Repeat<(DateTime? TimeCreated, long? RecordId)>((null, null), 8)
            .Append((crashUtc, 5001L));

        Assert.True(CrashGuard.EvaluateEvent41Stream(events, boot1, marker));
    }

    [Fact]
    public void EvaluateEvent41Stream_CapsRawEventsToPreventUnboundedScanOnCorruptLog()
    {
        var boot1 = new DateTime(2026, 12, 12, 10, 0, 0, DateTimeKind.Utc);
        var exitUtc = boot1.AddMinutes(30);
        var crashUtc = boot1.AddHours(1);
        var marker = CrashGuard.ParseManualExitMarker(CrashGuard.FormatManualExitMarker(exitUtc, 5000L));

        var rawReads = 0;
        IEnumerable<(DateTime? TimeCreated, long? RecordId)> CorruptInfiniteStream()
        {
            while (true)
            {
                rawReads++;
                yield return rawReads <= 55 ? (null, null) : (crashUtc, 5001L);
            }
        }

        Assert.False(CrashGuard.EvaluateEvent41Stream(CorruptInfiniteStream(), boot1, marker));
        Assert.Equal(50, rawReads);
    }

    [Fact]
    public void MarkCleanOnManualTrayExit_CapturesBaselineBeforeMarkCleanAndSkipsQueryWhenOnlyAmdSmuDirty()
    {
        var fixedExitUtc = new DateTime(2026, 12, 12, 12, 0, 0, DateTimeKind.Utc);

        // Case 1: AmdSmu + GpuOc dirty -> baseline captured BEFORE MarkClean(AmdSmu), ManualExitKey written.
        var dirty1 = TuningDomains.AmdSmu | TuningDomains.GpuOc;
        var ops1 = new List<string>();
        string? savedMarker = null;

        CrashGuard.MarkCleanOnManualTrayExit(
            getActiveDirty: () => dirty1,
            queryLatestEvent41RecordId: () =>
            {
                ops1.Add("query41");
                return 777L;
            },
            markClean: d =>
            {
                ops1.Add($"clean:{d}");
                dirty1 &= ~d;
            },
            saveSetting: (k, v) =>
            {
                ops1.Add($"save:{k}");
                savedMarker = Assert.IsType<string>(v);
            },
            deleteSetting: k => ops1.Add($"delete:{k}"),
            utcNow: () => fixedExitUtc);

        Assert.Equal(new[] { "query41", "clean:AmdSmu", $"save:{CrashGuard.ManualExitKey}" }, ops1);
        Assert.Equal(TuningDomains.GpuOc, dirty1);
        Assert.NotNull(savedMarker);
        var parsed = CrashGuard.ParseManualExitMarker(savedMarker);
        Assert.True(parsed.IsManualExit);
        Assert.Equal(fixedExitUtc, parsed.ExitUtc);
        Assert.Equal(777L, parsed.BaselineEvent41RecordId);

        // Case 2: Only AmdSmu dirty -> Event 41 query skipped, ManualExitKey deleted, no stray marker written.
        var dirty2 = TuningDomains.AmdSmu;
        var ops2 = new List<string>();
        var queryCalled = false;

        CrashGuard.MarkCleanOnManualTrayExit(
            getActiveDirty: () => dirty2,
            queryLatestEvent41RecordId: () =>
            {
                queryCalled = true;
                return 888L;
            },
            markClean: d =>
            {
                ops2.Add($"clean:{d}");
                dirty2 &= ~d;
            },
            saveSetting: (k, _) => ops2.Add($"save:{k}"),
            deleteSetting: k => ops2.Add($"delete:{k}"),
            utcNow: () => fixedExitUtc);

        Assert.False(queryCalled);
        Assert.Equal(TuningDomains.None, dirty2);
        Assert.Equal(new[] { "clean:AmdSmu", $"delete:{CrashGuard.ManualExitKey}" }, ops2);
    }
}
