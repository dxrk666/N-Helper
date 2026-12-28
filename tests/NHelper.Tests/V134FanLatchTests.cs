using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NHelper.Diagnostics;
using NHelper.Engine;
using NHelper.Enums;
using NHelper.Managers;
using NHelper.Managers.Acer;
using Xunit;

namespace NHelper.Tests;

[Collection("LoggerHygiene")]
public class V134FanLatchTests
{
    private const ulong Anv1641FanTopologyRaw = 0x22000000UL;
    private const ulong DualGpuFanTopologyRaw = 0x122000000UL;

    // =========================================================================
    // Case 1: FanTopology + SetGamingFanBehavior + SetGamingFanSpeed (ANV16-41)
    // =========================================================================

    [Fact]
    public void Case1_TryParseFanTopology_AndBuildFanBehaviorPayload_Anv1641DualGpuAndInvalidInputs()
    {
        // ANV16-41: CPU (0x02) + GPU1 (0x20) in bits 24..39 -> 0x22000000
        Assert.True(AcerWmiProtocol.TryParseFanTopology(Anv1641FanTopologyRaw, out var anv1641));
        Assert.True(anv1641.HasCpu);
        Assert.True(anv1641.HasGpu1);
        Assert.False(anv1641.HasGpu2);
        Assert.False(anv1641.HasSys1);
        Assert.False(anv1641.HasSys2);
        Assert.True(anv1641.HasAnyFan);
        Assert.Equal(0x09u, anv1641.BehaviorMask);

        Assert.Equal(0x410009UL, AcerWmiProtocol.BuildFanBehaviorPayload(FanBehaviorMode.Auto, anv1641.BehaviorMask));
        Assert.Equal(0x820009UL, AcerWmiProtocol.BuildFanBehaviorPayload(FanBehaviorMode.Max, anv1641.BehaviorMask));
        Assert.Equal(0xC30009UL, AcerWmiProtocol.BuildFanBehaviorPayload(FanBehaviorMode.Custom, anv1641.BehaviorMask));

        // Dual-GPU: CPU (0x02) + GPU1 (0x20) + GPU2 (0x100) -> mask 0x19
        Assert.True(AcerWmiProtocol.TryParseFanTopology(DualGpuFanTopologyRaw, out var dualGpu));
        Assert.True(dualGpu.HasCpu);
        Assert.True(dualGpu.HasGpu1);
        Assert.True(dualGpu.HasGpu2);
        Assert.False(dualGpu.HasSys1);
        Assert.False(dualGpu.HasSys2);
        Assert.Equal(0x19u, dualGpu.BehaviorMask);

        Assert.Equal(0x1410019UL, AcerWmiProtocol.BuildFanBehaviorPayload(FanBehaviorMode.Auto, dualGpu.BehaviorMask));
        Assert.Equal(0x2820019UL, AcerWmiProtocol.BuildFanBehaviorPayload(FanBehaviorMode.Max, dualGpu.BehaviorMask));
        Assert.Equal(0x3C30019UL, AcerWmiProtocol.BuildFanBehaviorPayload(FanBehaviorMode.Custom, dualGpu.BehaviorMask));

        // Rejected inputs: null, non-zero status byte, zero fan bitmap
        Assert.False(AcerWmiProtocol.TryParseFanTopology(null, out _));
        Assert.False(AcerWmiProtocol.TryParseFanTopology(0x22000001UL, out _));
        Assert.False(AcerWmiProtocol.TryParseFanTopology(0x00000000UL, out _));
    }

    [Fact]
    public async Task FanTopology_SysFansReported_ExcludedFromBehaviorControlMask()
    {
        // CPU (0x02) | SYS1 (0x08) | GPU1 (0x20) | SYS2 (0x80) = 0xAA in bits 24..39
        const ulong sysAndCpuGpuRaw = 0xAA000000UL;
        Assert.True(AcerWmiProtocol.TryParseFanTopology(sysAndCpuGpuRaw, out var topo));

        // Informational SYS1/SYS2 flags remain parsed on AcerFanTopology
        Assert.True(topo.HasCpu);
        Assert.True(topo.HasGpu1);
        Assert.False(topo.HasGpu2);
        Assert.True(topo.HasSys1);
        Assert.True(topo.HasSys2);
        Assert.True(topo.HasAnyFan);
        Assert.True(topo.HasControllableFan);

        // Behavior control mask excludes SYS1 (0x02) and SYS2 (0x04), keeping only CPU | GPU1 = 0x09
        Assert.Equal(0x09u, topo.ControlMask);
        Assert.Equal(0x09u, topo.BehaviorMask);
        Assert.Equal(0x410009UL, AcerWmiProtocol.BuildFanBehaviorPayload(FanBehaviorMode.Auto, topo.BehaviorMask));
        Assert.Equal(0x410009UL, AcerWmiProtocol.BuildFanBehaviorPayload(FanBehaviorMode.Auto, AcerWmiProtocol.FanMaskAllKnown & ~AcerWmiProtocol.FanMaskGpu2));

        // TryInterpretAutoReadback ignores zero or arbitrary SYS1/SYS2 bits (bits 10..13)
        Assert.Equal(true, AcerFanTelemetryService.TryInterpretAutoReadback(0x4100UL, topo.BehaviorMask)); // SYS1=0, SYS2=0
        Assert.Equal(true, AcerFanTelemetryService.TryInterpretAutoReadback(0x4500UL, topo.BehaviorMask)); // SYS1=1, SYS2=0
        Assert.Equal(true, AcerFanTelemetryService.TryInterpretAutoReadback(0x5500UL, topo.BehaviorMask)); // SYS1=1, SYS2=1
        Assert.Equal(true, AcerFanTelemetryService.TryInterpretAutoReadback(0x7D00UL, topo.BehaviorMask)); // SYS1=3, SYS2=3
        Assert.Equal(true, AcerFanTelemetryService.TryInterpretAutoReadback(0x7D00UL, AcerWmiProtocol.FanBehaviorQueryAll));
        Assert.Equal(false, AcerFanTelemetryService.TryInterpretAutoReadback(0xC500UL, topo.BehaviorMask)); // GPU1=3 mismatch still caught

        // End-to-end SetFansAsync(Auto) writes 0x410009, queries 0x09, and accepts arbitrary SYS bits on readback without retrying
        var transport = new FakeWmiTransport();
        transport.SensorValues[AcerWmiProtocol.FanTopologyQuery] = sysAndCpuGpuRaw;
        transport.ClassMethods[AcerWmiProtocol.GamingClass] =
        [
            AcerWmiProtocol.SetGamingFanBehavior,
            AcerWmiProtocol.GetGamingFanBehavior
        ];
        transport.GamingMethodReads[(AcerWmiProtocol.GetGamingFanBehavior, 0x09u)] = 0x7D00UL;

        var service = new AcerFanTelemetryService(transport, delayAsync: (_, _) => Task.CompletedTask);
        Assert.True(await service.SetFansAsync(FanProfile.Auto));

        Assert.Equal(
            new[] { (AcerWmiProtocol.SetGamingFanBehavior, 0x410009UL) },
            transport.GamingInvocations);
        Assert.Equal(
            new[] { (AcerWmiProtocol.GetGamingFanBehavior, 0x09u, false) },
            transport.GamingMethodReadCalls);
    }

