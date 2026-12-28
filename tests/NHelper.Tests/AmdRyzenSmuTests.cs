using NHelper.Enums;
using NHelper.Managers;
using Xunit;

namespace NHelper.Tests;

[Collection("AppEventsStatic")]
public class AmdRyzenSmuTests
{
    [Fact]
    public void NormalizeAndClamp_EnforcesEnvelopeAndMonotonicOrdering()
    {
        // Out-of-bounds values above max
        var high = AmdRyzenSmuManager.NormalizeAndClamp(new AmdSmuLimits(120, 150, 200, 110));
        Assert.Equal(54, high.StapmWatts);
        Assert.Equal(54, high.SlowPptWatts);
        Assert.Equal(65, high.FastPptWatts);
        Assert.Equal(95, high.TempLimitC);

        // Out-of-bounds values below min
        var low = AmdRyzenSmuManager.NormalizeAndClamp(new AmdSmuLimits(5, 8, 10, 40));
        Assert.Equal(15, low.StapmWatts);
        Assert.Equal(15, low.SlowPptWatts);
        Assert.Equal(15, low.FastPptWatts);
        Assert.Equal(70, low.TempLimitC);
    }

    [Fact]
    public void NormalizeAndClamp_PromotesSlowAndFastWhenBelowStapm()
    {
        // STAPM = 45, Slow = 30, Fast = 25 -> must normalize to 45 / 45 / 45
        var normalized = AmdRyzenSmuManager.NormalizeAndClamp(new AmdSmuLimits(45, 30, 25, 88));
        Assert.Equal(45, normalized.StapmWatts);
        Assert.Equal(45, normalized.SlowPptWatts);
        Assert.Equal(45, normalized.FastPptWatts);
        Assert.Equal(88, normalized.TempLimitC);
    }

    [Theory]
    [InlineData(1, true)]   // Renoir
    [InlineData(13, true)]  // Cezanne
    [InlineData(22, true)]  // Lucienne
    [InlineData(23, true)]  // Phoenix (Ryzen 7040 / 8845HS Model 0x75)
    [InlineData(30, true)]  // Hawk Point (Model 0x7C)
    [InlineData(10, true)]  // Rembrandt
    [InlineData(31, true)]  // Strix Point
    [InlineData(0, false)]  // Unknown
    [InlineData(7, false)]  // Desktop Vermeer (must reject)
    [InlineData(17, false)] // Desktop Raphael (must reject)
    public void IsSupportedCodeName_OnlyAllowsSafeMobileApus(int codeName, bool expected)
    {
        Assert.Equal(expected, AmdRyzenSmuManager.IsSupportedCodeName(codeName));
    }

    [Theory]
    [InlineData(1, 0x03B10564u, null)]   // Renoir: MP1 RSP 0x03B10564, no All-Core CO
    [InlineData(22, 0x03B10564u, null)]  // Lucienne: MP1 RSP 0x03B10564, no All-Core CO
    [InlineData(13, 0x03B10564u, 0x55u)] // Cezanne: MP1 RSP 0x03B10564, CO cmd 0x55
    [InlineData(10, 0x03B10578u, 0x4Cu)] // Rembrandt
    [InlineData(23, 0x03B10578u, 0x4Cu)] // Phoenix
    [InlineData(24, 0x03B10578u, 0x4Cu)] // Phoenix2
    [InlineData(30, 0x03B10578u, 0x4Cu)] // Hawk Point
    [InlineData(31, 0x03B10578u, 0x4Cu)] // Strix Point
    [InlineData(null, 0x03B10578u, 0x4Cu)] // Fallback
    public void ResolveSmuProfile_MapsRenoirLucienneCezanneAndModernFamiliesCorrectly(
        int? codeName, uint expectedRsp, uint? expectedCoCmd)
    {
        var profile = AmdRyzenSmuManager.ResolveSmuProfile(codeName);
        Assert.Equal(expectedRsp, profile.Mp1AddrRsp);
        Assert.Equal(expectedCoCmd, profile.Mp1CmdSetAllCoreCo);
    }

    [Fact]
    public void Mp1Constants_MatchCommonMobileSmuAddressesAndCommands()
    {
        Assert.Equal(0x03B10528u, AmdRyzenSmuManager.Mp1AddrMsg);
        Assert.Equal(0x03B10564u, AmdRyzenSmuManager.Mp1AddrRspRenoirCezanne);
        Assert.Equal(0x03B10578u, AmdRyzenSmuManager.Mp1AddrRspDefault);
        Assert.Equal(0x03B10998u, AmdRyzenSmuManager.Mp1AddrArg0);
        Assert.Equal(0x02u, AmdRyzenSmuManager.Mp1CmdGetSmuVersion);
        Assert.Equal(0x14u, AmdRyzenSmuManager.Mp1CmdSetStapmLimit);
        Assert.Equal(0x15u, AmdRyzenSmuManager.Mp1CmdSetFastLimit);
        Assert.Equal(0x16u, AmdRyzenSmuManager.Mp1CmdSetSlowLimit);
        Assert.Equal(0x19u, AmdRyzenSmuManager.Mp1CmdSetTctlTemp);
        Assert.Equal(0x55u, AmdRyzenSmuManager.Mp1CmdSetAllCoreCoCezanne);
        Assert.Equal(0x4Cu, AmdRyzenSmuManager.Mp1CmdSetAllCoreCoDefault);
    }

