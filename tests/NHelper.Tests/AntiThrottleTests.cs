using NHelper.Helpers;
using Xunit;

namespace NHelper.Tests;

public class AntiThrottleTests
{
    [Theory]
    [InlineData(75.0, 83.0, 89.0, 0)]
    [InlineData(82.9, 83.0, 89.0, 0)]
    [InlineData(83.0, 83.0, 89.0, 65)]
    [InlineData(83.1, 83.0, 89.0, 66)]
    [InlineData(86.0, 83.0, 89.0, 82)]
    [InlineData(89.0, 83.0, 89.0, 100)]
    [InlineData(94.0, 83.0, 89.0, 100)]
    public void ComputeBoostPercent_ProtectiveLinearRampAcrossThresholdWindow(double temp, double start, double full, int expected)
    {
        Assert.Equal(expected, AntiThrottleController.ComputeBoostPercent(temp, start, full));
    }

    [Fact]
    public void Evaluate_BelowThresholds_DoesNotOverrideAuto()
    {
        var ctl = new AntiThrottleController();
        var d = ctl.Evaluate(cpuTempC: 78.5, gpuTempC: 74.0);
        Assert.False(d.ShouldOverrideAuto);
        Assert.False(d.SensorFault);
        Assert.False(d.HoldPrevious);
    }

    [Fact]
    public void Evaluate_RyzenApproachingThrottle_RampsCpuAndSupportGpu()
    {
        var ctl = new AntiThrottleController();
        // Ryzen limit 95 => ramp window 83..89 C; at 89 C => 100% CPU boost
        var d = ctl.Evaluate(cpuTempC: 89.0, gpuTempC: 0.0, cpuLimitC: 95, gpuLimitC: 87);
        Assert.True(d.ShouldOverrideAuto);
        Assert.Equal(100, d.CpuBoostPercent);
        Assert.True(d.GpuBoostPercent >= 50); // sleeping dGPU does not block cross-chassis cooling
    }

    [Fact]
    public void Evaluate_GpuHotWithCoolCpu_RampsGpuFan()
    {
        var ctl = new AntiThrottleController();
        // GPU limit 87 => ramp window 81..87 C; at 84 C => 82% protective GPU boost
        var d = ctl.Evaluate(cpuTempC: 70.0, gpuTempC: 84.0, cpuLimitC: 95, gpuLimitC: 87);
        Assert.True(d.ShouldOverrideAuto);
        Assert.Equal(82, d.GpuBoostPercent);
        Assert.True(d.CpuBoostPercent >= 45);
    }

    [Fact]
    public void Evaluate_ThreeConsecutiveMissingCpuTicks_HoldsThenTriggersSensorFaultFailsafe()
    {
        var ctl = new AntiThrottleController();
        var first = ctl.Evaluate(0, 50);
        Assert.False(first.SensorFault);
        Assert.True(first.HoldPrevious);

        var second = ctl.Evaluate(-5, 50);
        Assert.False(second.SensorFault);
        Assert.True(second.HoldPrevious);

        var third = ctl.Evaluate(200, 50);
        Assert.True(third.SensorFault);
        Assert.False(third.HoldPrevious);
        Assert.False(third.ShouldOverrideAuto);

        // Valid reading clears counter
        var valid = ctl.Evaluate(65, 50);
        Assert.False(valid.SensorFault);
        Assert.False(valid.HoldPrevious);

        var nextMissing = ctl.Evaluate(0, 50);
        Assert.False(nextMissing.SensorFault);
        Assert.True(nextMissing.HoldPrevious);
    }

    [Fact]
    public void Evaluate_ReleaseHysteresis_HoldsFloorUntilDroppedThreeDegreesBelowStart()
    {
        var ctl = new AntiThrottleController();

        // Cross start threshold (83 C for Ryzen 95 C limit) -> engages protective override.
        var engaged = ctl.Evaluate(cpuTempC: 83.5, gpuTempC: 60.0, cpuLimitC: 95, gpuLimitC: 87);
        Assert.True(engaged.ShouldOverrideAuto);
        Assert.True(engaged.CpuBoostPercent >= AntiThrottleController.MinOverridePercent);

        // Hovering just below 83 C (82.5 C, 80.1 C) must stay engaged at 65% floor to prevent Auto <-> 65% sawtooth.
        var holdWarm = ctl.Evaluate(cpuTempC: 82.5, gpuTempC: 60.0, cpuLimitC: 95, gpuLimitC: 87);
        Assert.True(holdWarm.ShouldOverrideAuto);
        Assert.Equal(AntiThrottleController.MinOverridePercent, holdWarm.CpuBoostPercent);

        var holdEdge = ctl.Evaluate(cpuTempC: 80.1, gpuTempC: 60.0, cpuLimitC: 95, gpuLimitC: 87);
        Assert.True(holdEdge.ShouldOverrideAuto);
        Assert.Equal(AntiThrottleController.MinOverridePercent, holdEdge.CpuBoostPercent);

        // Dropping 3 C below start (< 80 C CPU and < 78 C GPU) cleanly releases back to firmware Auto.
        var released = ctl.Evaluate(cpuTempC: 79.9, gpuTempC: 60.0, cpuLimitC: 95, gpuLimitC: 87);
        Assert.False(released.ShouldOverrideAuto);
        Assert.False(released.SensorFault);
    }

    [Fact]
    public void Evaluate_NanTemperatures_HandledSafelyWithoutBogusBoost()
    {
        Assert.Equal(0, AntiThrottleController.ComputeBoostPercent(double.NaN, 83.0, 89.0));
        Assert.Equal(0, AntiThrottleController.ComputeBoostPercent(double.PositiveInfinity, 83.0, 89.0));

        var ctl = new AntiThrottleController();
        var nanGpu = ctl.Evaluate(cpuTempC: 72.0, gpuTempC: double.NaN);
        Assert.False(nanGpu.ShouldOverrideAuto);
        Assert.False(nanGpu.SensorFault);
        Assert.False(nanGpu.HoldPrevious);

        // NaN CPU reads count as missing sensor ticks -> HoldPrevious on 1-2, SensorFault on 3.
        Assert.True(ctl.Evaluate(double.NaN, 50.0).HoldPrevious);
        Assert.True(ctl.Evaluate(double.NaN, 50.0).HoldPrevious);
        Assert.True(ctl.Evaluate(double.NaN, 50.0).SensorFault);
    }
}