    [Fact]
    public async Task Case1_Anv1641Topology_Writes09BehaviorPayloads_AndWritesSpeedsOnlyToCpuAndGpuBWith30msSettleOutsideGate()
    {
        var transport = new FakeWmiTransport();
        transport.SensorValues[AcerWmiProtocol.FanTopologyQuery] = Anv1641FanTopologyRaw;
        transport.ClassMethods[AcerWmiProtocol.GamingClass] =
        [
            AcerWmiProtocol.SetGamingFanBehavior,
            AcerWmiProtocol.GetGamingFanBehavior,
            AcerWmiProtocol.SetGamingFanSpeed
        ];
        transport.GamingMethodReads[(AcerWmiProtocol.GetGamingFanBehavior, AcerWmiProtocol.FanBehaviorQueryCpuGpu)] = 0x4100UL;

        var events = new List<string>();
        transport.RawGamingTryInvoker = (method, input) =>
        {
            Assert.True(transport.IsInsideExecuteLocked);
            events.Add($"write:{method}:0x{input:X}");
            return (true, 0x0000UL);
        };

        var service = new AcerFanTelemetryService(
            transport,
            delayAsync: (ms, _) =>
            {
                Assert.False(transport.IsInsideExecuteLocked);
                events.Add($"delay:{ms}");
                return Task.CompletedTask;
            });

        // Auto: writes 0x410009, queries 0x09, single write confirmed
        Assert.True(await service.SetFansAsync(FanProfile.Auto));
        Assert.Equal(
            new[]
            {
                $"write:{AcerWmiProtocol.SetGamingFanBehavior}:0x410009",
                $"delay:{AcerFanTelemetryService.AutoReadbackSettleMs}"
            },
            events);
        Assert.Equal(
            new[] { (AcerWmiProtocol.GetGamingFanBehavior, AcerWmiProtocol.FanBehaviorQueryCpuGpu, false) },
            transport.GamingMethodReadCalls);

        // Max: writes 0x820009
        events.Clear();
        Assert.True(await service.SetFansAsync(FanProfile.Max));
        Assert.Equal(
            new[] { $"write:{AcerWmiProtocol.SetGamingFanBehavior}:0x820009" },
            events);

        // Custom(60, 75): writes 0xC30009 then ONLY CpuFanDevice (1) and GpuFanDeviceB (4) — NEVER GpuFanDeviceA (2)
        events.Clear();
        Assert.True(await service.SetCustomFansAsync(60, 75));
        Assert.Equal(
            new[]
            {
                $"write:{AcerWmiProtocol.SetGamingFanBehavior}:0xC30009",
                $"delay:{AcerFanTelemetryService.WmiWriteSettleMs}",
                $"write:{AcerWmiProtocol.SetGamingFanSpeed}:0x3C01",
                $"delay:{AcerFanTelemetryService.WmiWriteSettleMs}",
                $"write:{AcerWmiProtocol.SetGamingFanSpeed}:0x4B04"
            },
            events);
        Assert.DoesNotContain(
            transport.GamingInvocations,
            inv => inv.Method == AcerWmiProtocol.SetGamingFanSpeed && (inv.Input & AcerWmiProtocol.ByteMask) == AcerWmiProtocol.GpuFanDeviceA);
    }

    [Fact]
    public async Task Case1_DualGpuTopology_WritesSpeedToCpuGpuBAndGpu2_NeverGpuA()
    {
        var transport = new FakeWmiTransport();
        transport.SensorValues[AcerWmiProtocol.FanTopologyQuery] = DualGpuFanTopologyRaw;

        var service = new AcerFanTelemetryService(transport, delayAsync: (_, _) => Task.CompletedTask);

        Assert.True(await service.SetCustomFansAsync(60, 75));
        Assert.Equal(
            new[]
            {
                (AcerWmiProtocol.SetGamingFanBehavior, 0x3C30019UL),
                (AcerWmiProtocol.SetGamingFanSpeed, 0x3C01UL),
                (AcerWmiProtocol.SetGamingFanSpeed, 0x4B04UL),
                (AcerWmiProtocol.SetGamingFanSpeed, 0x4B05UL)
            },
            transport.GamingInvocations);
    }

    [Fact]
    public async Task Case1_SetGamingFanSpeed_NonZeroStatusByte_ReturnsFalseAndLogsWarn()
    {
        using var log = new IsolatedLogScope();
        var transport = new FakeWmiTransport();
        transport.SensorValues[AcerWmiProtocol.FanTopologyQuery] = Anv1641FanTopologyRaw;
        transport.RawGamingTryInvoker = (method, _) =>
            method == AcerWmiProtocol.SetGamingFanSpeed ? (true, 0x0001UL) : (true, 0x0000UL);

        var service = new AcerFanTelemetryService(transport, delayAsync: (_, _) => Task.CompletedTask);

        Assert.False(await service.SetCustomFansAsync(60, 75));

        var warnLines = log.ReadAllLines()
            .Where(l => l.Contains("[WARN]", StringComparison.Ordinal) &&
                        l.Contains("SetGamingFanSpeed", StringComparison.Ordinal))
            .ToArray();
        Assert.Equal(2, warnLines.Length);
        Assert.All(warnLines, line => Assert.Contains("gmOutput=0x1", line, StringComparison.Ordinal));
    }

    // =========================================================================
    // Case 2: Fallback compatibility, GPU1 (0x08) readback, cpuMode==1 && gpuMode==1
    // =========================================================================

    [Fact]
    public async Task Case2_Primary0x410009Rejected_FallsBackToLegacy0x41000FAndSucceeds()
    {
        var transport = new FakeWmiTransport();
        transport.SensorValues[AcerWmiProtocol.FanTopologyQuery] = Anv1641FanTopologyRaw;
        transport.ClassMethods[AcerWmiProtocol.GamingClass] =
        [
            AcerWmiProtocol.SetGamingFanBehavior,
            AcerWmiProtocol.GetGamingFanBehavior
        ];
        transport.RawGamingTryInvoker = (_, input) =>
            input == 0x410009UL ? (true, 0x0001UL) : (true, 0x0000UL);
        transport.GamingMethodReads[(AcerWmiProtocol.GetGamingFanBehavior, AcerWmiProtocol.FanBehaviorQueryCpuGpu)] = 0x4100UL;

        var service = new AcerFanTelemetryService(transport, delayAsync: (_, _) => Task.CompletedTask);

        Assert.True(await service.SetFansAsync(FanProfile.Auto));
        Assert.Equal(
            new[]
            {
                (AcerWmiProtocol.SetGamingFanBehavior, 0x410009UL),
                (AcerWmiProtocol.SetGamingFanBehavior, AcerWmiProtocol.FanBehaviorAuto)
            },
            transport.GamingInvocations);
    }