    [Fact]
    public void VerificationCache_IsKeyedByMp1RspAddressAndResetsCleanly()
    {
        var prevMp1 = AmdRyzenSmuManager.Mp1VerifiedForTest;
        try
        {
            AmdRyzenSmuManager.ResetVerificationCache();
            Assert.Null(AmdRyzenSmuManager.Mp1VerifiedForTest);
            Assert.False(AmdRyzenSmuManager.IsMp1VerifiedFor(AmdRyzenSmuManager.Mp1AddrRspDefault));
            Assert.False(AmdRyzenSmuManager.IsMp1VerifiedFor(AmdRyzenSmuManager.Mp1AddrRspRenoirCezanne));

            AmdRyzenSmuManager.Mp1VerifiedForTest = true;
            Assert.True(AmdRyzenSmuManager.Mp1VerifiedForTest);
            Assert.True(AmdRyzenSmuManager.IsMp1VerifiedFor(AmdRyzenSmuManager.Mp1AddrRspDefault));
            Assert.False(AmdRyzenSmuManager.IsMp1VerifiedFor(AmdRyzenSmuManager.Mp1AddrRspRenoirCezanne));

            AmdRyzenSmuManager.ResetVerificationCache();
            Assert.Null(AmdRyzenSmuManager.Mp1VerifiedForTest);
            Assert.False(AmdRyzenSmuManager.IsMp1VerifiedFor(AmdRyzenSmuManager.Mp1AddrRspDefault));

            AmdRyzenSmuManager.Mp1VerifiedForTest = false;
            Assert.False(AmdRyzenSmuManager.Mp1VerifiedForTest);
            Assert.False(AmdRyzenSmuManager.IsMp1VerifiedFor(AmdRyzenSmuManager.Mp1AddrRspDefault));
        }
        finally
        {
            AmdRyzenSmuManager.Mp1VerifiedForTest = prevMp1;
        }
    }

    [Theory]
    [InlineData(0, 0u)]
    [InlineData(-15, 0x000FFFF1u)]
    [InlineData(-30, 0x000FFFE2u)]
    [InlineData(-50, 0x000FFFE2u)] // clamped to -30
    [InlineData(10, 0u)]           // never positive overvolt
    public void EncodeAllCoreCoArg_ClampsAndEncodes20BitTwosComplement(int rawOffset, uint expectedArg)
    {
        Assert.Equal(expectedArg, AmdRyzenSmuManager.EncodeAllCoreCoArg(rawOffset));
    }

    [Fact]
    public void Presets_AreAllValidAndWithinSafeEnvelope()
    {
        Assert.Equal(5, AmdRyzenSmuManager.Presets.Count);
        foreach (var preset in AmdRyzenSmuManager.Presets)
        {
            Assert.True(AmdRyzenSmuManager.TryGetPreset(preset.Key, out var resolved));
            var clamped = AmdRyzenSmuManager.NormalizeAndClamp(resolved);
            Assert.Equal(resolved, clamped);
        }

        Assert.True(AmdRyzenSmuManager.TryGetPreset("Performance", out var perf));
        Assert.Equal(new AmdSmuLimits(45, 50, 60, 90), perf);
        Assert.Equal(perf, AmdRyzenSmuManager.NormalizeAndClamp(perf));

        Assert.False(AmdRyzenSmuManager.TryGetPreset("UnknownPreset", out _));
    }

    [Fact]
    public void GetDefaultLimits_EcoOnBattery_IsStrictlyBelowQuietAndBalanced()
    {
        var ecoDc = AmdRyzenSmuManager.GetDefaultLimits(PowerProfile.Eco, onBattery: true);
        var quietDc = AmdRyzenSmuManager.GetDefaultLimits(PowerProfile.Quiet, onBattery: true);
        var balancedDc = AmdRyzenSmuManager.GetDefaultLimits(PowerProfile.Balanced, onBattery: true);

        Assert.True(ecoDc.StapmWatts < quietDc.StapmWatts);
        Assert.True(ecoDc.SlowPptWatts < quietDc.SlowPptWatts);
        Assert.True(ecoDc.FastPptWatts < quietDc.FastPptWatts);
        Assert.True(ecoDc.TempLimitC < quietDc.TempLimitC);
        Assert.True(ecoDc.StapmWatts < balancedDc.StapmWatts);
    }

