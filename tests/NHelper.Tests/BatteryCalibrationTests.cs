using System.Threading.Tasks;
using NHelper.Engine;
using NHelper.Managers;
using Xunit;

namespace NHelper.Tests;

public class BatteryCalibrationTests
{
    [Fact]
    public void ParseReturnCode_HandlesByteArray_UInt16_AndByte()
    {
        Assert.Equal(0, BatteryCalibrationManager.ParseReturnCode(new byte[] { 0, 0 }));
        Assert.Equal(5, BatteryCalibrationManager.ParseReturnCode(new byte[] { 5, 0 }));
        Assert.Equal(0, BatteryCalibrationManager.ParseReturnCode((ushort)0));
        Assert.Equal(2, BatteryCalibrationManager.ParseReturnCode((ushort)2));
        Assert.Equal(0, BatteryCalibrationManager.ParseReturnCode((byte)0));
        Assert.Equal(0, BatteryCalibrationManager.ParseReturnCode(null));
    }

    [Fact]
    public void ParseHealthControlStatus_DetectsSupportedIdle_FromAcerWmiLayout()
    {
        var state = BatteryCalibrationManager.ParseHealthControlStatus(
            rawReturn: new byte[] { 0, 0 },
            rawList: (byte)0x03, // bit 0 = 80% health limit, bit 1 = calibration
            rawStatus: new byte[] { 1, 0, 0, 0, 0 });

        Assert.True(state.Supported);
        Assert.False(state.IsRunning);
    }

    [Fact]
    public void ParseHealthControlStatus_DetectsActiveCalibration_AtSlot1()
    {
        var state = BatteryCalibrationManager.ParseHealthControlStatus(
            rawReturn: new byte[] { 0, 0 },
            rawList: (byte)0x03,
            rawStatus: new byte[] { 0, 1, 0, 0, 0 });

        Assert.True(state.Supported);
        Assert.True(state.IsRunning);
    }

    [Fact]
    public void ParseHealthControlStatus_ReportsUnsupported_WhenCalibrationBitAbsent()
    {
        var state = BatteryCalibrationManager.ParseHealthControlStatus(
            rawReturn: new byte[] { 0, 0 },
            rawList: (byte)0x01, // only 80% charge limit advertised
            rawStatus: new byte[] { 1, 0, 0, 0, 0 });

        Assert.False(state.Supported);
        Assert.False(state.IsRunning);
    }

    [Fact]
    public void ParseHealthControlStatus_ReportsUnsupported_OnNonZeroReturn()
    {
        var state = BatteryCalibrationManager.ParseHealthControlStatus(
            rawReturn: new byte[] { 1, 0 },
            rawList: (byte)0x03,
            rawStatus: new byte[] { 0, 1, 0, 0, 0 });

        Assert.False(state.Supported);
        Assert.False(state.IsRunning);
    }

    [Fact]
    public void ParseBatteryHealthStatus_ReadsLive80PercentLimitAndCalibrationIndependently()
    {
        var status = BatteryCalibrationManager.ParseBatteryHealthStatus(
            rawReturn: new byte[] { 0, 0 },
            rawList: (byte)0x03,
            rawStatus: new byte[] { 1, 0, 255, 0, 0 });

        Assert.True(status.Limit80Supported);
        Assert.True(status.Limit80Active);
        Assert.True(status.CalibrationSupported);
        Assert.False(status.CalibrationRunning);
    }

    [Fact]
    public void DescribeCalibrationProgress_ReportsChargingDischargingAndPausedStages()
    {
        var charging = BatteryCalibrationManager.DescribeCalibrationProgress(true, 88, true, true, false, 22.5);
        var discharging = BatteryCalibrationManager.DescribeCalibrationProgress(true, 54, true, false, true, 16.0);
        var paused = BatteryCalibrationManager.DescribeCalibrationProgress(true, 54, false, false, true, 16.0);

        Assert.Contains("88%", charging);
        Assert.Contains("54%", discharging);
        Assert.Contains("54%", paused);
        Assert.NotEqual(charging, discharging);
    }