    [Fact]
    public async Task Case2_Primary0x410009Rejected_Legacy0x41000FSucceedsRepeatedly_LogsRejectionAndFallbackOnce()
    {
        using var log = new IsolatedLogScope();
        var transport = new FakeWmiTransport();
        transport.SensorValues[AcerWmiProtocol.FanTopologyQuery] = Anv1641FanTopologyRaw;
        transport.ClassMethods[AcerWmiProtocol.GamingClass] =
        [
            AcerWmiProtocol.SetGamingFanBehavior,
            AcerWmiProtocol.GetGamingFanBehavior
        ];
        transport.RawGamingTryInvoker = (_, input) =>
            input == 0x410009UL ? (true, 0x0001UL) : (true, 0x0000UL);
        transport.GamingMethodReads[(AcerWmiProtocol.GetGamingFanBehavior, AcerWmiProtocol.FanBehaviorQueryCpuGpu)] = 0x4100UL;

        var service = new AcerFanTelemetryService(transport, delayAsync: (_, _) => Task.CompletedTask);

        for (int i = 0; i < 3; i++)
            Assert.True(await service.SetFansAsync(FanProfile.Auto));

        Assert.Equal(6, transport.GamingInvocations.Count);

        var lines = log.ReadAllLines();
        Assert.Equal(1, lines.Count(l =>
            l.Contains("[WARN]", StringComparison.Ordinal) &&
            l.Contains("WMI: SetGamingFanBehavior(0x410009) rejected", StringComparison.Ordinal)));
        Assert.Equal(1, lines.Count(l =>
            l.Contains("[INFO]", StringComparison.Ordinal) &&
            l.Contains("WMI: SetGamingFanBehavior(0x410009) rejected; falling back to legacy payload 0x41000F.", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Case2_AcerFanTelemetryService_InvokeFanSpeed_DeduplicatesFailuresPerDeviceAndResetsOnRecovery()
    {
        using var log = new IsolatedLogScope();
        var transport = new FakeWmiTransport();
        transport.SensorValues[AcerWmiProtocol.FanTopologyQuery] = Anv1641FanTopologyRaw;

        var speedResult = (Invoked: true, Output: (ulong?)0x0001UL);
        transport.RawGamingTryInvoker = (method, _) =>
            method == AcerWmiProtocol.SetGamingFanSpeed ? speedResult : (true, 0x0000UL);

        var service = new AcerFanTelemetryService(transport, delayAsync: (_, _) => Task.CompletedTask);

        static bool IsFanSpeedWarn(string line) =>
            line.Contains("[WARN]", StringComparison.Ordinal) &&
            (line.Contains("SetGamingFanSpeed(", StringComparison.Ordinal) ||
             line.Contains("failed to set fan speed for device", StringComparison.Ordinal));

        // 3 consecutive firmware-rejected calls -> 2 WARN lines total (1 for device 1, 1 for device 4).
        for (int i = 0; i < 3; i++)
            Assert.False(await service.SetCustomFansAsync(60, 75));

        var phase1Warns = log.ReadAllLines().Where(IsFanSpeedWarn).ToArray();
        Assert.Equal(2, phase1Warns.Length);
        Assert.Single(phase1Warns, l => l.Contains($"device={AcerWmiProtocol.CpuFanDevice}", StringComparison.Ordinal));
        Assert.Single(phase1Warns, l => l.Contains($"device={AcerWmiProtocol.GpuFanDeviceB}", StringComparison.Ordinal));

        // Recovery clears per-device failure dedup state.
        speedResult = (true, 0x0000UL);
        Assert.True(await service.SetCustomFansAsync(60, 75));

        // Subsequent transport failure logs 2 fresh WARN lines (total 4).
        speedResult = (false, null);
        Assert.False(await service.SetCustomFansAsync(60, 75));
        var phase2Warns = log.ReadAllLines().Where(IsFanSpeedWarn).ToArray();
        Assert.Equal(4, phase2Warns.Length);
        Assert.Equal(2, phase2Warns.Count(l => l.Contains($"device {AcerWmiProtocol.CpuFanDevice} ", StringComparison.Ordinal) ||
                                               l.Contains($"device={AcerWmiProtocol.CpuFanDevice}", StringComparison.Ordinal)));
        Assert.Equal(2, phase2Warns.Count(l => l.Contains($"device {AcerWmiProtocol.GpuFanDeviceB} ", StringComparison.Ordinal) ||
                                               l.Contains($"device={AcerWmiProtocol.GpuFanDeviceB}", StringComparison.Ordinal)));

        // Repeated transport failure adds 0 new WARN lines.
        Assert.False(await service.SetCustomFansAsync(60, 75));
        Assert.Equal(4, log.ReadAllLines().Count(IsFanSpeedWarn));
    }

    [Theory]
    [InlineData(0x0001UL)]
    [InlineData(0x0000UL)]
    public async Task Case2_CombinedQueriesFail_Gpu1ReadbackDetectsCustomLatchAndRecoversOnRetry(ulong combinedFailOutput)
    {
        var transport = new FakeWmiTransport();
        transport.SensorValues[AcerWmiProtocol.FanTopologyQuery] = Anv1641FanTopologyRaw;
        transport.ClassMethods[AcerWmiProtocol.GamingClass] =
        [
            AcerWmiProtocol.SetGamingFanBehavior,
            AcerWmiProtocol.GetGamingFanBehavior
        ];

        int gpu1Reads = 0;
        transport.GamingMethodReader = (_, input, _) => input switch
        {
            AcerWmiProtocol.FanBehaviorQueryCpuGpu => combinedFailOutput,
            AcerWmiProtocol.FanBehaviorQueryAll => combinedFailOutput,
            AcerWmiProtocol.FanBehaviorQueryCpu => 0x0100UL,
            AcerWmiProtocol.FanBehaviorQueryGpu1 => Interlocked.Increment(ref gpu1Reads) == 1 ? 0xC000UL : 0x4000UL,
            _ => null
        };

        var service = new AcerFanTelemetryService(transport, delayAsync: (_, _) => Task.CompletedTask);

        Assert.True(await service.SetFansAsync(FanProfile.Auto));
        Assert.Equal(2, gpu1Reads);
        Assert.Equal(
            new[]
            {
                (AcerWmiProtocol.SetGamingFanBehavior, 0x410009UL),
                (AcerWmiProtocol.SetGamingFanBehavior, 0x410009UL)
            },
            transport.GamingInvocations);
    }

    [Fact]
    public async Task Case2_PersistentMismatchOn0x410009_TriggersAlternate0x41000FAndRecovers()
    {
        var transport = new FakeWmiTransport();
        transport.SensorValues[AcerWmiProtocol.FanTopologyQuery] = Anv1641FanTopologyRaw;
        transport.ClassMethods[AcerWmiProtocol.GamingClass] =
        [
            AcerWmiProtocol.SetGamingFanBehavior,
            AcerWmiProtocol.GetGamingFanBehavior
        ];

        int readCount = 0;
        transport.GamingMethodReader = (_, input, _) =>
        {
            Assert.Equal(AcerWmiProtocol.FanBehaviorQueryCpuGpu, input);
            // Read 1 (after initial 0x410009) & Read 2 (after retry 0x410009) -> Custom/Auto mismatch;
            // Read 3 (after alternate 0x41000F) -> confirmed Auto.
            return Interlocked.Increment(ref readCount) <= 2 ? 0xC100UL : 0x4100UL;
        };

        var service = new AcerFanTelemetryService(transport, delayAsync: (_, _) => Task.CompletedTask);

        Assert.True(await service.SetFansAsync(FanProfile.Auto));
        Assert.Equal(3, readCount);
        Assert.Equal(
            new[]
            {
                (AcerWmiProtocol.SetGamingFanBehavior, 0x410009UL),
                (AcerWmiProtocol.SetGamingFanBehavior, 0x410009UL),
                (AcerWmiProtocol.SetGamingFanBehavior, 0x41000FUL)
            },
            transport.GamingInvocations);
    }

    [Theory]
    // Combined masks (0x09 and 0x0F) require BOTH cpuMode == 1 && gpuMode == 1
    [InlineData(0x4100UL, AcerWmiProtocol.FanBehaviorQueryCpuGpu, true)]
    [InlineData(0x0100UL, AcerWmiProtocol.FanBehaviorQueryCpuGpu, null)]
    [InlineData(0x4000UL, AcerWmiProtocol.FanBehaviorQueryCpuGpu, null)]
    [InlineData(0xC100UL, AcerWmiProtocol.FanBehaviorQueryCpuGpu, false)]
    [InlineData(0x8100UL, AcerWmiProtocol.FanBehaviorQueryCpuGpu, false)]
    [InlineData(0xC500UL, AcerWmiProtocol.FanBehaviorQueryCpuGpu, false)]
    [InlineData(0x4100UL, AcerWmiProtocol.FanBehaviorQueryAll, true)]
    [InlineData(0x0100UL, AcerWmiProtocol.FanBehaviorQueryAll, null)]
    [InlineData(0x4000UL, AcerWmiProtocol.FanBehaviorQueryAll, null)]
    [InlineData(0xC100UL, AcerWmiProtocol.FanBehaviorQueryAll, false)]
    [InlineData(0x8100UL, AcerWmiProtocol.FanBehaviorQueryAll, false)]
    [InlineData(0xC500UL, AcerWmiProtocol.FanBehaviorQueryAll, false)]
    // Single-fan CPU (0x01) and GPU1 (0x08)
    [InlineData(0x0100UL, AcerWmiProtocol.FanBehaviorQueryCpu, true)]
    [InlineData(0x0300UL, AcerWmiProtocol.FanBehaviorQueryCpu, false)]
    [InlineData(0x4000UL, AcerWmiProtocol.FanBehaviorQueryGpu1, true)]
    [InlineData(0xC000UL, AcerWmiProtocol.FanBehaviorQueryGpu1, false)]
    public void Case2_TryInterpretAutoReadback_WithQueryMask_ClassifiesCombinedAndSingleFanMasks(
        ulong raw,
        uint queryMask,
        bool? expected)
    {
        Assert.Equal(expected, AcerFanTelemetryService.TryInterpretAutoReadback(raw, queryMask));
    }

    // =========================================================================
    // Case 3: AcerPowerModeService.SetPowerModeViaWmi status, WARN log, 30ms settle
    // =========================================================================

    [Fact]
    public void Case3_SetPowerModeViaWmi_Success_Invokes30msSettle()
    {
        var transport = new FakeWmiTransport();
        transport.RawGamingTryInvoker = (_, _) => (true, 0x0000UL);
        var sleeps = new List<int>();
        var service = CreatePowerModeService(transport, sleeps);

        Assert.True(service.SetPowerModeViaWmi(PowerProfile.Quiet, AcerModelProfile.Unknown));
        Assert.Equal(
            new[] { (AcerWmiProtocol.SetGamingMiscSetting, 0x000BUL) },
            transport.GamingInvocations);
        Assert.Equal(new[] { AcerPowerModeService.WmiWriteSettleMs }, sleeps);
    }

    [Fact]
    public void Case3_SetPowerModeViaWmi_RequiresBalancedModeReset_WritesBalancedThenQuietWithTwo30msSettles()
    {
        var transport = new FakeWmiTransport();
        transport.RawGamingTryInvoker = (_, _) => (true, 0x0000UL);
        var sleeps = new List<int>();
        var service = CreatePowerModeService(transport, sleeps);
        var model = new AcerModelProfile("ResetModel", RequiresBalancedModeReset: true);

        Assert.True(service.SetPowerModeViaWmi(PowerProfile.Quiet, model));
        Assert.Equal(
            new[]
            {
                (AcerWmiProtocol.SetGamingMiscSetting, 0x010BUL),
                (AcerWmiProtocol.SetGamingMiscSetting, 0x000BUL)
            },
            transport.GamingInvocations);
        Assert.Equal(
            new[] { AcerPowerModeService.WmiWriteSettleMs, AcerPowerModeService.WmiWriteSettleMs },
            sleeps);
    }

    [Theory]
    [InlineData(0x0001UL, "0x1")]
    [InlineData(0x00E1UL, "0xE1")]
    public void Case3_SetPowerModeViaWmi_FirmwareRejection_ReturnsFalseLogsWarnSkipsSettleAndAbortsReset(
        ulong rejectedOutput,
        string expectedHexFragment)
    {
        using var log = new IsolatedLogScope();
        var transport = new FakeWmiTransport
        {
            RawGamingTryInvoker = (_, _) => (true, rejectedOutput)
        };
        var sleeps = new List<int>();
        var service = CreatePowerModeService(transport, sleeps);
        var model = new AcerModelProfile("ResetModel", RequiresBalancedModeReset: true);

        // When Balanced reset write fails, returns false, skips settleSleep, and aborts before writing Quiet.
        Assert.False(service.SetPowerModeViaWmi(PowerProfile.Quiet, model));
        Assert.Empty(sleeps);
        var singleWrite = Assert.Single(transport.GamingInvocations);
        Assert.Equal((AcerWmiProtocol.SetGamingMiscSetting, 0x010BUL), singleWrite);

        var warnLines = log.ReadAllLines()
            .Where(l => l.Contains("[WARN]", StringComparison.Ordinal) &&
                        l.Contains(AcerWmiProtocol.SetGamingMiscSetting, StringComparison.Ordinal))
            .ToArray();
        Assert.Single(warnLines);
        Assert.Contains(expectedHexFragment, warnLines[0], StringComparison.Ordinal);
    }

    // =========================================================================
    // Case 4: NHelperEngine self-heal when SetFansHardwareAsync(Auto) fails
    // =========================================================================

    [Fact]
    public async Task Case4a_AntiThrottleReleaseAutoWriteFailure_SelfHealsOnNextTelemetryTick()
    {
        using var log = new IsolatedLogScope();
        long nowMs = 100_000;
        bool autoWriteSucceeds = true;
        var fanCalls = new List<FanProfile>();

        using var engine = CreateTestEngine(
            () => nowMs,
            setFans: fan =>
            {
                fanCalls.Add(fan);
                return Task.FromResult(fan == FanProfile.Auto ? autoWriteSucceeds : true);
            });

        await engine.SetPowerAndFanModeAsync(PowerProfile.Balanced, AppFanMode.Auto, showOsd: false, trigger: "setup");
        nowMs += NHelperEngine.AntiThrottleModeSwitchGraceMs;
        engine.SetAntiThrottle(true, 90);

        // Engage Anti-Throttle via 3 consecutive hot ticks.
        var hot = engine.Telemetry with { CpuTempC = 92, GpuTempC = 50, GpuSleepingD3 = true };
        for (int i = 0; i < 3; i++)
            await engine.HandleTelemetrySnapshotForTestAsync(hot);
        Assert.True(engine.IsAntiThrottleOverridingAuto);
        Assert.False(engine.IsPendingAutoFanReassert);

        // Cool below release threshold after 50 s minimum hold while Auto write fails -> flags stay latched.
        nowMs += NHelper.Helpers.AntiThrottleController.MinHoldDurationMs;
        autoWriteSucceeds = false;
        fanCalls.Clear();
        var cool = engine.Telemetry with { CpuTempC = 60, GpuTempC = 45, GpuSleepingD3 = true };
        await engine.HandleTelemetrySnapshotForTestAsync(cool);

        Assert.Equal(new[] { FanProfile.Auto }, fanCalls);
        Assert.True(engine.IsAntiThrottleOverridingAuto);
        Assert.True(engine.IsPendingAutoFanReassert);

        // Flip Auto write to succeed -> next telemetry tick retries Auto and clears both flags.
        autoWriteSucceeds = true;
        fanCalls.Clear();
        await engine.HandleTelemetrySnapshotForTestAsync(cool);

        Assert.Equal(new[] { FanProfile.Auto }, fanCalls);
        Assert.False(engine.IsAntiThrottleOverridingAuto);
        Assert.False(engine.IsPendingAutoFanReassert);

        // Subsequent cool tick must not send redundant Auto writes.
        fanCalls.Clear();
        await engine.HandleTelemetrySnapshotForTestAsync(cool);
        Assert.Empty(fanCalls);

        var releaseLine = Assert.Single(log.ReadFanLines(), l => l.Contains("trigger=anti-throttle:release", StringComparison.Ordinal) && l.Contains("[INFO]", StringComparison.Ordinal));
        Assert.Contains("antiThrottle=False", releaseLine, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Case4b_QuietLockedMode_FromAntiThrottleAndFromCustom_SelfHealsOnNextTelemetryTick()
    {
        // Part 1: Switch to Quiet from active Anti-Throttle override while Auto write fails
        long nowMs = 100_000;
        bool autoWriteSucceeds = true;
        var fanCalls = new List<FanProfile>();

        using (var engine = CreateTestEngine(
            () => nowMs,
            setFans: fan =>
            {
                fanCalls.Add(fan);
                return Task.FromResult(fan == FanProfile.Auto ? autoWriteSucceeds : true);
            }))
        {
            await engine.SetPowerAndFanModeAsync(PowerProfile.Balanced, AppFanMode.Auto, showOsd: false, trigger: "setup");
            nowMs += NHelperEngine.AntiThrottleModeSwitchGraceMs;
            engine.SetAntiThrottle(true, 90);

            var hot = engine.Telemetry with { CpuTempC = 92, GpuTempC = 50, GpuSleepingD3 = true };
            for (int i = 0; i < 3; i++)
                await engine.HandleTelemetrySnapshotForTestAsync(hot);
            Assert.True(engine.IsAntiThrottleOverridingAuto);

            autoWriteSucceeds = false;
            fanCalls.Clear();
            await engine.SetPowerModeAsync(PowerProfile.Quiet, showOsd: false, trigger: "user");
            Assert.Equal(PowerProfile.Quiet, engine.CurrentProfile);
            // Pre-mode clean release attempts Auto before SetPowerMode, and ApplyEffectiveFanModeLockedAsync retries Auto after SetPowerMode.
            Assert.Equal(new[] { FanProfile.Auto, FanProfile.Auto }, fanCalls);
            Assert.True(engine.IsPendingAutoFanReassert);
            Assert.True(engine.IsAntiThrottleOverridingAuto);

            autoWriteSucceeds = true;
            fanCalls.Clear();
            var warm = engine.Telemetry with { CpuTempC = 65, GpuTempC = 45, GpuSleepingD3 = true };
            await engine.HandleTelemetrySnapshotForTestAsync(warm);
            Assert.Equal(new[] { FanProfile.Auto }, fanCalls);
            Assert.False(engine.IsPendingAutoFanReassert);
            Assert.False(engine.IsAntiThrottleOverridingAuto);

            fanCalls.Clear();
            await engine.HandleTelemetrySnapshotForTestAsync(warm);
            Assert.Empty(fanCalls);
        }

        // Part 2: Switch to Quiet from Custom fan mode while Auto write fails
        autoWriteSucceeds = true;
        fanCalls.Clear();
        using (var engine = CreateTestEngine(
            () => nowMs,
            setFans: fan =>
            {
                fanCalls.Add(fan);
                return Task.FromResult(fan == FanProfile.Auto ? autoWriteSucceeds : true);
            }))
        {
            await engine.SetPowerAndFanModeAsync(PowerProfile.Balanced, AppFanMode.Custom, showOsd: false, trigger: "setup");
            Assert.False(engine.IsPendingAutoFanReassert);

            autoWriteSucceeds = false;
            fanCalls.Clear();
            await engine.SetPowerModeAsync(PowerProfile.Quiet, showOsd: false, trigger: "user");
            Assert.Equal(PowerProfile.Quiet, engine.CurrentProfile);
            Assert.Equal(new[] { FanProfile.Auto }, fanCalls);
            Assert.True(engine.IsPendingAutoFanReassert);

            autoWriteSucceeds = true;
            fanCalls.Clear();
            var warm = engine.Telemetry with { CpuTempC = 65, GpuTempC = 45, GpuSleepingD3 = true };
            await engine.HandleTelemetrySnapshotForTestAsync(warm);
            Assert.Equal(new[] { FanProfile.Auto }, fanCalls);
            Assert.False(engine.IsPendingAutoFanReassert);

            fanCalls.Clear();
            await engine.HandleTelemetrySnapshotForTestAsync(warm);
            Assert.Empty(fanCalls);
        }
    }

    [Fact]
    public async Task Case4c_SetAntiThrottleFalse_AutoWriteFailure_SelfHealsOnNextTelemetryTick()
    {
        long nowMs = 100_000;
        bool autoWriteSucceeds = true;
        var fanCalls = new List<FanProfile>();

        using var engine = CreateTestEngine(
            () => nowMs,
            setFans: fan =>
            {
                fanCalls.Add(fan);
                return Task.FromResult(fan == FanProfile.Auto ? autoWriteSucceeds : true);
            });

        await engine.SetPowerAndFanModeAsync(PowerProfile.Balanced, AppFanMode.Auto, showOsd: false, trigger: "setup");
        nowMs += NHelperEngine.AntiThrottleModeSwitchGraceMs;
        engine.SetAntiThrottle(true, 90);

        var hot = engine.Telemetry with { CpuTempC = 92, GpuTempC = 50, GpuSleepingD3 = true };
        for (int i = 0; i < 3; i++)
            await engine.HandleTelemetrySnapshotForTestAsync(hot);
        Assert.True(engine.IsAntiThrottleOverridingAuto);

        autoWriteSucceeds = false;
        fanCalls.Clear();
        engine.SetAntiThrottle(false, engine.AntiThrottleThresholdC);
        if (engine.PendingAntiThrottleRestoreTaskForTest is { } restoreTask)
            await restoreTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(new[] { FanProfile.Auto }, fanCalls);
        Assert.True(engine.IsPendingAutoFanReassert);
        Assert.True(engine.IsAntiThrottleOverridingAuto);

        // Next telemetry tick retries Auto and clears both flags.
        autoWriteSucceeds = true;
        fanCalls.Clear();
        await engine.HandleTelemetrySnapshotForTestAsync(hot);
        Assert.Equal(new[] { FanProfile.Auto }, fanCalls);
        Assert.False(engine.IsPendingAutoFanReassert);
        Assert.False(engine.IsAntiThrottleOverridingAuto);

        // Further tick does not emit redundant Auto writes.
        fanCalls.Clear();
        await engine.HandleTelemetrySnapshotForTestAsync(hot);
        Assert.Empty(fanCalls);
    }

    [Fact]
    public async Task Case4d_PersistentAutoFailure_ThroughRealAcerFanTelemetryService_CapsAt5RetriesAndDeduplicatesLogs_ThenResetsOnExplicitAction()
    {
        using var log = new IsolatedLogScope();
        long nowMs = 100_000;
        var transport = new FakeWmiTransport();
        transport.SensorValues[AcerWmiProtocol.FanTopologyQuery] = Anv1641FanTopologyRaw;

        ulong behaviorOutput = 0x0001UL;
        transport.RawGamingTryInvoker = (method, _) =>
            method == AcerWmiProtocol.SetGamingFanBehavior ? (true, behaviorOutput) : (true, 0x0000UL);

        var fanService = new AcerFanTelemetryService(transport, delayAsync: (_, _) => Task.CompletedTask);
        using var engine = CreateTestEngine(() => nowMs);
        engine.SetFansOverrideForTest = null;
        engine.SetFansWithSettleOverrideForTest = (fp, settle, ct) => fanService.SetFansAsync(fp, settle, ct);

        await engine.SetPowerModeAsync(PowerProfile.Quiet, showOsd: false, trigger: "user");
        Assert.True(engine.IsPendingAutoFanReassert);

        var cool = engine.Telemetry with { CpuTempC = 55, GpuTempC = 40, GpuSleepingD3 = true };
        for (int tick = 1; tick <= 12; tick++)
        {
            await engine.HandleTelemetrySnapshotForTestAsync(cool);
            if (tick == 5)
            {
                Assert.False(engine.IsPendingAutoFanReassert);
                Assert.False(engine.IsAntiThrottleOverridingAuto);
                Assert.Equal(12, transport.GamingInvocations.Count(i => i.Method == AcerWmiProtocol.SetGamingFanBehavior));
            }
        }

        Assert.False(engine.IsPendingAutoFanReassert);
        Assert.False(engine.IsAntiThrottleOverridingAuto);
        Assert.Equal(12, transport.GamingInvocations.Count(i => i.Method == AcerWmiProtocol.SetGamingFanBehavior));

        var linesAfterCap = log.ReadAllLines();
        Assert.Equal(1, linesAfterCap.Count(l =>
            l.Contains("[WARN]", StringComparison.Ordinal) &&
            l.Contains("WMI: SetGamingFanBehavior(0x410009) rejected", StringComparison.Ordinal)));
        Assert.Equal(1, linesAfterCap.Count(l =>
            l.Contains("[INFO]", StringComparison.Ordinal) &&
            l.Contains("WMI: SetGamingFanBehavior(0x410009) rejected; falling back to legacy payload 0x41000F.", StringComparison.Ordinal)));
        Assert.Equal(1, linesAfterCap.Count(l =>
            l.Contains("[WARN]", StringComparison.Ordinal) &&
            l.Contains("WMI: SetGamingFanBehavior(0x41000F) rejected", StringComparison.Ordinal)));
        Assert.Equal(2, linesAfterCap.Count(l =>
            l.Contains("[WARN]", StringComparison.Ordinal) &&
            l.Contains("Engine: fan write failed", StringComparison.Ordinal)));
        Assert.Equal(1, linesAfterCap.Count(l =>
            l.Contains("[WARN]", StringComparison.Ordinal) &&
            l.Contains("stopping Auto fan reassert after 5 consecutive failures", StringComparison.Ordinal)));

        // Recovery on explicit user action resets both retry cap and primary/fallback WMI failure-log dedup.
        behaviorOutput = 0x0000UL;
        await engine.SetPowerModeAsync(PowerProfile.Quiet, showOsd: false, trigger: "user");
        Assert.False(engine.IsPendingAutoFanReassert);
        Assert.Equal(13, transport.GamingInvocations.Count(i => i.Method == AcerWmiProtocol.SetGamingFanBehavior));

        // Flip back to failure: primary rejection + fallback INFO + engine failure logs fire fresh and 5 more ticks cap cleanly.
        behaviorOutput = 0x0001UL;
        await engine.SetPowerModeAsync(PowerProfile.Quiet, showOsd: false, trigger: "user");
        Assert.True(engine.IsPendingAutoFanReassert);

        for (int tick = 1; tick <= 6; tick++)
            await engine.HandleTelemetrySnapshotForTestAsync(cool);

        Assert.False(engine.IsPendingAutoFanReassert);
        Assert.False(engine.IsAntiThrottleOverridingAuto);
        Assert.Equal(25, transport.GamingInvocations.Count(i => i.Method == AcerWmiProtocol.SetGamingFanBehavior));

        var linesAfterReset = log.ReadAllLines();
        Assert.Equal(2, linesAfterReset.Count(l =>
            l.Contains("[WARN]", StringComparison.Ordinal) &&
            l.Contains("WMI: SetGamingFanBehavior(0x410009) rejected", StringComparison.Ordinal)));
        Assert.Equal(2, linesAfterReset.Count(l =>
            l.Contains("[INFO]", StringComparison.Ordinal) &&
            l.Contains("WMI: SetGamingFanBehavior(0x410009) rejected; falling back to legacy payload 0x41000F.", StringComparison.Ordinal)));
        // 0x41000F was not exercised when 0x410009 recovered, so its legacy rejection dedup entry stays at 1.
        Assert.Equal(1, linesAfterReset.Count(l =>
            l.Contains("[WARN]", StringComparison.Ordinal) &&
            l.Contains("WMI: SetGamingFanBehavior(0x41000F) rejected", StringComparison.Ordinal)));
        Assert.Equal(4, linesAfterReset.Count(l =>
            l.Contains("[WARN]", StringComparison.Ordinal) &&
            l.Contains("Engine: fan write failed", StringComparison.Ordinal)));
        Assert.Equal(2, linesAfterReset.Count(l =>
            l.Contains("[WARN]", StringComparison.Ordinal) &&
            l.Contains("stopping Auto fan reassert after 5 consecutive failures", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Case4e_PersistentAntiThrottleReleaseFailure_CapsAt5RetriesAndClearsOverride_ResetsOnNewEngage()
    {
        using var log = new IsolatedLogScope();
        long nowMs = 100_000;
        var transport = new FakeWmiTransport();
        transport.SensorValues[AcerWmiProtocol.FanTopologyQuery] = Anv1641FanTopologyRaw;

        bool failAutoBehavior = false;
        transport.RawGamingTryInvoker = (method, input) =>
            method == AcerWmiProtocol.SetGamingFanBehavior &&
            failAutoBehavior &&
            (input == 0x410009UL || input == AcerWmiProtocol.FanBehaviorAuto)
                ? (true, 0x0001UL)
                : (true, 0x0000UL);

        var fanService = new AcerFanTelemetryService(transport, delayAsync: (_, _) => Task.CompletedTask);
        using var engine = CreateTestEngine(() => nowMs);
        engine.SetFansOverrideForTest = null;
        engine.SetCustomFansOverrideForTest = null;
        engine.SetFansWithSettleOverrideForTest = (fp, settle, ct) => fanService.SetFansAsync(fp, settle, ct);
        engine.SetCustomFansWithSettleOverrideForTest = (cpu, gpu, settle, ct) => fanService.SetCustomFansAsync(cpu, gpu, settle, ct);

        await engine.SetPowerAndFanModeAsync(PowerProfile.Balanced, AppFanMode.Auto, showOsd: false, trigger: "setup");
        nowMs += NHelperEngine.AntiThrottleModeSwitchGraceMs;
        engine.SetAntiThrottle(true, 90);

        var hot = engine.Telemetry with { CpuTempC = 92, GpuTempC = 50, GpuSleepingD3 = true };
        for (int i = 0; i < 3; i++)
            await engine.HandleTelemetrySnapshotForTestAsync(hot);
        Assert.True(engine.IsAntiThrottleOverridingAuto);
        Assert.False(engine.IsPendingAutoFanReassert);

        // Fail Auto behavior payloads while Custom (0xC30009) continues succeeding.
        // Advance past the 50 s minimum hold duration so cool ticks attempt release.
        nowMs += NHelper.Helpers.AntiThrottleController.MinHoldDurationMs;
        failAutoBehavior = true;
        int invocationsBeforeCool = transport.GamingInvocations.Count;

        var cool = engine.Telemetry with { CpuTempC = 60, GpuTempC = 45, GpuSleepingD3 = true };
        for (int tick = 1; tick <= 10; tick++)
        {
            await engine.HandleTelemetrySnapshotForTestAsync(cool);
            if (tick < 5)
            {
                Assert.True(engine.IsAntiThrottleOverridingAuto);
                Assert.True(engine.IsPendingAutoFanReassert);
            }
            else if (tick == 5)
            {
                Assert.False(engine.IsAntiThrottleOverridingAuto);
                Assert.False(engine.IsPendingAutoFanReassert);
            }
        }

        var coolInvocations = transport.GamingInvocations.Skip(invocationsBeforeCool).ToArray();
        Assert.Equal(10, coolInvocations.Length);
        Assert.All(coolInvocations, inv => Assert.Equal(AcerWmiProtocol.SetGamingFanBehavior, inv.Method));
        Assert.False(engine.IsAntiThrottleOverridingAuto);
        Assert.False(engine.IsPendingAutoFanReassert);
        Assert.Equal(1, log.ReadAllLines().Count(l =>
            l.Contains("[WARN]", StringComparison.Ordinal) &&
            l.Contains("stopping Auto fan reassert after 5 consecutive failures", StringComparison.Ordinal)));

        // Advance past the 50 s re-engage cooldown so a new Anti-Throttle engage resets _autoFanReassertFailures = 0.
        nowMs += NHelper.Helpers.AntiThrottleController.ReengageCooldownMs;
        for (int i = 0; i < 3; i++)
            await engine.HandleTelemetrySnapshotForTestAsync(hot);
        Assert.True(engine.IsAntiThrottleOverridingAuto);

        // Advance past the 50 s minimum hold duration: one failed cool tick must stay latched (proving _autoFanReassertFailures was reset from 5 back to 0).
        nowMs += NHelper.Helpers.AntiThrottleController.MinHoldDurationMs;
        await engine.HandleTelemetrySnapshotForTestAsync(cool);
        Assert.True(engine.IsAntiThrottleOverridingAuto);
        Assert.True(engine.IsPendingAutoFanReassert);

        // Flip Auto back to succeeding -> cool tick cleanly releases to Auto.
        failAutoBehavior = false;
        await engine.HandleTelemetrySnapshotForTestAsync(cool);
        Assert.False(engine.IsAntiThrottleOverridingAuto);
        Assert.False(engine.IsPendingAutoFanReassert);
    }

    // =========================================================================
    // Case 6: Anti-Throttle steady-state WMI dedup + pre-mode-switch clean Auto release
    // =========================================================================

    [Fact]
    public async Task Case6_AntiThrottle_DeduplicatesSteadyStateWmiWrites_AndReleasesAutoBeforeModeSwitchAndAppRestore()
    {
        long nowMs = 100_000;
        var events = new List<string>();
        var customWrites = new List<(int Cpu, int Gpu)>();

        using var engine = CreateTestEngine(
            () => nowMs,
            setFans: fan =>
            {
                events.Add($"fan:{fan}");
                return Task.FromResult(true);
            },
            setCustom: (cpu, gpu) =>
            {
                customWrites.Add((cpu, gpu));
                events.Add($"custom:{cpu}:{gpu}");
                return Task.FromResult(true);
            });
        engine.SetPowerModeOverrideForTest = profile =>
        {
            events.Add($"mode:{profile}");
            return Task.CompletedTask;
        };

        await engine.SetPowerAndFanModeAsync(PowerProfile.Balanced, AppFanMode.Auto, showOsd: false, trigger: "setup");
        nowMs += NHelperEngine.AntiThrottleModeSwitchGraceMs;
        engine.SetAntiThrottle(true, 90);

        // 1) Steady-state engaged WMI dedup: 10 identical hot ticks emit ONLY 1 SetCustomFans write.
        customWrites.Clear();
        var hot92 = engine.Telemetry with { CpuTempC = 92, GpuTempC = 50, GpuSleepingD3 = true };
        for (int i = 0; i < 10; i++)
        {
            nowMs += 1_500;
            await engine.HandleTelemetrySnapshotForTestAsync(hot92);
        }
        Assert.True(engine.IsAntiThrottleOverridingAuto);
        Assert.Single(customWrites);
        Assert.Equal((100, 66), customWrites[0]);

        // Cooling into 50 s hold changes boost once (100/66 -> 65/65), then 5 steady hold ticks emit 0 redundant writes.
        var holdCool = engine.Telemetry with { CpuTempC = 60, GpuTempC = 45, GpuSleepingD3 = true };
        for (int i = 0; i < 6; i++)
        {
            nowMs += 1_500;
            await engine.HandleTelemetrySnapshotForTestAsync(holdCool);
        }
        Assert.True(engine.IsAntiThrottleOverridingAuto);
        Assert.Equal(2, customWrites.Count);
        Assert.Equal((65, 65), customWrites[1]);

        // 2) Manual power mode switch releases Auto BEFORE SetPowerMode WMI write!
        events.Clear();
        await engine.SetPowerModeAsync(PowerProfile.Performance, showOsd: false, trigger: "user");
        Assert.False(engine.IsAntiThrottleOverridingAuto);
        int autoIdx = events.IndexOf("fan:Auto");
        int modeIdx = events.IndexOf("mode:Performance");
        Assert.True(autoIdx >= 0 && modeIdx >= 0, $"Expected fan:Auto and mode:Performance in [{string.Join(", ", events)}].");
        Assert.True(autoIdx < modeIdx, $"Pre-mode Auto release must occur BEFORE SetPowerMode (events=[{string.Join(", ", events)}]).");

        // 3) AppProfileCoordinator app:restore also releases active Anti-Throttle to Auto BEFORE SetPowerMode!
        nowMs += NHelperEngine.AntiThrottleModeSwitchGraceMs;
        for (int i = 0; i < 3; i++)
            await engine.HandleTelemetrySnapshotForTestAsync(hot92);
        Assert.True(engine.IsAntiThrottleOverridingAuto);

        events.Clear();
        await engine.SetPowerAndFanModeAsync(PowerProfile.Balanced, AppFanMode.Auto, showOsd: false, trigger: "app:restore");
        Assert.False(engine.IsAntiThrottleOverridingAuto);
        int restoreAutoIdx = events.IndexOf("fan:Auto");
        int restoreModeIdx = events.IndexOf("mode:Balanced");
        Assert.True(restoreAutoIdx >= 0 && restoreModeIdx >= 0);
        Assert.True(restoreAutoIdx < restoreModeIdx, $"app:restore must release Anti-Throttle to Auto BEFORE SetPowerMode (events=[{string.Join(", ", events)}]).");
    }

    [Fact]
    public async Task Case6b_AppRestore_RestoringCustomFanModeWhileAntiThrottleOverridingAuto_PreservesOrderAndCustomMode()
    {
        long nowMs = 100_000;
        var events = new List<string>();

        using var engine = CreateTestEngine(
            () => nowMs,
            setFans: fan =>
            {
                events.Add($"fan:{fan}");
                return Task.FromResult(true);
            },
            setCustom: (cpu, gpu) =>
            {
                events.Add($"custom:{cpu}:{gpu}");
                return Task.FromResult(true);
            });
        engine.SetPowerModeOverrideForTest = profile =>
        {
            events.Add($"mode:{profile}");
            return Task.CompletedTask;
        };

        await engine.SetPowerAndFanModeAsync(PowerProfile.Performance, AppFanMode.Auto, showOsd: false, trigger: "app:cs2");
        nowMs += NHelperEngine.AntiThrottleModeSwitchGraceMs;
        engine.SetAntiThrottle(true, 90);

        var hot = engine.Telemetry with { CpuTempC = 92, GpuTempC = 50, GpuSleepingD3 = true };
        for (int i = 0; i < 3; i++)
            await engine.HandleTelemetrySnapshotForTestAsync(hot);
        Assert.True(engine.IsAntiThrottleOverridingAuto);

        // app:restore restores snapshot with Balanced + Custom fan mode -> must release Auto BEFORE mode switch, then apply Custom!
        events.Clear();
        await engine.SetPowerAndFanModeAsync(PowerProfile.Balanced, AppFanMode.Custom, showOsd: false, trigger: "app:restore");

        Assert.Equal(PowerProfile.Balanced, engine.CurrentProfile);
        Assert.Equal(AppFanMode.Custom, engine.CurrentFanMode);
        Assert.False(engine.IsAntiThrottleOverridingAuto);

        int autoIdx = events.IndexOf("fan:Auto");
        int modeIdx = events.IndexOf("mode:Balanced");
        int customIdx = events.FindIndex(e => e.StartsWith("custom:", StringComparison.Ordinal));
        Assert.True(autoIdx >= 0 && modeIdx >= 0 && customIdx >= 0, $"Expected fan:Auto -> mode:Balanced -> custom:* in [{string.Join(", ", events)}].");
        Assert.True(autoIdx < modeIdx && modeIdx < customIdx, $"Expected fan:Auto ({autoIdx}) < mode:Balanced ({modeIdx}) < custom ({customIdx}).");
    }

    // =========================================================================
    // Case 5: SetFanModeAsync(AppFanMode.Auto) 8s Anti-Throttle grace window
    // =========================================================================

    [Fact]
    public async Task Case5_SetFanModeAuto_Starts8SecondAntiThrottleGraceWithoutInflatingEcSettle()
    {
        long nowMs = 10_000;
        var customCalls = new List<(int Cpu, int Gpu)>();

        using var engine = CreateTestEngine(
            () => nowMs,
            setCustom: (cpu, gpu) =>
            {
                customCalls.Add((cpu, gpu));
                return Task.FromResult(true);
            },
            resetSmuSettleForTest: false);

        await engine.SetPowerModeAsync(PowerProfile.Balanced, showOsd: false, trigger: "setup");
        Assert.Equal(PowerProfile.Balanced, engine.CurrentProfile);

        // Advance well past the initial mode-switch grace and EC settle windows.
        nowMs = 100_000;
        Assert.False(engine.IsInAntiThrottleGraceWindow());
        Assert.Equal(0, engine.ComputeRemainingEcSettleMs());

        engine.SetAntiThrottle(true, 90);
        await engine.SetFanModeAsync(AppFanMode.Auto);

        // Fan-only SetFanModeAsync(Auto) must NOT inflate ComputeRemainingEcSettleMs().
        Assert.Equal(0, engine.ComputeRemainingEcSettleMs());

        var hot = engine.Telemetry with { CpuTempC = 92, GpuTempC = 50, GpuSleepingD3 = true };
        foreach (var tickMs in new[] { 100_000L, 101_500L, 103_000L, 107_999L })
        {
            nowMs = tickMs;
            await engine.HandleTelemetrySnapshotForTestAsync(hot);
            Assert.True(engine.IsInAntiThrottleGraceWindow());
            Assert.Empty(customCalls);
            Assert.False(engine.IsAntiThrottleOverridingAuto);
        }

        // Grace expires at +8000 ms (108_000); dwell was reset during grace, so ticks 1 & 2 stay Auto, tick 3 engages.
        nowMs = 108_000;
        Assert.False(engine.IsInAntiThrottleGraceWindow());
        await engine.HandleTelemetrySnapshotForTestAsync(hot);
        Assert.Empty(customCalls);
        Assert.False(engine.IsAntiThrottleOverridingAuto);

        nowMs = 109_500;
        await engine.HandleTelemetrySnapshotForTestAsync(hot);
        Assert.Empty(customCalls);
        Assert.False(engine.IsAntiThrottleOverridingAuto);

        nowMs = 111_000;
        await engine.HandleTelemetrySnapshotForTestAsync(hot);
        Assert.Single(customCalls);
        Assert.True(engine.IsAntiThrottleOverridingAuto);
    }

    // =========================================================================
    // Test helpers
    // =========================================================================

    private static AcerPowerModeService CreatePowerModeService(IAcerWmiTransport transport, List<int> sleeps)
    {
        var caps = new AcerCapabilities(
            Manufacturer: "Acer",
            Model: "Nitro ANV16-41",
            BiosVersion: "V1.00",
            Smbios: AcerSmbios.Empty,
            Wmi: new AcerWmiSurface(
                GamingClassPresent: true,
                ActionClassPresent: false,
                GamingMethods: new[] { AcerWmiProtocol.GetGamingMiscSetting, AcerWmiProtocol.SetGamingMiscSetting },
                SupportedProfiles: new[] { PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Performance },
                ActionFunction: AcerActionFunction.Unknown),
            EcHid: null,
            Profile: AcerModelProfile.Unknown);

        return new AcerPowerModeService(
            transport,
            getCapabilities: () => caps,
            settleSleep: ms => sleeps.Add(ms));
    }

    private static NHelperEngine CreateTestEngine(
        Func<long> tickProvider,
        Func<FanProfile, Task<bool>>? setFans = null,
        Func<int, int, Task<bool>>? setCustom = null,
        bool resetSmuSettleForTest = true)
    {
        var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange)
        {
            SkipHostSideEffectsForTest = true,
            PowerModeSmuPollingSuppressMsForTest = 0,
            TickCountMsProviderForTest = tickProvider,
            SetPowerModeOverrideForTest = _ => Task.CompletedTask,
            SetFansOverrideForTest = setFans ?? (_ => Task.FromResult(true)),
            SetCustomFansOverrideForTest = setCustom ?? ((_, _) => Task.FromResult(true))
        };
        if (resetSmuSettleForTest)
            engine.PowerModeSmuSettleMsForTest = 0;
        return engine;
    }

    private sealed class IsolatedLogScope : IDisposable
    {
        public string TempDir { get; }
        public string LogPath => Path.Combine(TempDir, "nhelper.log");

        public IsolatedLogScope()
        {
            TempDir = Path.Combine(Path.GetTempPath(), $"NHelper_V134LatchLog_{Guid.NewGuid():N}");
            Logger.LogDirectoryOverride = TempDir;
            Logger.SuppressFileOutput = false;
        }

        public string[] ReadAllLines() =>
            File.Exists(LogPath)
                ? File.ReadAllLines(LogPath)
                : Array.Empty<string>();

        public string[] ReadFanLines() =>
            ReadAllLines()
                .Where(l => l.Contains("Engine: fan ", StringComparison.Ordinal))
                .ToArray();

        public void Dispose()
        {
            Logger.SuppressFileOutput = true;
            Logger.LogDirectoryOverride = null;

            if (Directory.Exists(TempDir))
            {
                try { Directory.Delete(TempDir, recursive: true); }
                catch { }
            }
        }
    }

    private sealed class FakeWmiTransport : IAcerWmiTransport
    {
        private int _executeLockedDepth;
        public bool IsInsideExecuteLocked => Volatile.Read(ref _executeLockedDepth) > 0;

        public Dictionary<uint, ulong?> SensorValues { get; } = new();
        public Dictionary<(string Method, uint Input), ulong> GamingMethodReads { get; } = new();
        public List<(string Method, uint Input, bool LogFailure)> GamingMethodReadCalls { get; } = new();
        public Func<string, uint, bool, ulong?>? GamingMethodReader { get; set; }
        public Func<string, ulong, (bool Invoked, ulong? Output)>? RawGamingTryInvoker { get; set; }
        public Dictionary<string, string[]> ClassMethods { get; } = new(StringComparer.Ordinal);
        public List<(string Method, ulong Input)> GamingInvocations { get; } = new();

        public bool IsHardwareSupported() => true;
        public void InvalidateConnections() { }
        public void InvalidateGaming() { }
        public void InvalidateBattery() { }

        public T ExecuteLocked<T>(Func<T> action)
        {
            Interlocked.Increment(ref _executeLockedDepth);
            try
            {
                return action();
            }
            finally
            {
                Interlocked.Decrement(ref _executeLockedDepth);
            }
        }

        public bool IsGamingAvailable() => true;

        public bool InvokeGaming(string methodName, ulong input)
        {
            GamingInvocations.Add((methodName, input));
            return true;
        }

        public ulong? InvokeGamingRaw(string methodName, ulong input)
        {
            GamingInvocations.Add((methodName, input));
            return null;
        }

        public bool TryInvokeGamingRaw(string methodName, ulong input, out ulong? output)
        {
            GamingInvocations.Add((methodName, input));
            if (RawGamingTryInvoker != null)
            {
                var (invoked, result) = RawGamingTryInvoker(methodName, input);
                output = result;
                return invoked;
            }
            output = 0x0000UL;
            return true;
        }

        public ulong? ReadGamingMethod(string methodName, uint input, bool logFailure = true)
        {
            GamingMethodReadCalls.Add((methodName, input, logFailure));
            if (GamingMethodReader != null)
                return GamingMethodReader(methodName, input, logFailure);
            return GamingMethodReads.TryGetValue((methodName, input), out var value) ? value : null;
        }

        public ulong? ReadGamingSensorRaw(uint address) =>
            SensorValues.TryGetValue(address, out var value) ? value : null;

        public ulong? ReadGamingScalar(string methodName, ulong input) => null;
        public bool WriteGamingScalar(string methodName, ulong input) => false;
        public bool WriteGamingArray(string methodName, byte[] input) => false;
        public byte[]? ReadGamingArray(string methodName) => null;
        public bool GamingInputIsArray(string methodName) => false;
        public string GamingInputShape(string methodName) => string.Empty;
        public bool TryReadActionFunction(uint input, out ulong value) { value = 0; return false; }
        public bool TryWriteActionFunction(ulong value) => false;
        public BatteryWriteResult TrySetBatteryHealthControl(byte batteryNo, byte functionMask, byte functionStatus) => new(false, false, null);
        public BatteryCalibrationStatusRaw? GetBatteryHealthControlStatus(byte batteryNo, byte functionQuery) => null;

        public WmiClassInfo ProbeGamingClass() =>
            ClassMethods.TryGetValue(AcerWmiProtocol.GamingClass, out var methods)
                ? new WmiClassInfo(true, null, methods)
                : new WmiClassInfo(false, null, Array.Empty<string>());

        public WmiClassInfo ProbeBatteryClass() => new(false, null, Array.Empty<string>());

        public bool TryGetClassMethods(string className, out string[] methods)
        {
            if (ClassMethods.TryGetValue(className, out var found))
            {
                methods = found;
                return true;
            }
            methods = Array.Empty<string>();
            return false;
        }

        public bool IsActionClassPresent() => false;
        public string[] GetClassMethods(string className) =>
            ClassMethods.TryGetValue(className, out var methods) ? methods : Array.Empty<string>();
    }
}
