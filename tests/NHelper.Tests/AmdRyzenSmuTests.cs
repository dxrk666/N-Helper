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
}