    [Fact]
    public void ShouldCompleteSession_IgnoresFailedWmiProbesAndRequiresTwoConsecutiveStoppedReads()
    {
        var consecutive = 0;

        var failedProbe = new BatteryHealthStatus(false, false, false, false, "WMI error", ProbeSucceeded: false);
        var running = new BatteryHealthStatus(true, false, true, true, "Running", ProbeSucceeded: true);
        var stopped = new BatteryHealthStatus(true, false, true, false, "Ready", ProbeSucceeded: true);

        // Failed WMI probe must never increment or complete.
        Assert.False(BatteryCalibrationManager.ShouldCompleteSession(failedProbe, ref consecutive));
        Assert.Equal(0, consecutive);

        // First confirmed stopped read increments to 1 but does not complete yet.
        Assert.False(BatteryCalibrationManager.ShouldCompleteSession(stopped, ref consecutive));
        Assert.Equal(1, consecutive);

        // A failed WMI probe in between does not prematurely trigger completion.
        Assert.False(BatteryCalibrationManager.ShouldCompleteSession(failedProbe, ref consecutive));
        Assert.Equal(1, consecutive);

        // If EC reports running again, streak resets to 0.
        Assert.False(BatteryCalibrationManager.ShouldCompleteSession(running, ref consecutive));
        Assert.Equal(0, consecutive);

        // Two consecutive confirmed stopped reads complete the session.
        Assert.False(BatteryCalibrationManager.ShouldCompleteSession(stopped, ref consecutive));
        Assert.True(BatteryCalibrationManager.ShouldCompleteSession(stopped, ref consecutive));
    }

    [Fact]
    public async Task SecondaryProbe_BatteryLimit80Unsupported_ExposesFlagFalse()
    {
        using var engine = NHelperEngine.CreateUninitializedForTest();

        // Fail-closed from the very start before async secondary probe completes (no true window).
        Assert.False(engine.BatteryLimit80Supported);
        Assert.False(engine.CalibrationSupported);

        // Case 1: uFunctionList == 0 -> both BatteryLimit80Supported and CalibrationSupported stay false.
        var emptyMaskStatus = BatteryCalibrationManager.ParseBatteryHealthStatus(
            rawReturn: new byte[] { 0, 0 },
            rawList: (byte)0x00,
            rawStatus: new byte[] { 0, 0, 0, 0, 0 });
        await engine.ProbeSecondaryInitialHardwareStateForTestAsync(
            new NHelperEngine.SecondaryHardwareProbeDeps(
                GetBatteryHealthControlStatus: () => emptyMaskStatus));

        Assert.False(engine.BatteryLimit80Supported);
        Assert.False(engine.CalibrationSupported);

        // Case 2: uFunctionList == 0x03 -> both supported, then BatteryControl failure (null) resets both to false.
        var bothSupported = BatteryCalibrationManager.ParseBatteryHealthStatus(
            rawReturn: new byte[] { 0, 0 },
            rawList: (byte)0x03,
            rawStatus: new byte[] { 1, 0, 0, 0, 0 });
        await engine.ProbeSecondaryInitialHardwareStateForTestAsync(
            new NHelperEngine.SecondaryHardwareProbeDeps(
                GetBatteryHealthControlStatus: () => bothSupported));

        Assert.True(engine.BatteryLimit80Supported);
        Assert.True(engine.CalibrationSupported);

        await engine.ProbeSecondaryInitialHardwareStateForTestAsync(
            new NHelperEngine.SecondaryHardwareProbeDeps(
                GetBatteryHealthControlStatus: () => null));

        Assert.False(engine.BatteryLimit80Supported);
        Assert.False(engine.CalibrationSupported);

        // Case 3: uFunctionList == 0x01 (only 80% charge limit advertised, no calibration).
        var limitOnly = BatteryCalibrationManager.ParseBatteryHealthStatus(
            rawReturn: new byte[] { 0, 0 },
            rawList: (byte)0x01,
            rawStatus: new byte[] { 1, 0, 0, 0, 0 });
        await engine.ProbeSecondaryInitialHardwareStateForTestAsync(
            new NHelperEngine.SecondaryHardwareProbeDeps(
                GetBatteryHealthControlStatus: () => limitOnly));

        Assert.True(engine.BatteryLimit80Supported);
        Assert.False(engine.CalibrationSupported);
    }
}