    [Fact]
    public void FinalizeLimitWrites_AllFourSucceeded_ReturnsFullSuccessAndKeepsCrashGuardArmed()
    {
        var limits = new AmdSmuLimits(45, 50, 60, 90);
        bool disarmCalled = false;

        var result = AmdRyzenSmuManager.FinalizeLimitWrites(
            limits,
            stapmOk: true,
            slowOk: true,
            fastOk: true,
            tempOk: true,
            wasDirty: false,
            disarmCrashGuard: () => disarmCalled = true);

        Assert.True(result.Ok);
        Assert.False(result.PartialSuccess);
        Assert.Equal(4, result.AppliedCount);
        Assert.Equal(4, result.TotalCount);
        Assert.Equal(limits, result.Applied);
        Assert.False(disarmCalled);
    }

    [Theory]
    [InlineData(true, false, false, false, 1)]
    [InlineData(true, true, false, false, 2)]
    [InlineData(true, true, true, false, 3)]
    [InlineData(false, true, true, true, 3)]
    public void FinalizeLimitWrites_PartialSuccess_ReturnsOkWithPartialFlagAndKeepsCrashGuardArmed(
        bool stapmOk, bool slowOk, bool fastOk, bool tempOk, int expectedCount)
    {
        var limits = new AmdSmuLimits(40, 45, 55, 88);
        bool disarmCalled = false;

        var result = AmdRyzenSmuManager.FinalizeLimitWrites(
            limits,
            stapmOk,
            slowOk,
            fastOk,
            tempOk,
            wasDirty: false,
            disarmCrashGuard: () => disarmCalled = true);

        Assert.True(result.Ok);
        Assert.True(result.PartialSuccess);
        Assert.Equal(expectedCount, result.AppliedCount);
        Assert.Equal(4, result.TotalCount);
        Assert.Equal(limits, result.Applied);
        Assert.Contains($"{expectedCount}/4", result.Message);
        Assert.False(disarmCalled);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void FinalizeLimitWrites_AllFailed_DisarmsCrashGuardOnlyWhenNotPreviouslyDirty(
        bool wasDirty, bool expectedDisarm)
    {
        var limits = new AmdSmuLimits(45, 50, 58, 90);
        bool disarmCalled = false;

        var result = AmdRyzenSmuManager.FinalizeLimitWrites(
            limits,
            stapmOk: false,
            slowOk: false,
            fastOk: false,
            tempOk: false,
            wasDirty: wasDirty,
            disarmCrashGuard: () => disarmCalled = true);

        Assert.False(result.Ok);
        Assert.False(result.PartialSuccess);
        Assert.Equal(0, result.AppliedCount);
        Assert.Equal(4, result.TotalCount);
        Assert.Equal(limits, result.Applied);
        Assert.Equal(expectedDisarm, disarmCalled);
    }

    [Fact]
    public void AmdSmuApplyResult_Constructors_PreserveBackwardCompatibility()
    {
        var limits = new AmdSmuLimits(35, 42, 48, 85);

        var legacy = new AmdSmuApplyResult(true, "SMU OK", limits);
        Assert.True(legacy.Ok);
        Assert.Equal("SMU OK", legacy.Message);
        Assert.Equal(limits, legacy.Applied);
        Assert.False(legacy.PartialSuccess);
        Assert.Equal(0, legacy.AppliedCount);
        Assert.Equal(0, legacy.TotalCount);

        var partialNoLimits = new AmdSmuApplyResult(true, "Partial", true, 2, 4);
        Assert.True(partialNoLimits.Ok);
        Assert.Equal("Partial", partialNoLimits.Message);
        Assert.True(partialNoLimits.PartialSuccess);
        Assert.Equal(2, partialNoLimits.AppliedCount);
        Assert.Equal(4, partialNoLimits.TotalCount);
    }

    // =========================================================================
    // Stage 2 Item 5: AMD SMU Stock Baseline Capture & Restoration
    // =========================================================================

    [Fact]
    public void StockBaseline_CapturedOnceBeforeFirstCustomWrite_AndNeverOverwrittenByCustomOverrides()
    {
        AmdRyzenSmuManager.ResetVerificationCache();
        AmdRyzenSmuManager.ResetBaselineStateForTest();
        try
        {
            AmdRyzenSmuManager.Mp1VerifiedForTest = true;

            int pmReads = 0;
            // Leading PM table floats: [0]=STAPM (43W), [2]=Fast (59W), [4]=Slow (49W)
            float[] currentPmTable = { 43f, 18f, 59f, 20f, 49f, 19f, 0f, 0f };
            var io = new AmdRyzenSmuManager.SmuIoOps(
                GetCodeName: () => 23, // Phoenix / Hawk Point
                WithPciLock: (action, _) => action(),
                ReadRegister: _ => AmdRyzenSmuManager.SmuStatusOk,
                WriteRegister: (_, _) => true,
                SendRsmuCommand: (_, _) => new ulong[] { 1 },
                SleepMs: _ => { },
                BypassEnvironmentChecks: true,
                ReadPmTable: () =>
                {
                    pmReads++;
                    return currentPmTable;
                });

            Assert.Null(AmdRyzenSmuManager.StockBaseline);
            Assert.False(AmdRyzenSmuManager.HasAppliedCustomLimits);

            // 1) First custom SMU write captures stock PM table baseline (43/49/59W) BEFORE writing custom 54/54/65W.
            var custom1 = new AmdSmuLimits(54, 54, 65, 93);
            var res1 = AmdRyzenSmuManager.ApplyCore(PowerProfile.Performance, onBattery: false, custom1, "test:custom-1", io);
            Assert.True(res1.Ok);
            Assert.Equal(1, pmReads);
            Assert.True(AmdRyzenSmuManager.HasAppliedCustomLimits);
            Assert.Equal(new AmdSmuBaselineSnapshot(43, 49, 59, null), AmdRyzenSmuManager.StockBaseline);

            // 2) Subsequent custom writes and direct TryCaptureStockBaseline calls NEVER overwrite the stock baseline.
            currentPmTable = new float[] { 54f, 40f, 65f, 45f, 54f, 42f, 0f, 0f };
            var res2 = AmdRyzenSmuManager.ApplyCore(PowerProfile.Quiet, onBattery: false, new AmdSmuLimits(25, 30, 35, 80), "test:custom-2", io);
            Assert.True(res2.Ok);
            Assert.Equal(1, pmReads); // did not re-read PM table once baseline was captured
            Assert.False(AmdRyzenSmuManager.TryCaptureStockBaseline(25, 30, 35, 80));
            Assert.Equal(new AmdSmuBaselineSnapshot(43, 49, 59, null), AmdRyzenSmuManager.StockBaseline);

            // 3) Restoring baseline with marksCustomOverride=false clears HasAppliedCustomLimits on success.
            var restoreLimits = AmdRyzenSmuManager.GetRestoreBaselineLimits(PowerProfile.Balanced, onBattery: false);
            Assert.Equal(new AmdSmuLimits(43, 49, 59, 85), restoreLimits);

            var resRestore = AmdRyzenSmuManager.ApplyCore(
                PowerProfile.Balanced,
                onBattery: false,
                restoreLimits,
                "test:restore",
                io,
                marksCustomOverride: false);
            Assert.True(resRestore.Ok);
            Assert.False(AmdRyzenSmuManager.HasAppliedCustomLimits);
            Assert.Equal(new AmdSmuBaselineSnapshot(43, 49, 59, null), AmdRyzenSmuManager.StockBaseline);

            // 4) If HasAppliedCustomLimits is already true before any baseline capture, TryCaptureStockBaseline refuses.
            AmdRyzenSmuManager.ResetBaselineStateForTest();
            AmdRyzenSmuManager.SetHasAppliedCustomLimitsForTest(true);
            Assert.False(AmdRyzenSmuManager.TryCaptureStockBaseline(54, 54, 65));
            Assert.Null(AmdRyzenSmuManager.StockBaseline);
        }
        finally
        {
            AmdRyzenSmuManager.ResetBaselineStateForTest();
            AmdRyzenSmuManager.ResetVerificationCache();
        }
    }

    [Fact]
    public void ReapplyIfManagedCore_RestoresCapturedBaseline_WhenSwitchingToUncustomizedProfile_ThenSkipsSubsequent()
    {
        AmdRyzenSmuManager.ResetBaselineStateForTest();
        try
        {
            Assert.True(AmdRyzenSmuManager.TryCaptureStockBaseline(40.0, 47.0, 55.0, 88.0));

            bool customApplied = false;
            var customWrites = new System.Collections.Generic.List<(PowerProfile Profile, AmdSmuLimits Limits)>();
            var baselineRestores = new System.Collections.Generic.List<(PowerProfile Profile, AmdSmuLimits Limits)>();

            var customPerf = new AmdSmuLimits(54, 54, 65, 93);

            // 1) Switch to Performance (has saved custom limits) -> applies custom and marks customApplied = true.
            var perfRes = AmdRyzenSmuManager.ReapplyIfManagedCore(
                PowerProfile.Performance,
                onBattery: false,
                trigger: "mode-switch",
                loadCoOffset: () => 0,
                canRunHardware: () => false,
                applyCo: (o, _, _) => new AmdCoApplyResult(true, "OK", o),
                isManaged: () => true,
                hasSavedFor: (p, _) => p == PowerProfile.Performance,
                loadFor: (_, _) => customPerf,
                applyLimits: (p, _, lim, _, _) =>
                {
                    customWrites.Add((p, lim));
                    customApplied = true;
                    return new AmdSmuApplyResult(true, "OK", lim);
                },
                hasAppliedCustomLimits: () => customApplied,
                getRestoreBaseline: AmdRyzenSmuManager.GetRestoreBaselineLimits,
                isAntiCheatPaused: () => false,
                applyBaseline: (p, _, lim, _, _) =>
                {
                    baselineRestores.Add((p, lim));
                    customApplied = false;
                    return new AmdSmuApplyResult(true, "OK", lim);
                });
            Assert.True(perfRes.Ok);
            Assert.Single(customWrites);
            Assert.Empty(baselineRestores);
            Assert.True(customApplied);

            // 2) Switch to Balanced (NO saved custom limits) -> restores captured stock baseline (40/47/55W @ 88C) instead of skipping!
            var balRes = AmdRyzenSmuManager.ReapplyIfManagedCore(
                PowerProfile.Balanced,
                onBattery: false,
                trigger: "mode-switch",
                loadCoOffset: () => 0,
                canRunHardware: () => false,
                applyCo: (o, _, _) => new AmdCoApplyResult(true, "OK", o),
                isManaged: () => true,
                hasSavedFor: (p, _) => p == PowerProfile.Performance,
                loadFor: (_, _) => customPerf,
                applyLimits: (p, _, lim, _, _) =>
                {
                    customWrites.Add((p, lim));
                    return new AmdSmuApplyResult(true, "OK", lim);
                },
                hasAppliedCustomLimits: () => customApplied,
                getRestoreBaseline: AmdRyzenSmuManager.GetRestoreBaselineLimits,
                isAntiCheatPaused: () => false,
                applyBaseline: (p, _, lim, _, _) =>
                {
                    baselineRestores.Add((p, lim));
                    customApplied = false;
                    return new AmdSmuApplyResult(true, "OK", lim);
                });
            Assert.True(balRes.Ok);
            Assert.Single(baselineRestores);
            Assert.Equal((PowerProfile.Balanced, new AmdSmuLimits(40, 47, 55, 88)), baselineRestores[0]);
            Assert.False(customApplied);

            // 3) Next switch to Quiet (no saved custom limits, customApplied == false) -> skips cleanly with 0 writes!
            var quietRes = AmdRyzenSmuManager.ReapplyIfManagedCore(
                PowerProfile.Quiet,
                onBattery: false,
                trigger: "mode-switch",
                loadCoOffset: () => 0,
                canRunHardware: () => false,
                applyCo: (o, _, _) => new AmdCoApplyResult(true, "OK", o),
                isManaged: () => true,
                hasSavedFor: (p, _) => p == PowerProfile.Performance,
                loadFor: (_, _) => customPerf,
                applyLimits: (p, _, lim, _, _) =>
                {
                    customWrites.Add((p, lim));
                    return new AmdSmuApplyResult(true, "OK", lim);
                },
                hasAppliedCustomLimits: () => customApplied,
                getRestoreBaseline: AmdRyzenSmuManager.GetRestoreBaselineLimits,
                isAntiCheatPaused: () => false,
                applyBaseline: (p, _, lim, _, _) =>
                {
                    baselineRestores.Add((p, lim));
                    return new AmdSmuApplyResult(true, "OK", lim);
                });
            Assert.True(quietRes.Ok);
            Assert.Single(customWrites);
            Assert.Single(baselineRestores);
        }
        finally
        {
            AmdRyzenSmuManager.ResetBaselineStateForTest();
        }
    }

    [Fact]
    public void BaselineCaptureAndRestore_WhenAntiCheatPaused_SkipsCleanlyWithoutWritingOrResumingPawnIo()
    {
        AmdRyzenSmuManager.ResetBaselineStateForTest();
        PawnIo.SetAntiCheatPausedCache(true);
        try
        {
            Assert.True(PawnIo.IsAntiCheatPaused);

            // 1) ReadExtendedTelemetry skips PM table read cleanly while paused -> no baseline captured, stays paused.
            var ext = AmdCpuTelemetry.ReadExtendedTelemetry();
            Assert.Null(ext.StapmLimitW);
            Assert.Null(AmdRyzenSmuManager.StockBaseline);
            Assert.True(PawnIo.IsAntiCheatPaused);

            // 2) ReapplyIfManagedCore skips CO, custom writes, AND baseline restore while PawnIO is paused.
            AmdRyzenSmuManager.TryCaptureStockBaseline(42, 48, 56);
            AmdRyzenSmuManager.SetHasAppliedCustomLimitsForTest(true);
            int coCalls = 0, limitCalls = 0, restoreCalls = 0;

            var res = AmdRyzenSmuManager.ReapplyIfManagedCore(
                PowerProfile.Balanced,
                onBattery: false,
                trigger: "anti-cheat-test",
                loadCoOffset: () => -15,
                canRunHardware: () => true,
                applyCo: (o, _, _) => { coCalls++; return new AmdCoApplyResult(true, "OK", o); },
                isManaged: () => true,
                hasSavedFor: (_, _) => false,
                loadFor: (_, _) => new AmdSmuLimits(45, 50, 58, 90),
                applyLimits: (_, _, lim, _, _) => { limitCalls++; return new AmdSmuApplyResult(true, "OK", lim); },
                applyBaseline: (_, _, lim, _, _) => { restoreCalls++; return new AmdSmuApplyResult(true, "OK", lim); });

            Assert.False(res.Ok);
            Assert.Equal(0, coCalls);
            Assert.Equal(0, limitCalls);
            Assert.Equal(0, restoreCalls);
            Assert.True(PawnIo.IsAntiCheatPaused);
            Assert.True(AmdRyzenSmuManager.HasAppliedCustomLimits);

            // 3) Direct RestoreBaseline while paused returns Ok=false without throwing or resuming PawnIO.
            var directRestore = AmdRyzenSmuManager.RestoreBaseline(
                PowerProfile.Balanced,
                onBattery: false,
                new AmdSmuLimits(42, 48, 56, 85),
                "anti-cheat-direct");
            Assert.False(directRestore.Ok);
            Assert.True(PawnIo.IsAntiCheatPaused);
        }
        finally
        {
            PawnIo.SetAntiCheatPausedCache(null);
            AmdRyzenSmuManager.ResetBaselineStateForTest();
        }
    }

    [Fact]
    public void StockBaseline_CapturedDuringActivePollingSuppressionScope_WhileBackgroundPollingAndAntiCheatStayBlocked()
    {
        AmdRyzenSmuManager.ResetVerificationCache();
        AmdRyzenSmuManager.ResetBaselineStateForTest();
        PawnIo.ResetSmuPollingSuppressionForTest();
        PawnIo.SetAntiCheatPausedCache(false);
        try
        {
            AmdRyzenSmuManager.Mp1VerifiedForTest = true;

            // Verify gate truth table:
            // - Normal background polling (ignorePollingSuppression: false) is blocked under suppression.
            Assert.False(PawnIo.ShouldAllowRyzenPmTableRead(
                hasAmdCpu: true, isAntiCheatPaused: false, isInstalled: true,
                isSmuPollingSuppressed: true, ignorePollingSuppression: false));
            // - Pre-write baseline capture (ignorePollingSuppression: true) is allowed under suppression when not paused.
            Assert.True(PawnIo.ShouldAllowRyzenPmTableRead(
                hasAmdCpu: true, isAntiCheatPaused: false, isInstalled: true,
                isSmuPollingSuppressed: true, ignorePollingSuppression: true));
            // - Anti-Cheat pause ALWAYS blocks PM table reads even with ignorePollingSuppression: true.
            Assert.False(PawnIo.ShouldAllowRyzenPmTableRead(
                hasAmdCpu: true, isAntiCheatPaused: true, isInstalled: true,
                isSmuPollingSuppressed: true, ignorePollingSuppression: true));
            Assert.False(PawnIo.ShouldAllowRyzenPmTableRead(
                hasAmdCpu: true, isAntiCheatPaused: true, isInstalled: true,
                isSmuPollingSuppressed: false, ignorePollingSuppression: true));

            // Enter active SMU polling suppression scope (simulating ScheduleDeferredAmdSmu on startup / app:cs2).
            using (PawnIo.BeginSmuPollingSuppressionScope(System.TimeSpan.FromSeconds(2)))
            {
                Assert.True(PawnIo.IsSmuPollingSuppressed);

                // Background polling read (ignorePollingSuppression: false) returns null under suppression.
                Assert.Null(PawnIo.ReadRyzenPmTable(16, ignorePollingSuppression: false));

                // ApplyCore pre-write capture (with ignorePollingSuppression: true gate) succeeds under suppression
                // BEFORE writing custom limits!
                var events = new System.Collections.Generic.List<string>();
                float[] stockPm = { 44f, 15f, 60f, 18f, 50f, 17f, 0f, 0f };
                var io = new AmdRyzenSmuManager.SmuIoOps(
                    GetCodeName: () => 23,
                    WithPciLock: (action, _) => action(),
                    ReadRegister: _ => AmdRyzenSmuManager.SmuStatusOk,
                    WriteRegister: (addr, _) =>
                    {
                        if (addr == AmdRyzenSmuManager.Mp1AddrMsg)
                            events.Add("mp1-write");
                        return true;
                    },
                    SendRsmuCommand: (_, _) => new ulong[] { 1 },
                    SleepMs: _ => { },
                    BypassEnvironmentChecks: true,
                    ReadPmTable: () =>
                    {
                        bool allowed = PawnIo.ShouldAllowRyzenPmTableRead(
                            hasAmdCpu: true,
                            isAntiCheatPaused: PawnIo.IsAntiCheatPaused,
                            isInstalled: true,
                            isSmuPollingSuppressed: PawnIo.IsSmuPollingSuppressed,
                            ignorePollingSuppression: true);
                        events.Add($"pm-read:{allowed}");
                        return allowed ? stockPm : null;
                    });

                var res = AmdRyzenSmuManager.ApplyCore(
                    PowerProfile.Performance,
                    onBattery: false,
                    new AmdSmuLimits(54, 54, 65, 93),
                    "deferred:startup",
                    io);

                Assert.True(res.Ok);
                Assert.Equal(new AmdSmuBaselineSnapshot(44, 50, 60, null), AmdRyzenSmuManager.StockBaseline);
                Assert.True(AmdRyzenSmuManager.HasAppliedCustomLimits);
                Assert.True(events.Count >= 2);
                Assert.Equal("pm-read:True", events[0]);
                Assert.Equal("mp1-write", events[1]);
            }

            // Under Anti-Cheat pause, ReadRyzenPmTable(16, ignorePollingSuppression: true) MUST STILL return null and stay paused.
            PawnIo.SetAntiCheatPausedCache(true);
            Assert.Null(PawnIo.ReadRyzenPmTable(16, ignorePollingSuppression: true));
            Assert.True(PawnIo.IsAntiCheatPaused);
        }
        finally
        {
            PawnIo.SetAntiCheatPausedCache(null);
            PawnIo.ResetSmuPollingSuppressionForTest();
            AmdRyzenSmuManager.ResetBaselineStateForTest();
            AmdRyzenSmuManager.ResetVerificationCache();
        }
    }

    [Theory]
    [InlineData(0x004C0009u, 16, 95f, 95.0)]   // Hawk Point (ANV16-41)
    [InlineData(0x004C0006u, 16, 95f, 95.0)]   // Phoenix
    [InlineData(0x00400005u, 16, 92f, 92.0)]   // Cezanne
    [InlineData(0x00450005u, 16, 95f, 95.0)]   // Rembrandt
    [InlineData(0x00370005u, 16, 95f, 95.0)]   // Renoir
    [InlineData(0x005D0008u, 16, 90f, 90.0)]   // Strix Point
    [InlineData(0x00650005u, 16, 95f, 95.0)]   // Krackan Point
    [InlineData(0x00540208u, 10, 95f, 95.0)]   // Dragon Range / Raphael
    [InlineData(0x0064020Cu, 22, 93f, 93.0)]   // Strix Halo
    [InlineData(0x001E0101u, 22, 90f, 90.0)]   // Raven / Picasso
    public void ParsePmTableTempLimit_MapsVerifiedRyzenAdjVersions(
        uint tableVersion,
        int expectedIndex,
        float rawTempC,
        double expectedTempC)
    {
        var floats = new float[32];
        floats[expectedIndex] = rawTempC;

        Assert.Equal(expectedTempC, AmdCpuTelemetry.ParsePmTableTempLimit(floats, tableVersion));

        // Buffer shorter than expectedIndex + 1 returns null cleanly.
        Assert.Null(AmdCpuTelemetry.ParsePmTableTempLimit(floats.AsSpan(0, expectedIndex), tableVersion));
    }

    [Fact]
    public void ParsePmTableTempLimit_RejectsUnknownVersionNullAndOutOfRangeValues()
    {
        var floats = new float[32];
        floats[10] = 95f;
        floats[16] = 95f;
        floats[22] = 95f;

        Assert.Null(AmdCpuTelemetry.ParsePmTableTempLimit(floats, null));
        Assert.Null(AmdCpuTelemetry.ParsePmTableTempLimit(floats, 0xDEADBEEFu));

        foreach (float bad in new[] { 49f, 106f, 0f, -10f, float.NaN, float.PositiveInfinity })
        {
            floats[16] = bad;
            Assert.Null(AmdCpuTelemetry.ParsePmTableTempLimit(floats, 0x004C0009u));
        }
    }

    [Fact]
    public void StockBaseline_Anv1641HawkPoint65_45_65_95_PreservedWithoutClamping_AndPartialRestoreKeepsTracking()
    {
        AmdRyzenSmuManager.ResetVerificationCache();
        AmdRyzenSmuManager.ResetBaselineStateForTest();
        try
        {
            AmdRyzenSmuManager.Mp1VerifiedForTest = true;

            // Real Nitro V 16 ANV16-41 Hawk Point (0x004C0009) stock PM table: STAPM=65W, Fast=65W, Slow=45W, Temp=95C
            var stockPm = new float[32];
            stockPm[0] = 65f;  // STAPM (0x00)
            stockPm[2] = 65f;  // Fast  (0x08)
            stockPm[4] = 45f;  // Slow  (0x10) — intentionally lower than STAPM on stock OEM table!
            stockPm[16] = 95f; // Tctl Temp Limit (0x40)

            uint lastArg0 = 0;
            var writtenCmds = new System.Collections.Generic.List<(uint Cmd, uint Arg0)>();
            bool rejectFastAndTemp = false;

            var io = new AmdRyzenSmuManager.SmuIoOps(
                GetCodeName: () => 30, // Hawk Point
                WithPciLock: (action, _) => action(),
                ReadRegister: _ =>
                {
                    if (rejectFastAndTemp && writtenCmds.Count > 0 &&
                        writtenCmds[^1].Cmd is AmdRyzenSmuManager.Mp1CmdSetFastLimit or AmdRyzenSmuManager.Mp1CmdSetTctlTemp)
                    {
                        return 0xFEu; // rejected
                    }
                    return AmdRyzenSmuManager.SmuStatusOk;
                },
                WriteRegister: (addr, val) =>
                {
                    if (addr == AmdRyzenSmuManager.Mp1AddrArg0)
                        lastArg0 = val;
                    else if (addr == AmdRyzenSmuManager.Mp1AddrMsg)
                        writtenCmds.Add((val, lastArg0));
                    return true;
                },
                SendRsmuCommand: (_, _) => new ulong[] { 1 },
                SleepMs: _ => { },
                BypassEnvironmentChecks: true,
                ReadPmTable: () => stockPm,
                GetPmTableVersion: () => 0x004C0009u);

            // 1) Apply custom Quiet limits (25/30/35W @ 80C) -> captures true stock (65/45/65W @ 95C) without clamping!
            var quietRes = AmdRyzenSmuManager.ApplyCore(
                PowerProfile.Quiet,
                onBattery: false,
                new AmdSmuLimits(25, 30, 35, 80),
                "test:quiet",
                io,
                marksCustomOverride: true);

            Assert.True(quietRes.Ok);
            Assert.True(AmdRyzenSmuManager.HasAppliedCustomLimits);
            Assert.Equal(new AmdSmuBaselineSnapshot(65, 45, 65, 95), AmdRyzenSmuManager.StockBaseline);

            var restoreLimits = AmdRyzenSmuManager.GetRestoreBaselineLimits(PowerProfile.Balanced, onBattery: false);
            Assert.Equal(new AmdSmuLimits(65, 45, 65, 95), restoreLimits);

            // 2) Partial baseline restore (2/4 commands succeed) MUST keep HasAppliedCustomLimits == true!
            writtenCmds.Clear();
            rejectFastAndTemp = true;
            var partialRestore = AmdRyzenSmuManager.ApplyCore(
                PowerProfile.Balanced,
                onBattery: false,
                restoreLimits,
                "test:partial-restore",
                io,
                marksCustomOverride: false);

            Assert.True(partialRestore.Ok);
            Assert.True(partialRestore.PartialSuccess);
            Assert.Equal(2, partialRestore.AppliedCount);
            Assert.True(AmdRyzenSmuManager.HasAppliedCustomLimits);

            // 3) Full baseline restore (4/4 commands succeed) writes exact stock 65000/45000/65000/95 and clears tracking!
            writtenCmds.Clear();
            rejectFastAndTemp = false;
            var fullRestore = AmdRyzenSmuManager.ApplyCore(
                PowerProfile.Balanced,
                onBattery: false,
                restoreLimits,
                "test:full-restore",
                io,
                marksCustomOverride: false);

            Assert.True(fullRestore.Ok);
            Assert.False(fullRestore.PartialSuccess);
            Assert.Equal(4, fullRestore.AppliedCount);
            Assert.False(AmdRyzenSmuManager.HasAppliedCustomLimits);
            Assert.Equal(
                new (uint Cmd, uint Arg0)[]
                {
                    (AmdRyzenSmuManager.Mp1CmdSetStapmLimit, 65_000u),
                    (AmdRyzenSmuManager.Mp1CmdSetSlowLimit, 45_000u),
                    (AmdRyzenSmuManager.Mp1CmdSetFastLimit, 65_000u),
                    (AmdRyzenSmuManager.Mp1CmdSetTctlTemp, 95u)
                },
                writtenCmds);
        }
        finally
        {
            AmdRyzenSmuManager.ResetBaselineStateForTest();
            AmdRyzenSmuManager.ResetVerificationCache();
        }
    }
}
