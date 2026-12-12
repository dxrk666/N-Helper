using NHelper.Managers;
using Xunit;

namespace NHelper.Tests;

public class AmdCpuTelemetryTests
{
    [Fact]
    public void DecodeAmdTctl_NormalReading_ReturnsExactEighthDegreeRounded()
    {
        // 65.5 C = 524 * 0.125 => raw = 524 << 21
        uint raw = 524u << 21;
        var decoded = AmdCpuTelemetry.DecodeAmdTctl(raw);
        Assert.Equal(65.5, decoded);
    }

    [Fact]
    public void DecodeAmdTctl_RangeSelectBit19_Subtracts49C()
    {
        // (110.0 C raw - 49.0 C offset) = 61.0 C
        uint raw = (880u << 21) | (1u << 19);
        var decoded = AmdCpuTelemetry.DecodeAmdTctl(raw);
        Assert.Equal(61.0, decoded);
    }

    [Fact]
    public void DecodeAmdTctl_TjSelectBits17And16_Subtracts49C()
    {
        // (120.0 C raw - 49.0 C offset) = 71.0 C
        uint raw = (960u << 21) | (3u << 16);
        var decoded = AmdCpuTelemetry.DecodeAmdTctl(raw);
        Assert.Equal(71.0, decoded);
    }

    [Theory]
    [InlineData(0xFFFFFFFFu)] // bus clash (255.875 - 49 = 206.9 C > 150)
    [InlineData(0x00000000u)] // 0 C invalid
    [InlineData(100u << 21 | (1u << 19))] // 12.5 - 49 = negative
    public void DecodeAmdTctl_InvalidReadings_ReturnsNull(uint raw)
    {
        Assert.Null(AmdCpuTelemetry.DecodeAmdTctl(raw));
    }

    [Fact]
    public void ExtractRaplEnergyUnit_StandardAmdShift16_ReturnsExpectedJoules()
    {
        // AMD Zen standard ESU = 16 => 1 / 65536 J per LSB (15.258789 uJ)
        ulong msr = 16UL << 8;
        var unit = AmdCpuTelemetry.ExtractRaplEnergyUnit(msr);
        Assert.NotNull(unit);
        Assert.Equal(1.0 / 65536.0, unit!.Value, 10);
    }

    [Theory]
    [InlineData(0UL)]
    [InlineData(31UL << 8)]
    public void ExtractRaplEnergyUnit_OutOfRangeShift_ReturnsNull(ulong msr)
    {
        Assert.Null(AmdCpuTelemetry.ExtractRaplEnergyUnit(msr));
    }

    [Fact]
    public void ComputeRaplWatts_NormalAnd32BitWraparound_MatchesExactPower()
    {
        double unit = 1.0 / 65536.0;
        // 35 W over 2.0 s = 70 J = 70 * 65536 ticks = 4,587,520
        uint delta = 70u * 65536u;

        var normal = AmdCpuTelemetry.ComputeRaplWatts(1000u, 1000u + delta, unit, 2.0);
        Assert.Equal(35.0, normal);

        // Wraparound across uint.MaxValue
        uint prev = uint.MaxValue - 500_000u;
        uint curr = unchecked(prev + delta);
        var wrapped = AmdCpuTelemetry.ComputeRaplWatts(prev, curr, unit, 2.0);
        Assert.Equal(35.0, wrapped);
    }

    [Fact]
    public void ComputeRaplWatts_RejectsInvalidIntervalsOrSpikes()
    {
        double unit = 1.0 / 65536.0;
        Assert.Null(AmdCpuTelemetry.ComputeRaplWatts(0, 65536, unit, 0.01)); // dt too small
        Assert.Null(AmdCpuTelemetry.ComputeRaplWatts(0, 65536, unit, 45.0)); // dt too large
        Assert.Null(AmdCpuTelemetry.ComputeRaplWatts(0, 500u * 65536u, unit, 1.0)); // 500 W spike > 200 W cap
    }

    [Fact]
    public void ComputeEffectiveClockMhz_ValidRatioAndZeroMperfHandling()
    {
        // Base 3800 MHz, APERF/MPERF = 1.25 => 4750 MHz
        var clock = AmdCpuTelemetry.ComputeEffectiveClockMhz(1000, 2250, 5000, 6000, 3800);
        Assert.Equal(4750, clock);

        // Division by zero guarded
        Assert.Null(AmdCpuTelemetry.ComputeEffectiveClockMhz(1000, 2000, 5000, 5000, 3800));
        // Invalid base clock guarded
        Assert.Null(AmdCpuTelemetry.ComputeEffectiveClockMhz(1000, 2000, 5000, 6000, 200));
    }
}
