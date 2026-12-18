using NHelper.Enums;
using NHelper.Managers;
using Xunit;

namespace NHelper.Tests;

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
}
