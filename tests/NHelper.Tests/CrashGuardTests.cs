using System;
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
}
