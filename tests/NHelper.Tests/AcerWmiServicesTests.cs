using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using NHelper.Enums;
using NHelper.Managers;
using NHelper.Managers.Acer;
using Xunit;

namespace NHelper.Tests;

public class AcerWmiServicesTests
{
    private const int TestHotkey = 132;
    private const uint TestKeyboardReadInput = (TestHotkey << 8) | 0x80001u;

    [Fact]
    public void Protocol_FanBehaviorConstants_MatchHardwareContract()
    {
        Assert.Equal(0x41000FUL, AcerWmiProtocol.FanBehaviorAuto);
        Assert.Equal(0x82000FUL, AcerWmiProtocol.FanBehaviorMax);
        Assert.Equal(0xC3000FUL, AcerWmiProtocol.FanBehaviorCustom);
        Assert.Equal(0x0Fu, AcerWmiProtocol.FanBehaviorQueryAll);
        Assert.Equal(0x01u, AcerWmiProtocol.FanBehaviorQueryCpu);
        Assert.Equal(0x02u, AcerWmiProtocol.FanBehaviorQueryGpuA);
        Assert.Equal(0x04u, AcerWmiProtocol.FanBehaviorQueryGpuB);
        Assert.Equal("GetGamingFanBehavior", AcerWmiProtocol.GetGamingFanBehavior);
    }

    [Fact]
    public void FanTelemetry_GetSystemTelemetry_ExtractsMaskedValuesAndSkipsFallbacks()
    {
        var transport = new FakeAcerWmiTransport();
        transport.SensorValues[AcerWmiProtocol.CpuTemperature] = 0xABCD_0048_05UL;        // (raw >> 8) & 0xFF = 0x48 (72)
        transport.SensorValues[AcerWmiProtocol.CpuFanRpm] = 0xBEEF_0BB8_07UL;             // (raw >> 8) & 0xFFFF = 0x0BB8 (3000)
        transport.SensorValues[AcerWmiProtocol.GpuFanRpm] = 0xCAFE_0D48_01UL;             // (raw >> 8) & 0xFFFF = 0x0D48 (3400)
        transport.SensorValues[AcerWmiProtocol.GpuTemperaturePrimary] = 0xDEAD_0041_03UL; // (raw >> 8) & 0xFF = 0x41 (65)
        transport.SensorValues[AcerWmiProtocol.Gpu2FanRpm] = 0x0000_0960_00UL;            // 2400 RPM on GPU2 fan
        transport.SensorValues[AcerWmiProtocol.GpuTemperatureFallbackB] = 0x0000_0055_00UL;

        var service = new AcerFanTelemetryService(transport);

        var telemetry = service.GetSystemTelemetry();

        Assert.Equal((72, 3000, 65, 3400), telemetry);
        Assert.DoesNotContain(AcerWmiProtocol.Gpu2FanRpm, transport.SensorReads);
        Assert.DoesNotContain(AcerWmiProtocol.GpuTemperatureFallbackB, transport.SensorReads);
        Assert.Equal(0, transport.InvalidateGamingCalls);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0x0001_0000_01UL)]
    public void FanTelemetry_GetSystemTelemetry_PrimaryZeroOrNull_ReadsFallbackBAndSkipsGpu2FanRpm(ulong? primaryRaw)
    {
        var transport = new FakeAcerWmiTransport();
        transport.SensorValues[AcerWmiProtocol.CpuTemperature] = 0x0046_01UL;
        transport.SensorValues[AcerWmiProtocol.CpuFanRpm] = 0x09C4_01UL;
        transport.SensorValues[AcerWmiProtocol.GpuFanRpm] = 0x0AF0_01UL;
        transport.SensorValues[AcerWmiProtocol.GpuTemperaturePrimary] = primaryRaw;
        transport.SensorValues[AcerWmiProtocol.Gpu2FanRpm] = 0x0960_00UL; // 2400 RPM -> must NOT be read as GPU temp
        transport.SensorValues[AcerWmiProtocol.GpuTemperatureFallbackB] = 0x9999_0044_04UL; // 68

        var service = new AcerFanTelemetryService(transport);

        var telemetry = service.GetSystemTelemetry();

        Assert.Equal((70, 2500, 68, 2800), telemetry);
        Assert.Contains(AcerWmiProtocol.GpuTemperaturePrimary, transport.SensorReads);
        Assert.DoesNotContain(AcerWmiProtocol.Gpu2FanRpm, transport.SensorReads);
        Assert.Contains(AcerWmiProtocol.GpuTemperatureFallbackB, transport.SensorReads);
    }

    [Fact]
    public void GetSystemTelemetry_ZeroPrimaryGpuTemp_Skips0x0901WhenGpu2Present_OrUses0x0B01()
    {
        // Case 1: 0x0A01 returns 0, 0x0901 carries GPU2 Fan RPM (2400 << 8, low byte 0x60 = 96), 0x0B01 has GPU2 temp 58 C.
        var transport = new FakeAcerWmiTransport();
        transport.SensorValues[AcerWmiProtocol.CpuTemperature] = 0x0042_00UL;        // 66 C
        transport.SensorValues[AcerWmiProtocol.CpuFanRpm] = 0x0898_00UL;             // 2200 RPM
        transport.SensorValues[AcerWmiProtocol.GpuFanRpm] = 0x0960_00UL;             // 2400 RPM
        transport.SensorValues[AcerWmiProtocol.GpuTemperaturePrimary] = 0x0000_00UL; // 0 C
        transport.SensorValues[AcerWmiProtocol.Gpu2FanRpm] = 2400UL << 8;            // 0x0901 = GPU2 Fan RPM
        transport.SensorValues[AcerWmiProtocol.GpuTemperatureFallbackB] = 58UL << 8; // 0x0B01 = 58 C

        var service = new AcerFanTelemetryService(transport);
        var telemetry = service.GetSystemTelemetry();

        Assert.Equal((66, 2200, 58, 2400), telemetry);
        Assert.Contains(AcerWmiProtocol.GpuTemperaturePrimary, transport.SensorReads);
        Assert.Contains(AcerWmiProtocol.GpuTemperatureFallbackB, transport.SensorReads);
        Assert.DoesNotContain(AcerWmiProtocol.Gpu2FanRpm, transport.SensorReads);

        // Case 2: Both 0x0A01 and 0x0B01 are 0 (e.g. sleeping dGPU) while 0x0901 is non-zero -> GPU temp stays 0, never 96.
        transport.SensorReads.Clear();
        transport.SensorValues[AcerWmiProtocol.GpuTemperatureFallbackB] = 0x0000_00UL;

        var sleepingTelemetry = service.GetSystemTelemetry();

        Assert.Equal(0, sleepingTelemetry.GpuTemp);
        Assert.DoesNotContain(AcerWmiProtocol.Gpu2FanRpm, transport.SensorReads);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(0x0000_0000_01UL, 0x0000_0000_01UL)]
    [InlineData(null, 0x0001_0000_02UL)]
    public void FanTelemetry_GetSystemTelemetry_SleepingDgpu_ReturnsCpuValuesAndDoesNotInvalidate(
        ulong? gpuTempRaw,
        ulong? gpuRpmRaw)
    {
        var transport = new FakeAcerWmiTransport();
        transport.SensorValues[AcerWmiProtocol.CpuTemperature] = 0x0037_01UL; // 55
        transport.SensorValues[AcerWmiProtocol.CpuFanRpm] = 0x0834_01UL;      // 2100
        transport.SensorValues[AcerWmiProtocol.GpuFanRpm] = gpuRpmRaw;
        transport.SensorValues[AcerWmiProtocol.GpuTemperaturePrimary] = gpuTempRaw;
        transport.SensorValues[AcerWmiProtocol.Gpu2FanRpm] = 2400UL << 8;
        transport.SensorValues[AcerWmiProtocol.GpuTemperatureFallbackB] = gpuTempRaw;

        var service = new AcerFanTelemetryService(transport);

        var telemetry = service.GetSystemTelemetry();

        Assert.Equal((55, 2100, 0, 0), telemetry);
        Assert.Equal(0, transport.InvalidateGamingCalls);
    }

    [Fact]
    public void FanTelemetry_GetSystemTelemetry_AllSensorsNullOnFirstAttempt_InvalidatesGamingOnceAndRetries()
    {
        var transport = new FakeAcerWmiTransport();
        transport.SensorReader = address =>
        {
            if (transport.InvalidateGamingCalls == 0)
                return null;

            return address switch
            {
                AcerWmiProtocol.CpuTemperature => 0x003C_00UL,        // 60
                AcerWmiProtocol.CpuFanRpm => 0x0960_00UL,             // 2400
                AcerWmiProtocol.GpuTemperaturePrimary => 0x003A_00UL, // 58
                AcerWmiProtocol.GpuFanRpm => 0x0898_00UL,             // 2200
                _ => null
            };
        };

        var service = new AcerFanTelemetryService(transport);

        var telemetry = service.GetSystemTelemetry();

        Assert.Equal(1, transport.InvalidateGamingCalls);
        Assert.Equal((60, 2400, 58, 2200), telemetry);
    }

    [Theory]
    [InlineData(false, null, false)]
    [InlineData(true, null, true)]
    [InlineData(true, 0x0000UL, true)]
    [InlineData(true, 0x4100UL, true)]
    [InlineData(true, 0x00E1UL, false)]
    [InlineData(true, 0x4101UL, false)]
    public async Task FanTelemetry_SetFansAsync_TryInvokeGamingRawMatrix_HonorsInvocationAndStatusByte(
        bool invoked,
        ulong? rawOutput,
        bool expectedResult)
    {
        var transport = new FakeAcerWmiTransport
        {
            RawGamingTryInvoker = (_, _) => (invoked, rawOutput)
        };
        var service = new AcerFanTelemetryService(transport, delayAsync: (_, _) => Task.CompletedTask);

        var autoOk = await service.SetFansAsync(FanProfile.Auto);
        var maxOk = await service.SetFansAsync(FanProfile.Max);
        var customOk = await service.SetCustomFansAsync(65, 70);

        Assert.Equal(expectedResult, autoOk);
        Assert.Equal(expectedResult, maxOk);
        Assert.Equal(expectedResult, customOk);
    }

    [Fact]
    public async Task FanTelemetry_SetFansAndCustomFans_SettleDelayExecutesOutsideExecuteLockedBeforeWrites()
    {
        var transport = new FakeAcerWmiTransport();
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

        Assert.True(await service.SetFansAsync(FanProfile.Auto, settleDelayMs: AcerFanTelemetryService.PowerModeFanSettleMs));
        Assert.Equal(
            new[]
            {
                $"delay:{AcerFanTelemetryService.PowerModeFanSettleMs}",
                $"write:{AcerWmiProtocol.SetGamingFanBehavior}:0x{AcerWmiProtocol.FanBehaviorAuto:X}"
            },
            events);

        events.Clear();
        Assert.True(await service.SetCustomFansAsync(60, 65, settleDelayMs: AcerFanTelemetryService.PowerModeFanSettleMs));
        Assert.Equal(
            new[]
            {
                $"delay:{AcerFanTelemetryService.PowerModeFanSettleMs}",
                $"write:{AcerWmiProtocol.SetGamingFanBehavior}:0x{AcerWmiProtocol.FanBehaviorCustom:X}",
                $"delay:{AcerFanTelemetryService.WmiWriteSettleMs}",
                $"write:{AcerWmiProtocol.SetGamingFanSpeed}:0x{AcerWmiProtocol.FanSpeedPayload(AcerWmiProtocol.CpuFanDevice, 60):X}",
                $"delay:{AcerFanTelemetryService.WmiWriteSettleMs}",
                $"write:{AcerWmiProtocol.SetGamingFanSpeed}:0x{AcerWmiProtocol.FanSpeedPayload(AcerWmiProtocol.GpuFanDeviceA, 65):X}",
                $"delay:{AcerFanTelemetryService.WmiWriteSettleMs}",
                $"write:{AcerWmiProtocol.SetGamingFanSpeed}:0x{AcerWmiProtocol.FanSpeedPayload(AcerWmiProtocol.GpuFanDeviceB, 65):X}"
            },
            events);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(0x0000UL, null)]
    [InlineData(0x4101UL, null)]
    [InlineData(0x00E1UL, null)]
    [InlineData(0x01_4100UL, null)]
    [InlineData(0x0400UL, null)]
    [InlineData(0x1000UL, null)]
    [InlineData(0x3C00UL, null)]
    [InlineData(0x4100UL, true)]
    [InlineData(0x0100UL, true)]
    [InlineData(0x4000UL, true)]
    [InlineData(0x8200UL, false)]
    [InlineData(0xC300UL, false)]
    [InlineData(0x8100UL, false)]
    [InlineData(0x4300UL, false)]
    [InlineData(0x0200UL, false)]
    [InlineData(0x0300UL, false)]
    [InlineData(0x8000UL, false)]
    [InlineData(0xC000UL, false)]
    public void FanTelemetry_TryInterpretAutoReadback_ClassifiesKnownAndUnknownPayloads(ulong? raw, bool? expected)
    {
        Assert.Equal(expected, AcerFanTelemetryService.TryInterpretAutoReadback(raw));
    }

    [Fact]
    public async Task FanTelemetry_SetFansAsync_Auto_WhenGetGamingFanBehaviorAbsent_SkipsReadbackCompletely()
    {
        var transport = new FakeAcerWmiTransport();
        transport.ClassMethods[AcerWmiProtocol.GamingClass] =
        [
            AcerWmiProtocol.SetGamingFanBehavior,
            AcerWmiProtocol.SetGamingFanSpeed
        ];

        var delays = new List<int>();
        var service = new AcerFanTelemetryService(
            transport,
            delayAsync: (ms, _) => { delays.Add(ms); return Task.CompletedTask; });

        Assert.True(await service.SetFansAsync(FanProfile.Auto));
        Assert.Empty(transport.GamingMethodReadCalls);
        Assert.Empty(delays);
        Assert.Single(transport.GamingInvocations);

        // Also when TryGetClassMethods fails (class missing from ClassMethods), never calls ReadGamingMethod.
        var missingClassTransport = new FakeAcerWmiTransport();
        var missingClassService = new AcerFanTelemetryService(
            missingClassTransport,
            delayAsync: (ms, _) => { delays.Add(ms); return Task.CompletedTask; });

        Assert.True(await missingClassService.SetFansAsync(FanProfile.Auto));
        Assert.Empty(missingClassTransport.GamingMethodReadCalls);
        Assert.Empty(delays);
    }

    [Fact]
    public async Task FanTelemetry_SetFansAsync_Auto_ConfirmedReadback_WritesOnceAndDelaysOutsideGate()
    {
        var transport = new FakeAcerWmiTransport();
        transport.ClassMethods[AcerWmiProtocol.GamingClass] =
        [
            AcerWmiProtocol.SetGamingFanBehavior,
            AcerWmiProtocol.GetGamingFanBehavior
        ];
        transport.GamingMethodReads[(AcerWmiProtocol.GetGamingFanBehavior, AcerWmiProtocol.FanBehaviorQueryAll)] = 0x4100UL;

        var delays = new List<int>();
        var service = new AcerFanTelemetryService(
            transport,
            delayAsync: (ms, _) =>
            {
                Assert.False(transport.IsInsideExecuteLocked);
                delays.Add(ms);
                return Task.CompletedTask;
            });

        var ok = await service.SetFansAsync(FanProfile.Auto);

        Assert.True(ok);
        Assert.Equal(
            new[] { (AcerWmiProtocol.SetGamingFanBehavior, AcerWmiProtocol.FanBehaviorAuto) },
            transport.GamingInvocations);
        Assert.Equal(
            new[] { (AcerWmiProtocol.GetGamingFanBehavior, AcerWmiProtocol.FanBehaviorQueryAll, false) },
            transport.GamingMethodReadCalls);
        Assert.Equal(new[] { AcerFanTelemetryService.AutoReadbackSettleMs }, delays);
    }

    [Fact]
    public async Task FanTelemetry_SetFansAsync_Auto_QueryAllNonZeroStatus_FallsBackToCpuAndGpuNeverZero()
    {
        var transport = new FakeAcerWmiTransport();
        transport.ClassMethods[AcerWmiProtocol.GamingClass] = [AcerWmiProtocol.GetGamingFanBehavior];
        transport.GamingMethodReads[(AcerWmiProtocol.GetGamingFanBehavior, AcerWmiProtocol.FanBehaviorQueryAll)] = 0x0001UL;
        transport.GamingMethodReads[(AcerWmiProtocol.GetGamingFanBehavior, AcerWmiProtocol.FanBehaviorQueryCpu)] = 0x0100UL;

        var service = new AcerFanTelemetryService(transport, delayAsync: (_, _) => Task.CompletedTask);

        var ok = await service.SetFansAsync(FanProfile.Auto);

        Assert.True(ok);
        Assert.Single(transport.GamingInvocations);
        Assert.Equal(
            new[]
            {
                (AcerWmiProtocol.GetGamingFanBehavior, AcerWmiProtocol.FanBehaviorQueryAll, false),
                (AcerWmiProtocol.GetGamingFanBehavior, AcerWmiProtocol.FanBehaviorQueryCpu, false),
                (AcerWmiProtocol.GetGamingFanBehavior, AcerWmiProtocol.FanBehaviorQueryGpu1, false),
                (AcerWmiProtocol.GetGamingFanBehavior, AcerWmiProtocol.FanBehaviorQueryGpuB, false),
                (AcerWmiProtocol.GetGamingFanBehavior, AcerWmiProtocol.FanBehaviorQueryGpuA, false)
            },
            transport.GamingMethodReadCalls);
        Assert.DoesNotContain(transport.GamingMethodReadCalls, call => call.Input == 0u);
    }

    [Fact]
    public async Task FanTelemetry_SetFansAsync_Auto_QueryAllRejected_GpuBConfirmedAuto_SkipsGpuAAndRetry()
    {
        var transport = new FakeAcerWmiTransport();
        transport.ClassMethods[AcerWmiProtocol.GamingClass] = [AcerWmiProtocol.GetGamingFanBehavior];
        transport.GamingMethodReads[(AcerWmiProtocol.GetGamingFanBehavior, AcerWmiProtocol.FanBehaviorQueryAll)] = 0x0001UL;
        transport.GamingMethodReads[(AcerWmiProtocol.GetGamingFanBehavior, AcerWmiProtocol.FanBehaviorQueryCpu)] = 0x0100UL;
        transport.GamingMethodReads[(AcerWmiProtocol.GetGamingFanBehavior, AcerWmiProtocol.FanBehaviorQueryGpuB)] = 0x4000UL;

        var service = new AcerFanTelemetryService(transport, delayAsync: (_, _) => Task.CompletedTask);

        var ok = await service.SetFansAsync(FanProfile.Auto);

        Assert.True(ok);
        Assert.Single(transport.GamingInvocations);
        Assert.Equal(
            new[]
            {
                (AcerWmiProtocol.GetGamingFanBehavior, AcerWmiProtocol.FanBehaviorQueryAll, false),
                (AcerWmiProtocol.GetGamingFanBehavior, AcerWmiProtocol.FanBehaviorQueryCpu, false),
                (AcerWmiProtocol.GetGamingFanBehavior, AcerWmiProtocol.FanBehaviorQueryGpu1, false),
                (AcerWmiProtocol.GetGamingFanBehavior, AcerWmiProtocol.FanBehaviorQueryGpuB, false)
            },
            transport.GamingMethodReadCalls);
    }

    [Fact]
    public async Task FanTelemetry_SetFansAsync_Auto_QueryAllRejected_GpuBUnrecognizedAndGpuAMax_RetriesAndRecovers()
    {
        var transport = new FakeAcerWmiTransport();
        transport.ClassMethods[AcerWmiProtocol.GamingClass] = [AcerWmiProtocol.GetGamingFanBehavior];
        int gpuAReads = 0;
        transport.GamingMethodReader = (_, input, _) => input switch
        {
            AcerWmiProtocol.FanBehaviorQueryAll => 0x0001UL,
            AcerWmiProtocol.FanBehaviorQueryCpu => 0x0100UL,
            AcerWmiProtocol.FanBehaviorQueryGpuB => 0x0001UL,
            AcerWmiProtocol.FanBehaviorQueryGpuA => Interlocked.Increment(ref gpuAReads) == 1 ? 0x0200UL : 0x0100UL,
            _ => null
        };

        var service = new AcerFanTelemetryService(transport, delayAsync: (_, _) => Task.CompletedTask);

        var ok = await service.SetFansAsync(FanProfile.Auto);

        Assert.True(ok);
        Assert.Equal(2, transport.GamingInvocations.Count);
        Assert.Equal(2, gpuAReads);
        Assert.DoesNotContain(transport.GamingMethodReadCalls, call => call.Input == 0u);
    }

    [Theory]
    [InlineData(0x0000UL)]
    [InlineData(null)]
    public async Task FanTelemetry_SetFansAsync_Auto_UnrecognizedReadback_SkipsRetryAndReturnsTrue(ulong? readbackRaw)
    {
        var transport = new FakeAcerWmiTransport();
        transport.ClassMethods[AcerWmiProtocol.GamingClass] = [AcerWmiProtocol.GetGamingFanBehavior];
        transport.GamingMethodReader = (_, _, _) => readbackRaw;

        var delays = new List<int>();
        var service = new AcerFanTelemetryService(
            transport,
            delayAsync: (ms, _) => { delays.Add(ms); return Task.CompletedTask; });

        var ok = await service.SetFansAsync(FanProfile.Auto);

        Assert.True(ok);
        Assert.Single(transport.GamingInvocations);
        Assert.Single(transport.GamingMethodReadCalls);
        Assert.Equal(new[] { AcerFanTelemetryService.AutoReadbackSettleMs }, delays);
    }

    [Fact]
    public async Task FanTelemetry_SetFansAsync_Auto_MismatchRetriesOnceAndRecoversToAuto()
    {
        var transport = new FakeAcerWmiTransport();
        transport.ClassMethods[AcerWmiProtocol.GamingClass] = [AcerWmiProtocol.GetGamingFanBehavior];
        int readCount = 0;
        transport.GamingMethodReader = (method, input, _) =>
        {
            Assert.Equal(AcerWmiProtocol.GetGamingFanBehavior, method);
            Assert.Equal(AcerWmiProtocol.FanBehaviorQueryAll, input);
            readCount++;
            return readCount == 1 ? 0x8200UL : 0x4100UL;
        };

        var delays = new List<int>();
        var service = new AcerFanTelemetryService(
            transport,
            delayAsync: (ms, _) =>
            {
                Assert.False(transport.IsInsideExecuteLocked);
                delays.Add(ms);
                return Task.CompletedTask;
            });

        var ok = await service.SetFansAsync(FanProfile.Auto);

        Assert.True(ok);
        Assert.Equal(2, transport.GamingInvocations.Count);
        Assert.All(transport.GamingInvocations, call =>
            Assert.Equal((AcerWmiProtocol.SetGamingFanBehavior, AcerWmiProtocol.FanBehaviorAuto), call));
        Assert.Equal(2, transport.GamingMethodReadCalls.Count);
        Assert.Equal(
            new[]
            {
                AcerFanTelemetryService.AutoReadbackSettleMs,
                AcerFanTelemetryService.AutoRetryDelayMs,
                AcerFanTelemetryService.AutoReadbackSettleMs
            },
            delays);
    }

    [Fact]
    public async Task FanTelemetry_SetFansAsync_Auto_PersistentMismatchCapsAtTwoWritesAndReturnsTrue()
    {
        var transport = new FakeAcerWmiTransport();
        transport.ClassMethods[AcerWmiProtocol.GamingClass] = [AcerWmiProtocol.GetGamingFanBehavior];
        transport.GamingMethodReads[(AcerWmiProtocol.GetGamingFanBehavior, AcerWmiProtocol.FanBehaviorQueryAll)] = 0xC300UL;

        var service = new AcerFanTelemetryService(transport, delayAsync: (_, _) => Task.CompletedTask);

        var ok = await service.SetFansAsync(FanProfile.Auto);

        Assert.True(ok);
        Assert.Equal(2, transport.GamingInvocations.Count);
        Assert.Equal(2, transport.GamingMethodReadCalls.Count);
    }

    [Fact]
    public async Task FanTelemetry_SetFansAsync_Auto_RetryWriteRejectedByFirmware_ReturnsFalseWithoutSecondReadback()
    {
        var transport = new FakeAcerWmiTransport();
        transport.ClassMethods[AcerWmiProtocol.GamingClass] = [AcerWmiProtocol.GetGamingFanBehavior];
        transport.GamingMethodReads[(AcerWmiProtocol.GetGamingFanBehavior, AcerWmiProtocol.FanBehaviorQueryAll)] = 0x8200UL;

        int writeAttempt = 0;
        transport.RawGamingTryInvoker = (_, _) =>
        {
            writeAttempt++;
            return writeAttempt == 1 ? (true, 0x0000UL) : (true, 0x00E1UL);
        };

        var service = new AcerFanTelemetryService(transport, delayAsync: (_, _) => Task.CompletedTask);

        var ok = await service.SetFansAsync(FanProfile.Auto);

        Assert.False(ok);
        Assert.Equal(2, transport.GamingInvocations.Count);
        Assert.Single(transport.GamingMethodReadCalls);
    }

    [Fact]
    public async Task FanTelemetry_SetFansAsync_Max_SkipsReadbackEvenWhenMethodPresent()
    {
        var transport = new FakeAcerWmiTransport();
        transport.ClassMethods[AcerWmiProtocol.GamingClass] = [AcerWmiProtocol.GetGamingFanBehavior];

        var delays = new List<int>();
        var service = new AcerFanTelemetryService(
            transport,
            delayAsync: (ms, _) => { delays.Add(ms); return Task.CompletedTask; });

        var ok = await service.SetFansAsync(FanProfile.Max);

        Assert.True(ok);
        Assert.Equal(
            new[] { (AcerWmiProtocol.SetGamingFanBehavior, AcerWmiProtocol.FanBehaviorMax) },
            transport.GamingInvocations);
        Assert.Empty(transport.GamingMethodReadCalls);
        Assert.Empty(delays);
    }

    [Theory]
    [InlineData(0x0100_0000UL, false)]               // status 0, byte 3 == 1 -> unlocked (WinLock OFF)
    [InlineData(0x0001_0000_0100_0000UL, false)]     // byte 6 (Overdrive) set + byte 3 == 1 -> unlocked
    [InlineData(0x0000_0000UL, true)]                // status 0, byte 3 == 0 -> locked (WinLock ON)
    [InlineData(0x0001_0000_0000_0000UL, true)]      // byte 6 (Overdrive) set + byte 3 == 0 -> locked
    public void DisplayMux_GetHardwareWinLock_DecodesInvertedPolarity(ulong rawPayload, bool expectedLocked)
    {
        Assert.Equal(24, AcerWmiProtocol.WinLockProfileByteShift);
        Assert.True(AcerWmiProtocol.TryDecodeHardwareWinLock(rawPayload, out var decoded));
        Assert.Equal(expectedLocked, decoded);

        var transport = new FakeAcerWmiTransport();
        transport.GamingMethodReads[(AcerWmiProtocol.GetGamingProfile, AcerWmiProtocol.ProfileQuery)] = rawPayload;
        var service = new AcerDisplayMuxWmiService(transport);

        Assert.Equal(expectedLocked, service.GetHardwareWinLock());
        Assert.Equal(
            new[] { (AcerWmiProtocol.GetGamingProfile, AcerWmiProtocol.ProfileQuery, false) },
            transport.GamingMethodReadCalls);
    }

    [Theory]
    [InlineData(0x0100_0001UL)]          // non-zero status low byte
    [InlineData(0x0000_0001UL)]          // non-zero status low byte
    [InlineData(0x0000_00E1UL)]          // firmware error status
    [InlineData(0x0200_0000UL)]          // byte 3 == 2 (unsupported)
    [InlineData(0xFF00_0000UL)]          // byte 3 == 0xFF (unsupported)
    [InlineData(0xFFFFFFFFUL)]           // error + 0xFF
    public void DisplayMux_GetHardwareWinLock_RejectsNonZeroStatusAndUnsupportedValues(ulong rawPayload)
    {
        Assert.False(AcerWmiProtocol.TryDecodeHardwareWinLock(rawPayload, out var decoded));
        Assert.False(decoded);

        var transport = new FakeAcerWmiTransport();
        transport.GamingMethodReads[(AcerWmiProtocol.GetGamingProfile, AcerWmiProtocol.ProfileQuery)] = rawPayload;
        var service = new AcerDisplayMuxWmiService(transport);

        Assert.Null(service.GetHardwareWinLock());
    }

    [Fact]
    public void DisplayMux_GetHardwareWinLock_WhenTransportReturnsNull_ReturnsNull()
    {
        var transport = new FakeAcerWmiTransport();
        var service = new AcerDisplayMuxWmiService(transport);

        Assert.Null(service.GetHardwareWinLock());
    }

    [Fact]
    public void DisplayMux_SetHardwareWinLock_EncodesInvertedPayloadAndChecksStatusByte()
    {
        Assert.Equal(0x0100_0002UL, AcerWmiProtocol.WinLockPayload(locked: false));
        Assert.Equal(0x0000_0002UL, AcerWmiProtocol.WinLockPayload(locked: true));

        var unlockPayload = AcerWmiProtocol.WinLockPayload(false);
        var lockPayload = AcerWmiProtocol.WinLockPayload(true);

        // Status 0 -> accepted
        var okTransport = new FakeAcerWmiTransport();
        okTransport.RawGamingInvocations[(AcerWmiProtocol.SetGamingProfile, unlockPayload)] = 0x0000UL;
        okTransport.RawGamingInvocations[(AcerWmiProtocol.SetGamingProfile, lockPayload)] = 0x0001_0000UL;
        var okService = new AcerDisplayMuxWmiService(okTransport);
        Assert.True(okService.SetHardwareWinLock(false));
        Assert.True(okService.SetHardwareWinLock(true));

        // Non-zero status byte or null -> rejected
        foreach (ulong? bad in new ulong?[] { 0x0001UL, 0x00FFUL, 0xFFFFFFFFUL, null })
        {
            var failTransport = new FakeAcerWmiTransport();
            if (bad.HasValue)
                failTransport.RawGamingInvocations[(AcerWmiProtocol.SetGamingProfile, unlockPayload)] = bad.Value;
            var failService = new AcerDisplayMuxWmiService(failTransport);
            Assert.False(failService.SetHardwareWinLock(false));
        }
    }

    [Theory]
    [InlineData(0x00UL << 48 | 0x1200UL, true, false)]
    [InlineData(0x01UL << 48 | 0x1200UL, true, true)]
    [InlineData(0xFFUL << 48 | 0x1200UL, false, false)]
    public void DisplayMux_GetLcdOverdrive_DecodesPayload(ulong rawPayload, bool expectedSupported, bool expectedOn)
    {
        var transport = new FakeAcerWmiTransport();
        transport.GamingMethodReads[(AcerWmiProtocol.GetGamingProfile, AcerWmiProtocol.ProfileQuery)] = rawPayload;

        var service = new AcerDisplayMuxWmiService(transport);

        var result = service.GetLcdOverdrive();

        Assert.NotNull(result);
        Assert.Equal((expectedSupported, expectedOn), result!.Value);
    }

    [Theory]
    [InlineData(0x0001_0000_0000_0001UL)]
    [InlineData(0x0000_0000_0000_0001UL)]
    [InlineData(0xFFFFFFFFUL)]
    [InlineData(0x0001_0000_0000_00E1UL)]
    public void GetLcdOverdrive_NonZeroStatusByte_ReturnsNull(ulong rawPayload)
    {
        var transport = new FakeAcerWmiTransport();
        transport.GamingMethodReads[(AcerWmiProtocol.GetGamingProfile, AcerWmiProtocol.ProfileQuery)] = rawPayload;

        var service = new AcerDisplayMuxWmiService(transport);

        Assert.Null(service.GetLcdOverdrive());
        Assert.False(AcerWmiProtocol.LcdOverdriveSupported(rawPayload));
        Assert.False(AcerWmiProtocol.LcdOverdriveOn(rawPayload));
    }

    [Fact]
    public void GpuMuxState_AutomaticDdsBit_SuppressesRebootMux()
    {
        // DDS-capable laptop advertising Automatic (bit 2 = 0x04) with stored mode 3 (Automatic)
        var ddsState = new GpuMuxState(Mask: 7, Mode: 3);
        Assert.True(ddsState.HasAutomaticDds);
        Assert.True(ddsState.Supported);
        Assert.True(ddsState.Automatic);
        Assert.False(ddsState.Supported && !ddsState.HasAutomaticDds);

        // ANV15-51 ZYQ reports Mask=7 but invalid Mode=0xFF -> Supported is false
        var anv15Zyq = new GpuMuxState(Mask: 7, Mode: 0xFF);
        Assert.True(anv15Zyq.HasAutomaticDds);
        Assert.False(anv15Zyq.Supported);
        Assert.False(anv15Zyq.Automatic);
        Assert.False(anv15Zyq.Supported && !anv15Zyq.HasAutomaticDds);

        // Reboot-based BIOS MUX without DDS bit (Mask=3, Mode=1 Hybrid) -> Supported and not suppressed
        var rebootMux = new GpuMuxState(Mask: 3, Mode: 1);
        Assert.False(rebootMux.HasAutomaticDds);
        Assert.True(rebootMux.Supported);
        Assert.False(rebootMux.Automatic);
        Assert.True(rebootMux.Supported && !rebootMux.HasAutomaticDds);
    }

    [Fact]
    public void DisplayMux_GetLcdOverdrive_WhenTransportReturnsNull_ReturnsNull()
    {
        var transport = new FakeAcerWmiTransport();
        var service = new AcerDisplayMuxWmiService(transport);

        Assert.Null(service.GetLcdOverdrive());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DisplayMux_SetLcdOverdrive_InvokesSetGamingProfileWithExpectedPayload(bool on)
    {
        var transport = new FakeAcerWmiTransport();
        transport.RawGamingInvocations[(AcerWmiProtocol.SetGamingProfile, AcerWmiProtocol.LcdOverdrivePayload(on))] = 0UL;
        var service = new AcerDisplayMuxWmiService(transport);

        var ok = service.SetLcdOverdrive(on);

        Assert.True(ok);
        var invocation = Assert.Single(transport.GamingInvocations);
        Assert.Equal(AcerWmiProtocol.SetGamingProfile, invocation.Method);
        Assert.Equal(AcerWmiProtocol.LcdOverdrivePayload(on), invocation.Input);
    }

    [Fact]
    public void SetLcdOverdrive_ChecksGmOutputStatusByte()
    {
        var payloadOn = AcerWmiProtocol.LcdOverdrivePayload(true);
        var payloadOff = AcerWmiProtocol.LcdOverdrivePayload(false);

        // Status byte == 0 -> accepted
        var okTransport = new FakeAcerWmiTransport();
        okTransport.RawGamingInvocations[(AcerWmiProtocol.SetGamingProfile, payloadOn)] = 0x0000UL;
        okTransport.RawGamingInvocations[(AcerWmiProtocol.SetGamingProfile, payloadOff)] = 0x0001_0000UL;
        var okService = new AcerDisplayMuxWmiService(okTransport);
        Assert.True(okService.SetLcdOverdrive(true));
        Assert.True(okService.SetLcdOverdrive(false));

        // Non-zero status byte (1, 0xFF, 0xFFFFFFFF) or null -> rejected
        ulong?[] failureOutputs = { 0x0001UL, 0x00FFUL, 0xFFFFFFFFUL, null };
        foreach (var failureOutput in failureOutputs)
        {
            var failTransport = new FakeAcerWmiTransport();
            if (failureOutput.HasValue)
                failTransport.RawGamingInvocations[(AcerWmiProtocol.SetGamingProfile, payloadOn)] = failureOutput.Value;

            var failService = new AcerDisplayMuxWmiService(failTransport);
            Assert.False(failService.SetLcdOverdrive(true));
            var call = Assert.Single(failTransport.GamingInvocations);
            Assert.Equal(AcerWmiProtocol.SetGamingProfile, call.Method);
            Assert.Equal(payloadOn, call.Input);
        }
    }

    [Fact]
    public void GetLcdOverdrive_RejectsStatusErrorAndNonBinaryByte6()
    {
        // Status error (low byte != 0) -> returns null
        ulong[] errorPayloads =
        {
            0x0001_0000_0000_0001UL,
            0x0000_0000_0000_00FFUL,
            0xFFFFFFFFUL
        };
        foreach (var raw in errorPayloads)
        {
            var transport = new FakeAcerWmiTransport();
            transport.GamingMethodReads[(AcerWmiProtocol.GetGamingProfile, AcerWmiProtocol.ProfileQuery)] = raw;
            var service = new AcerDisplayMuxWmiService(transport);

            Assert.Null(service.GetLcdOverdrive());
            Assert.False(AcerWmiProtocol.LcdOverdriveSupported(raw));
            Assert.False(AcerWmiProtocol.LcdOverdriveOn(raw));
        }

        // Status == 0, non-binary byte 6 (0x02, 0x03, 0xFE, 0xFF) -> (Supported: false, On: false) (Acer 1.2.2111.5)
        byte[] unsupportedByte6 = { 0x02, 0x03, 0xFE, 0xFF };
        foreach (var b6 in unsupportedByte6)
        {
            var raw = (ulong)b6 << 48;
            var transport = new FakeAcerWmiTransport();
            transport.GamingMethodReads[(AcerWmiProtocol.GetGamingProfile, AcerWmiProtocol.ProfileQuery)] = raw;
            var service = new AcerDisplayMuxWmiService(transport);

            var result = service.GetLcdOverdrive();
            Assert.NotNull(result);
            Assert.Equal((Supported: false, On: false), result!.Value);
            Assert.False(AcerWmiProtocol.LcdOverdriveSupported(raw));
            Assert.False(AcerWmiProtocol.LcdOverdriveOn(raw));
        }

        // Status == 0, binary byte 6 (0x00 / 0x01) -> supported off/on
        var supportedTransport = new FakeAcerWmiTransport();
        var supportedService = new AcerDisplayMuxWmiService(supportedTransport);

        supportedTransport.GamingMethodReads[(AcerWmiProtocol.GetGamingProfile, AcerWmiProtocol.ProfileQuery)] = 0x00UL << 48;
        Assert.Equal((Supported: true, On: false), supportedService.GetLcdOverdrive());

        supportedTransport.GamingMethodReads[(AcerWmiProtocol.GetGamingProfile, AcerWmiProtocol.ProfileQuery)] = 0x01UL << 48;
        Assert.Equal((Supported: true, On: true), supportedService.GetLcdOverdrive());
    }

    [Fact]
    public void BootSound_Codec_HandlesLegacyAnd296TwoBitTable()
    {
        // 1. Bijection for SMBIOS >= 2.96 2-bit table: [3, 0, 1, 2]
        var cases296 = new (bool Anim, bool Muted, ulong ExpectedVal)[]
        {
            (false, false, 3UL),
            (false, true, 0UL),
            (true, false, 1UL),
            (true, true, 2UL)
        };

        foreach (var (anim, muted, expectedVal) in cases296)
        {
            var payload = AcerWmiProtocol.BootSoundPayload(anim, muted, supportsMute: true);
            Assert.Equal((expectedVal << 8) | AcerWmiProtocol.BootSoundSetting, payload);

            var ok = AcerWmiProtocol.TryDecodeBootSound(expectedVal << 8, supportsMute: true, out var decodedAnim, out var decodedMuted);
            Assert.True(ok);
            Assert.Equal(anim, decodedAnim);
            Assert.Equal(muted, decodedMuted);
        }

        // 2. Legacy 1-bit mode (SMBIOS < 2.96)
        Assert.Equal(0x0006UL, AcerWmiProtocol.BootSoundPayload(animationEnabled: false, soundMuted: false, supportsMute: false));
        Assert.Equal(0x0006UL, AcerWmiProtocol.BootSoundPayload(animationEnabled: false, soundMuted: true, supportsMute: false));
        Assert.Equal(0x0106UL, AcerWmiProtocol.BootSoundPayload(animationEnabled: true, soundMuted: false, supportsMute: false));
        Assert.Equal(0x0106UL, AcerWmiProtocol.BootSoundPayload(animationEnabled: true, soundMuted: true, supportsMute: false));

        Assert.True(AcerWmiProtocol.TryDecodeBootSound(0x0000UL, supportsMute: false, out var legOffAnim, out var legOffMuted));
        Assert.False(legOffAnim);
        Assert.True(legOffMuted);

        Assert.True(AcerWmiProtocol.TryDecodeBootSound(0x0100UL, supportsMute: false, out var legOnAnim, out var legOnMuted));
        Assert.True(legOnAnim);
        Assert.False(legOnMuted);

        // 3. Rejects non-zero status byte and val >= 4
        ulong[] invalidOutputs = { 0x0001UL, 0x01FFUL, 0x0400UL, 0xFF00UL, 0x0001_0100UL };
        foreach (var raw in invalidOutputs)
        {
            Assert.False(AcerWmiProtocol.TryDecodeBootSound(raw, supportsMute: true, out _, out _));
            Assert.False(AcerWmiProtocol.TryDecodeBootSound(raw, supportsMute: false, out _, out _));
        }

        // 4. Service GetBootSound / SetBootSound integration with gmOutput status validation
        var transport = new FakeAcerWmiTransport();
        var service = new AcerDisplayMuxWmiService(transport);

        transport.RawGamingInvocations[(AcerWmiProtocol.GetGamingMiscSetting, AcerWmiProtocol.BootSoundSetting)] = 0x0200UL;
        Assert.Equal((AnimationEnabled: true, SoundMuted: true), service.GetBootSound(supportsMute: true));

        transport.RawGamingInvocations[(AcerWmiProtocol.GetGamingMiscSetting, AcerWmiProtocol.BootSoundSetting)] = 0x0400UL;
        Assert.Null(service.GetBootSound(supportsMute: true));

        transport.RawGamingInvocations[(AcerWmiProtocol.GetGamingMiscSetting, AcerWmiProtocol.BootSoundSetting)] = 0x0101UL;
        Assert.Null(service.GetBootSound(supportsMute: true));

        var writePayload = AcerWmiProtocol.BootSoundPayload(animationEnabled: true, soundMuted: true, supportsMute: true);
        transport.RawGamingInvocations[(AcerWmiProtocol.SetGamingMiscSetting, writePayload)] = 0x0000UL;
        Assert.True(service.SetBootSound(animationEnabled: true, soundMuted: true, supportsMute: true));

        transport.RawGamingInvocations[(AcerWmiProtocol.SetGamingMiscSetting, writePayload)] = 0x0001UL;
        Assert.False(service.SetBootSound(animationEnabled: true, soundMuted: true, supportsMute: true));

        transport.RawGamingInvocations.Remove((AcerWmiProtocol.SetGamingMiscSetting, writePayload));
        Assert.False(service.SetBootSound(animationEnabled: true, soundMuted: true, supportsMute: true));
    }

    [Fact]
    public void AcerSmbios_ParsesGamingVersionMajorMinor_ForBootSoundSwitch()
    {
        static byte[] BuildType0xAc(byte major, byte minor) => new byte[]
        {
            0xAC, 0x06, 0x00, 0x00,
            major, minor,
            0x00, 0x00,
            0x7F, 0x04, 0x00, 0x00, 0x00, 0x00
        };

        var v295 = AcerSmbios.Parse(BuildType0xAc(0x02, 0x5F));
        Assert.Equal((byte)2, v295.GamingVersionMajor);
        Assert.Equal((byte)0x5F, v295.GamingVersionMinor);
        Assert.False(v295.SupportsBootSoundMute);

        var v296 = AcerSmbios.Parse(BuildType0xAc(0x02, 0x60));
        Assert.Equal((byte)2, v296.GamingVersionMajor);
        Assert.Equal((byte)0x60, v296.GamingVersionMinor);
        Assert.True(v296.SupportsBootSoundMute);

        var v300 = AcerSmbios.Parse(BuildType0xAc(0x03, 0x00));
        Assert.Equal((byte)3, v300.GamingVersionMajor);
        Assert.Equal((byte)0x00, v300.GamingVersionMinor);
        Assert.True(v300.SupportsBootSoundMute);

        // Truncated Type 0xAC (formatted length < 6) must not parse version bytes or enable mute switch
        var truncated = AcerSmbios.Parse(new byte[]
        {
            0xAC, 0x05, 0x00, 0x00, 0x03,
            0x00, 0x00,
            0x7F, 0x04, 0x00, 0x00, 0x00, 0x00
        });
        Assert.Null(truncated.GamingVersionMajor);
        Assert.Null(truncated.GamingVersionMinor);
        Assert.False(truncated.SupportsBootSoundMute);

        Assert.False(AcerSmbios.Empty.SupportsBootSoundMute);
    }

    [Fact]
    public async Task DisplayMux_ReadGpuMuxAsync_ValidZeroStatusLowBytes_ReturnsMaskAndMode()
    {
        var transport = new FakeAcerWmiTransport();
        transport.RawGamingInvocations[(AcerWmiProtocol.GetGamingMiscSetting, AcerWmiProtocol.GpuMuxSupportSetting)] = 0x0007_00UL;
        transport.RawGamingInvocations[(AcerWmiProtocol.GetGamingMiscSetting, AcerWmiProtocol.GpuMuxSetting)] = 0x0002_00UL;

        var service = new AcerDisplayMuxWmiService(transport);

        var result = await service.ReadGpuMuxAsync();

        Assert.Equal((Mask: (byte)7, Mode: (byte)2), result);
    }

    [Theory]
    [InlineData(0x0007_01UL, 0x0002_00UL)]
    [InlineData(0x0007_00UL, 0x0002_03UL)]
    [InlineData(null, 0x0002_00UL)]
    [InlineData(0x0007_00UL, null)]
    public async Task DisplayMux_ReadGpuMuxAsync_NonZeroLowByteOrNull_ReturnsNull(ulong? maskRaw, ulong? modeRaw)
    {
        var transport = new FakeAcerWmiTransport();
        transport.RawGamingInvocations[(AcerWmiProtocol.GetGamingMiscSetting, AcerWmiProtocol.GpuMuxSupportSetting)] = maskRaw;
        transport.RawGamingInvocations[(AcerWmiProtocol.GetGamingMiscSetting, AcerWmiProtocol.GpuMuxSetting)] = modeRaw;

        var service = new AcerDisplayMuxWmiService(transport);

        var result = await service.ReadGpuMuxAsync();

        Assert.Null(result);
    }

    [Theory]
    [InlineData(0x0000UL, (byte)2, true, (byte)0)]
    [InlineData(0x0008UL, (byte)3, true, (byte)8)]
    [InlineData(0x0001UL, (byte)1, false, (byte)1)]
    public async Task DisplayMux_SetGpuMuxAsync_InterpretsFirmwareStatusAndReadsBackStoredMode(
        ulong writeResponse,
        byte readBackMode,
        bool expectedOk,
        byte expectedStatus)
    {
        const byte requestedMode = 2;
        var transport = new FakeAcerWmiTransport();
        transport.RawGamingInvocations[(AcerWmiProtocol.SetGamingMiscSetting, AcerWmiProtocol.GpuMuxPayload(requestedMode))] = writeResponse;
        transport.RawGamingInvocations[(AcerWmiProtocol.GetGamingMiscSetting, AcerWmiProtocol.GpuMuxSetting)] = (ulong)readBackMode << 8;

        var service = new AcerDisplayMuxWmiService(transport);

        var result = await service.SetGpuMuxAsync(requestedMode);

        Assert.Equal((expectedOk, expectedStatus, readBackMode), result);
    }

    [Fact]
    public async Task DisplayMux_SetGpuMuxAsync_WhenTransportReturnsNull_ReturnsFailureStatus0xFF()
    {
        var transport = new FakeAcerWmiTransport();
        var service = new AcerDisplayMuxWmiService(transport);

        var result = await service.SetGpuMuxAsync(2);

        Assert.Equal((false, (byte)0xFF, (byte)0), result);
    }

    [Fact]
    public void Battery_GetUsbCharging_DecodesValidAndUnrecognizedPayloads()
    {
        var transport = new FakeAcerWmiTransport();
        var service = new AcerBatteryWmiService(transport);

        transport.ActionReadValues[AcerWmiProtocol.UsbChargingQuery] =
            ((ulong)AcerWmiProtocol.UsbChargingOn << 8) | (20UL << 16);
        Assert.Equal(new UsbChargingState(On: true, Floor: 20), service.GetUsbCharging());

        transport.ActionReadValues[AcerWmiProtocol.UsbChargingQuery] =
            ((ulong)AcerWmiProtocol.UsbChargingOff << 8) | (10UL << 16);
        Assert.Equal(new UsbChargingState(On: false, Floor: 10), service.GetUsbCharging());

        transport.ActionReadValues[AcerWmiProtocol.UsbChargingQuery] =
            ((ulong)AcerWmiProtocol.UsbChargingOff << 8) | (0UL << 16);
        Assert.Equal(new UsbChargingState(On: false, Floor: null), service.GetUsbCharging());

        transport.ActionReadValues[AcerWmiProtocol.UsbChargingQuery] =
            (0x00UL << 8) | (20UL << 16);
        Assert.Null(service.GetUsbCharging());

        transport.ActionReadValues[AcerWmiProtocol.UsbChargingQuery] =
            (0xFFUL << 8) | (20UL << 16);
        Assert.Null(service.GetUsbCharging());

        transport.ActionReadValues.Remove(AcerWmiProtocol.UsbChargingQuery);
        Assert.Null(service.GetUsbCharging());
    }

    [Fact]
    public void ParseBatteryHealthStatus_Rejects0xFFList_RequiresExactStatus1_AndDecodes16BitLeReturn()
    {
        // 1. uReturn = {0x00, 0x01} -> little-endian uint16 0x0100 (256), MUST fail (not 0!)
        Assert.Equal(0x0100, BatteryCalibrationManager.ParseReturnCode(new byte[] { 0x00, 0x01 }));
        Assert.Equal(0x0205, BatteryCalibrationManager.ParseReturnCode(new byte[] { 0x05, 0x02 }));
        Assert.Equal(0x07, BatteryCalibrationManager.ParseReturnCode(new byte[] { 0x07 }));
        Assert.Equal(0, BatteryCalibrationManager.ParseReturnCode(Array.Empty<byte>()));

        var highByteErr = BatteryCalibrationManager.ParseBatteryHealthStatus(
            rawReturn: new byte[] { 0x00, 0x01 },
            rawList: (byte)0x03,
            rawStatus: new byte[] { 0x01, 0x01, 0, 0, 0 });
        Assert.False(highByteErr.ProbeSucceeded);
        Assert.False(highByteErr.Limit80Supported);
        Assert.False(highByteErr.Limit80Active);
        Assert.False(highByteErr.CalibrationSupported);
        Assert.False(highByteErr.CalibrationRunning);

        // 2. uFunctionList == 0xFF (and null) -> MUST reject as ProbeSucceeded == false, all flags false
        var list0xFF = BatteryCalibrationManager.ParseBatteryHealthStatus(
            rawReturn: new byte[] { 0x00, 0x00 },
            rawList: (byte)0xFF,
            rawStatus: new byte[] { 0x01, 0x01, 0, 0, 0 });
        Assert.False(list0xFF.ProbeSucceeded);
        Assert.False(list0xFF.Limit80Supported);
        Assert.False(list0xFF.Limit80Active);
        Assert.False(list0xFF.CalibrationSupported);
        Assert.False(list0xFF.CalibrationRunning);

        var nullList = BatteryCalibrationManager.ParseBatteryHealthStatus(
            rawReturn: new byte[] { 0x00, 0x00 },
            rawList: null,
            rawStatus: new byte[] { 0x01, 0x01 });
        Assert.False(nullList.ProbeSucceeded);
        Assert.False(nullList.Limit80Supported);
        Assert.False(nullList.CalibrationSupported);

        // 3. uFunctionStatus slots must equal 1 strictly (0xFF / 0x02 are NOT active)
        var nonOneStatus = BatteryCalibrationManager.ParseBatteryHealthStatus(
            rawReturn: new byte[] { 0x00, 0x00 },
            rawList: (byte)0x03,
            rawStatus: new byte[] { 0xFF, 0x02, 0xFF });
        Assert.True(nonOneStatus.ProbeSucceeded);
        Assert.True(nonOneStatus.Limit80Supported);
        Assert.False(nonOneStatus.Limit80Active);
        Assert.True(nonOneStatus.CalibrationSupported);
        Assert.False(nonOneStatus.CalibrationRunning);

        // 4. Exact status[0] == 1 and status[1] == 1 -> both active
        var exactOnes = BatteryCalibrationManager.ParseBatteryHealthStatus(
            rawReturn: new byte[] { 0x00, 0x00 },
            rawList: (byte)0x03,
            rawStatus: new byte[] { 0x01, 0x01, 0x00 });
        Assert.True(exactOnes.ProbeSucceeded);
        Assert.True(exactOnes.Limit80Supported);
        Assert.True(exactOnes.Limit80Active);
        Assert.True(exactOnes.CalibrationSupported);
        Assert.True(exactOnes.CalibrationRunning);

        // 5. AcerBatteryWmiService rejects 0xFF list even if transport returns raw 0xFF
        var transport = new FakeAcerWmiTransport
        {
            BatteryHealthStatusRaw = new BatteryCalibrationStatusRaw(0xFF, new byte[] { 0x01, 0x01 })
        };
        var service = new AcerBatteryWmiService(transport);
        var svcStatus = service.GetBatteryHealthControlStatus();
        Assert.NotNull(svcStatus);
        Assert.False(svcStatus!.Value.ProbeSucceeded);
        Assert.False(svcStatus.Value.Limit80Supported);
        Assert.False(svcStatus.Value.CalibrationSupported);
        Assert.Null(service.GetBatteryCalibration());
    }

    [Fact]
    public void GetUsbCharging_And_SetUsbCharging_RejectNonZeroLowStatusByte()
    {
        var transport = new FakeAcerWmiTransport();
        var service = new AcerBatteryWmiService(transport);

        // GetFunction(0x04) with non-zero byte 0 MUST return null even when byte 1 is 0x0F and byte 2 is 20
        foreach (ulong badStatus in new[] { 0x01UL, 0x04UL, 0xE5UL, 0xFFUL })
        {
            transport.ActionReadValues[AcerWmiProtocol.UsbChargingQuery] =
                badStatus | ((ulong)AcerWmiProtocol.UsbChargingOn << 8) | (20UL << 16);
            Assert.Null(service.GetUsbCharging());
        }

        // Valid status byte 0 -> decoded cleanly
        transport.ActionReadValues[AcerWmiProtocol.UsbChargingQuery] =
            ((ulong)AcerWmiProtocol.UsbChargingOn << 8) | (20UL << 16);
        Assert.Equal(new UsbChargingState(On: true, Floor: 20), service.GetUsbCharging());

        // AcerWmiTransport.IsActionWriteOutputSuccess enforces (uiOutput & 0xFF) == 0
        Assert.True(AcerWmiTransport.IsActionWriteOutputSuccess(null, out var nullOut));
        Assert.Equal(0UL, nullOut);
        Assert.True(AcerWmiTransport.IsActionWriteOutputSuccess(0UL, out var zeroOut));
        Assert.Equal(0UL, zeroOut);
        Assert.True(AcerWmiTransport.IsActionWriteOutputSuccess(0x140F00UL, out var okUpperOut));
        Assert.Equal(0x140F00UL, okUpperOut);

        Assert.False(AcerWmiTransport.IsActionWriteOutputSuccess(0x01UL, out var err1));
        Assert.Equal(0x01UL, err1);
        Assert.False(AcerWmiTransport.IsActionWriteOutputSuccess(0x140FE5UL, out var errE5));
        Assert.Equal(0x140FE5UL, errE5);

        // SetUsbCharging propagates rejection when SetFunction uiOutput has non-zero low byte
        ulong simulatedWriteOutput = 0x140F01UL;
        transport.ActionWriter = _ => AcerWmiTransport.IsActionWriteOutputSuccess(simulatedWriteOutput, out _);
        Assert.False(service.SetUsbCharging(true, 20));

        simulatedWriteOutput = 0x140F00UL;
        Assert.True(service.SetUsbCharging(true, 20));
    }

    [Theory]
    [InlineData(true, 10)]
    [InlineData(true, 20)]
    [InlineData(true, 30)]
    [InlineData(false, 10)]
    [InlineData(false, 20)]
    [InlineData(false, 30)]
    public void Battery_SetUsbCharging_ValidFloors_WritesPayloadAndReturnsTrue(bool on, int floor)
    {
        var transport = new FakeAcerWmiTransport();
        var service = new AcerBatteryWmiService(transport);

        var ok = service.SetUsbCharging(on, floor);

        Assert.True(ok);
        var written = Assert.Single(transport.ActionWrites);
        Assert.Equal(AcerWmiProtocol.UsbChargingPayload(on, floor), written);
    }

    [Theory]
    [InlineData(true, 50)]
    [InlineData(false, 50)]
    [InlineData(true, 0)]
    [InlineData(false, 0)]
    public void Battery_SetUsbCharging_InvalidFloors_ReturnsFalseWithoutWrites(bool on, int floor)
    {
        var transport = new FakeAcerWmiTransport();
        var service = new AcerBatteryWmiService(transport);

        var ok = service.SetUsbCharging(on, floor);

        Assert.False(ok);
        Assert.Empty(transport.ActionWrites);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PowerMode_SetCoolBoost_WhenSupported_WritesAndConfirmsReadBack(bool targetState)
    {
        var transport = new FakeAcerWmiTransport();
        var currentState = !targetState;
        transport.ActionReader = input =>
            input == AcerWmiProtocol.CoolBoostRead ? (currentState ? 1UL : 0UL) << 8 : null;
        transport.ActionWriter = cmd =>
        {
            if (cmd == AcerWmiProtocol.CoolBoostWrite(true)) currentState = true;
            else if (cmd == AcerWmiProtocol.CoolBoostWrite(false)) currentState = false;
            return true;
        };

        var caps = CreateCapabilities(AcerActionFunction.CoolBoost);
        var service = new AcerPowerModeService(transport, getCapabilities: () => caps);

        Assert.True(service.CoolBoostSupported);
        Assert.True(service.SetCoolBoost(targetState));
        Assert.Equal(targetState, service.GetCoolBoost());
        Assert.Equal(new[] { AcerWmiProtocol.CoolBoostWrite(targetState) }, transport.ActionWrites);
    }

    [Fact]
    public void PowerMode_SetCoolBoost_WhenFirmwareRefusesReadBack_ReturnsFalse()
    {
        var transport = new FakeAcerWmiTransport();
        transport.ActionReadValues[AcerWmiProtocol.CoolBoostRead] = 0UL; // Firmware stays false

        var caps = CreateCapabilities(AcerActionFunction.CoolBoost);
        var service = new AcerPowerModeService(transport, getCapabilities: () => caps);

        Assert.False(service.SetCoolBoost(true));
        Assert.Equal(new[] { AcerWmiProtocol.CoolBoostWrite(true) }, transport.ActionWrites);
    }

    [Theory]
    [InlineData((int)AcerActionFunction.OperatingMode)]
    [InlineData((int)AcerActionFunction.Unknown)]
    public void PowerMode_CoolBoost_WhenUnsupported_MakesZeroTransportCalls(int actionFunctionValue)
    {
        var transport = new FakeAcerWmiTransport();
        var caps = CreateCapabilities((AcerActionFunction)actionFunctionValue);
        var service = new AcerPowerModeService(transport, getCapabilities: () => caps);

        Assert.False(service.CoolBoostSupported);
        Assert.Null(service.GetCoolBoost());
        Assert.False(service.SetCoolBoost(true));
        Assert.Empty(transport.ActionReads);
        Assert.Empty(transport.ActionWrites);
    }

    [Fact]
    public void PowerMode_SetPowerModeViaWmi_RequiresBalancedReset_WritesBalancedThenPerformance()
    {
        var transport = new FakeAcerWmiTransport();
        var caps = CreateCapabilities(AcerActionFunction.Unknown);
        var service = new AcerPowerModeService(transport, getCapabilities: () => caps);
        var model = new AcerModelProfile("TestReset", RequiresBalancedModeReset: true);

        var ok = service.SetPowerModeViaWmi(PowerProfile.Performance, model);

        Assert.True(ok);
        Assert.Equal(
            new[]
            {
                (AcerWmiProtocol.SetGamingMiscSetting, AcerWmiProtocol.PowerModePayload(PowerProfile.Balanced)),
                (AcerWmiProtocol.SetGamingMiscSetting, AcerWmiProtocol.PowerModePayload(PowerProfile.Performance))
            },
            transport.GamingInvocations);
    }

    [Fact]
    public void PowerMode_SetPowerModeViaWmi_RequiresBalancedReset_AbortsAfterOneWriteIfResetFails()
    {
        var transport = new FakeAcerWmiTransport();
        transport.GamingInvoker = (method, input) =>
            input != AcerWmiProtocol.PowerModePayload(PowerProfile.Balanced);

        var caps = CreateCapabilities(AcerActionFunction.Unknown);
        var service = new AcerPowerModeService(transport, getCapabilities: () => caps);
        var model = new AcerModelProfile("TestReset", RequiresBalancedModeReset: true);

        var ok = service.SetPowerModeViaWmi(PowerProfile.Performance, model);

        Assert.False(ok);
        var write = Assert.Single(transport.GamingInvocations);
        Assert.Equal((AcerWmiProtocol.SetGamingMiscSetting, AcerWmiProtocol.PowerModePayload(PowerProfile.Balanced)), write);
    }

    [Fact]
    public void PowerMode_SetPowerModeViaWmi_RequiresBalancedReset_TargetBalanced_WritesOnce()
    {
        var transport = new FakeAcerWmiTransport();
        var caps = CreateCapabilities(AcerActionFunction.Unknown);
        var service = new AcerPowerModeService(transport, getCapabilities: () => caps);
        var model = new AcerModelProfile("TestReset", RequiresBalancedModeReset: true);

        var ok = service.SetPowerModeViaWmi(PowerProfile.Balanced, model);

        Assert.True(ok);
        var write = Assert.Single(transport.GamingInvocations);
        Assert.Equal((AcerWmiProtocol.SetGamingMiscSetting, AcerWmiProtocol.PowerModePayload(PowerProfile.Balanced)), write);
    }

    [Fact]
    public void PowerMode_SetPowerModeViaWmi_NoBalancedReset_WritesTargetOnce()
    {
        var transport = new FakeAcerWmiTransport();
        var caps = CreateCapabilities(AcerActionFunction.Unknown);
        var service = new AcerPowerModeService(transport, getCapabilities: () => caps);
        var model = new AcerModelProfile("TestDirect", RequiresBalancedModeReset: false);

        var ok = service.SetPowerModeViaWmi(PowerProfile.Performance, model);

        Assert.True(ok);
        var write = Assert.Single(transport.GamingInvocations);
        Assert.Equal((AcerWmiProtocol.SetGamingMiscSetting, AcerWmiProtocol.PowerModePayload(PowerProfile.Performance)), write);
    }

    [Fact]
    public async Task SetPowerModeAsync_EcHidFailure_DoesNotFallThroughToWmi0x0B()
    {
        var transport = new FakeAcerWmiTransport();
        var ecHid = new EcHidInfo(
            DevicePath: @"\\?\hid#vid_1025&pid_174b",
            VendorId: 0x1025,
            ProductId: 0x174B,
            UsagePage: 0xFF05,
            Usage: 0x0001,
            FeatureLength: 65,
            Version: "0.6",
            Capability: 4,
            Modes: new[] { PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Performance, PowerProfile.Turbo },
            BatteryBoost: 1,
            Adapter: 1,
            OverclockProfiles: 4,
            ModeLimit: 0,
            UsbCAdapter: 0);

        var caps = new AcerCapabilities(
            Manufacturer: "Acer",
            Model: "Nitro AN16S-61",
            BiosVersion: "V1.05",
            Smbios: AcerSmbios.Empty,
            Wmi: new AcerWmiSurface(
                GamingClassPresent: true,
                ActionClassPresent: true,
                GamingMethods: new[] { AcerWmiProtocol.GetGamingMiscSetting, AcerWmiProtocol.SetGamingMiscSetting },
                SupportedProfiles: new[] { PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Performance, PowerProfile.Turbo },
                ActionFunction: AcerActionFunction.Unknown),
            EcHid: ecHid,
            Profile: AcerModelProfile.Unknown);

        Assert.Equal(PowerModeChannel.EcHid, caps.PowerModeChannel);

        int ecHidAttempts = 0;
        int invalidateCalls = 0;
        var service = new AcerPowerModeService(
            transport,
            getCapabilities: () => caps,
            invalidateCapabilities: () => invalidateCalls++,
            settleSleep: _ => { },
            setPowerModeViaEcHid: (_, _) =>
            {
                ecHidAttempts++;
                return false;
            });

        var applied = await service.SetPowerModeAsync(PowerProfile.Performance);

        Assert.False(applied);
        Assert.Equal(1, ecHidAttempts);
        Assert.Empty(transport.GamingInvocations);
        Assert.Equal(0, invalidateCalls);
    }

    [Fact]
    public async Task SetPowerModeAsync_ActionFunction7_DoesNotInvokeWmi0x0B()
    {
        var transport = new FakeAcerWmiTransport();
        var caps = new AcerCapabilities(
            Manufacturer: "Acer",
            Model: "Predator PHN16-73",
            BiosVersion: "V1.00",
            Smbios: AcerSmbios.Empty,
            Wmi: new AcerWmiSurface(
                GamingClassPresent: true,
                ActionClassPresent: true,
                GamingMethods: new[] { AcerWmiProtocol.GetGamingMiscSetting, AcerWmiProtocol.SetGamingMiscSetting },
                SupportedProfiles: Array.Empty<PowerProfile>(),
                ActionFunction: AcerActionFunction.OperatingMode),
            EcHid: null,
            Profile: AcerModelProfile.Unknown);

        Assert.Equal(PowerModeChannel.ActionFunction7, caps.PowerModeChannel);

        var service = new AcerPowerModeService(
            transport,
            getCapabilities: () => caps,
            settleSleep: _ => { });

        var applied = await service.SetPowerModeAsync(PowerProfile.Performance);

        Assert.False(applied);
        Assert.Empty(transport.GamingInvocations);
    }

    [Fact]
    public void WmiPowerLimit_TwoAcSupport_ChecksBit9_OtherwiseBit8_AndBatteryBoostByte5()
    {
        // 1. SMBIOS Type 0xAC record 0x0E parsing: AcSupport = val & 0x0F, TwoAcSupport = bit 1, PdSupport = bits 2..3
        static byte[] BuildSmbios0xAc(ushort? record0x0EValue)
        {
            if (record0x0EValue is { } val)
            {
                return new byte[]
                {
                    0xAC, 0x09, 0x00, 0x00, // type 0xAC, formatted length 9, handle 0
                    0x02, 0x5B,             // gaming version 2.91
                    0x0E, (byte)(val & 0xFF), (byte)(val >> 8),
                    0x00, 0x00,             // double-NUL string terminator
                    0x7F, 0x04, 0x00, 0x00, 0x00, 0x00
                };
            }

            return new byte[]
            {
                0xAC, 0x06, 0x00, 0x00,
                0x02, 0x53,
                0x00, 0x00,
                0x7F, 0x04, 0x00, 0x00, 0x00, 0x00
            };
        }

        var smbiosAbsent = AcerSmbios.Parse(BuildSmbios0xAc(null));
        Assert.Null(smbiosAbsent.AcSupport);
        Assert.False(smbiosAbsent.TwoAcSupport);
        Assert.False(smbiosAbsent.PdSupport);

        var smbiosTwoAcOnly = AcerSmbios.Parse(BuildSmbios0xAc(0x0002));
        Assert.Equal((byte)0x02, smbiosTwoAcOnly.AcSupport);
        Assert.True(smbiosTwoAcOnly.TwoAcSupport);
        Assert.False(smbiosTwoAcOnly.PdSupport);

        var smbiosPdOnly = AcerSmbios.Parse(BuildSmbios0xAc(0x0004));
        Assert.Equal((byte)0x04, smbiosPdOnly.AcSupport);
        Assert.False(smbiosPdOnly.TwoAcSupport);
        Assert.True(smbiosPdOnly.PdSupport);

        var smbiosBoth = AcerSmbios.Parse(BuildSmbios0xAc(0x001E)); // high nibble masked off -> 0x0E
        Assert.Equal((byte)0x0E, smbiosBoth.AcSupport);
        Assert.True(smbiosBoth.TwoAcSupport);
        Assert.True(smbiosBoth.PdSupport);

        // 2. APGeAction(0x0A) decoding: bit 9 when TwoAcSupport==true, bit 8 when false, status byte == 0 required
        Assert.True(AcerWmiProtocol.TryDecodeApGeAcStatus(0x0100UL, twoAcSupport: true, out var weakOnTwoAc, out var status01));
        Assert.False(weakOnTwoAc);
        Assert.Equal((byte)0x01, status01);

        Assert.True(AcerWmiProtocol.TryDecodeApGeAcStatus(0x0100UL, twoAcSupport: false, out var okOnSingleAc, out _));
        Assert.True(okOnSingleAc);

        Assert.True(AcerWmiProtocol.TryDecodeApGeAcStatus(0x0200UL, twoAcSupport: true, out var barrelOnTwoAc, out var status02));
        Assert.True(barrelOnTwoAc);
        Assert.Equal((byte)0x02, status02);

        Assert.True(AcerWmiProtocol.TryDecodeApGeAcStatus(0x0200UL, twoAcSupport: false, out var bit8ZeroOnSingleAc, out _));
        Assert.False(bit8ZeroOnSingleAc);

        Assert.True(AcerWmiProtocol.TryDecodeApGeAcStatus(0x0300UL, twoAcSupport: true, out var bothBitsSet, out var status03));
        Assert.True(bothBitsSet);
        Assert.Equal((byte)0x03, status03);

        Assert.False(AcerWmiProtocol.TryDecodeApGeAcStatus(0x0301UL, twoAcSupport: true, out _, out _));

        // 3. GetGamingSysInfo(0x02) Battery Boost decoding: status byte == 0 required, byte 5 == 1 -> ready
        Assert.True(AcerWmiProtocol.TryDecodeBatteryBoost(1UL << 40, out var boostOn));
        Assert.True(boostOn);

        Assert.True(AcerWmiProtocol.TryDecodeBatteryBoost(0UL, out var boostOff));
        Assert.False(boostOff);

        Assert.False(AcerWmiProtocol.TryDecodeBatteryBoost((1UL << 40) | 1UL, out _));

        // 4. WMI soft-gating in AcerCapabilities.IsPowerLimitedOnAc (zero regressions on legacy BIOS)
        var wmiSurface = new AcerWmiSurface(
            GamingClassPresent: true,
            ActionClassPresent: true,
            GamingMethods: new[] { AcerWmiProtocol.GetGamingMiscSetting, AcerWmiProtocol.SetGamingMiscSetting, AcerWmiProtocol.GetGamingSysInfo },
            SupportedProfiles: new[] { PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Performance, PowerProfile.Turbo },
            ActionFunction: AcerActionFunction.Unknown);

        // Legacy BIOS without SMBIOS 0x0E returning all-zeros must NOT falsely lock out Performance/Turbo
        var legacyTransport = new FakeAcerWmiTransport();
        legacyTransport.ActionReadValues[AcerWmiProtocol.ActionFunctionAcStatus] = 0x0000UL;
        legacyTransport.GamingMethodReads[(AcerWmiProtocol.GetGamingSysInfo, AcerWmiProtocol.SysInfoBatteryBoost)] = 0x0000UL;
        var legacyLimits = AcerCapabilitiesProvider.ReadWmiPowerLimits(legacyTransport, smbiosAbsent);
        var legacyCaps = new AcerCapabilities("Acer", "Nitro AN515-55", "V1.00", smbiosAbsent, wmiSurface, null, AcerModelProfile.Unknown, WmiPowerLimits: legacyLimits);
        Assert.Null(legacyLimits.BatteryBoostReady);
        Assert.False(legacyCaps.IsPowerLimitedOnAc);
        Assert.Contains(PowerProfile.Turbo, legacyCaps.AllowedModes(isOnline: true));

        // Modern TwoAcSupport BIOS with weak USB-C PD (statusByte 0x01: bit 0=1, bit 1=0) -> limited on AC
        var modernTransport = new FakeAcerWmiTransport();
        modernTransport.ActionReadValues[AcerWmiProtocol.ActionFunctionAcStatus] = 0x0100UL;
        modernTransport.GamingMethodReads[(AcerWmiProtocol.GetGamingSysInfo, AcerWmiProtocol.SysInfoBatteryBoost)] = 1UL << 40;
        var weakPdLimits = AcerCapabilitiesProvider.ReadWmiPowerLimits(modernTransport, smbiosBoth);
        var weakPdCaps = new AcerCapabilities("Acer", "Nitro ANV16-41", "V1.10", smbiosBoth, wmiSurface, null, AcerModelProfile.Unknown, WmiPowerLimits: weakPdLimits);
        Assert.True(weakPdCaps.IsPowerLimitedOnAc);
        Assert.Equal(new[] { PowerProfile.Quiet, PowerProfile.Balanced }, weakPdCaps.AllowedModes(isOnline: true));

        // Modern TwoAcSupport BIOS with full barrel AC (statusByte 0x03) and BatteryBoost ready -> full modes
        modernTransport.ActionReadValues[AcerWmiProtocol.ActionFunctionAcStatus] = 0x0300UL;
        var fullAcLimits = AcerCapabilitiesProvider.ReadWmiPowerLimits(modernTransport, smbiosBoth);
        var fullAcCaps = weakPdCaps with { WmiPowerLimits = fullAcLimits };
        Assert.False(fullAcCaps.IsPowerLimitedOnAc);
        Assert.Equal(
            new[] { PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Performance, PowerProfile.Turbo },
            fullAcCaps.AllowedModes(isOnline: true));

        // Modern TwoAcSupport BIOS with full barrel AC but BatteryBoost=0 (raw 0 with SMBIOS 0x0E present) -> limited on AC
        modernTransport.GamingMethodReads[(AcerWmiProtocol.GetGamingSysInfo, AcerWmiProtocol.SysInfoBatteryBoost)] = 0UL;
        var lowBoostLimits = AcerCapabilitiesProvider.ReadWmiPowerLimits(modernTransport, smbiosBoth);
        var lowBoostCaps = fullAcCaps with { WmiPowerLimits = lowBoostLimits };
        Assert.Equal(false, lowBoostLimits.BatteryBoostReady);
        Assert.True(lowBoostCaps.IsPowerLimitedOnAc);
        Assert.Equal(new[] { PowerProfile.Quiet, PowerProfile.Balanced }, lowBoostCaps.AllowedModes(isOnline: true));
    }

    [Fact]
    public void KeyboardBacklight_SetWmiKeyboardBrightness_Target50_ForceNudgeTrue_Nudges25Sleeps60Writes50()
    {
        var (transport, service, sleeps) = CreateBacklightHarness(initialBrightness: 100, timeoutSeconds: 30);

        var ok = service.SetWmiKeyboardBrightness(50, verify: true, forceNudge: true);

        Assert.True(ok);
        Assert.Equal(2, transport.ActionWrites.Count);
        AssertBacklightCommand(transport.ActionWrites[0], expectedBrightness: 25, expectedTimeout: 30, expectedHotkey: TestHotkey);
        AssertBacklightCommand(transport.ActionWrites[1], expectedBrightness: 50, expectedTimeout: 30, expectedHotkey: TestHotkey);
        Assert.Equal(new[] { 60 }, sleeps);
    }

    [Fact]
    public void KeyboardBacklight_SetWmiKeyboardBrightness_Target0_ForceNudgeTrue_Nudges25Sleeps60Writes0()
    {
        var (transport, service, sleeps) = CreateBacklightHarness(initialBrightness: 75, timeoutSeconds: 30);

        var ok = service.SetWmiKeyboardBrightness(0, verify: true, forceNudge: true);

        Assert.True(ok);
        Assert.Equal(2, transport.ActionWrites.Count);
        AssertBacklightCommand(transport.ActionWrites[0], expectedBrightness: 25, expectedTimeout: 30, expectedHotkey: TestHotkey);
        AssertBacklightCommand(transport.ActionWrites[1], expectedBrightness: 0, expectedTimeout: 30, expectedHotkey: TestHotkey);
        Assert.Equal(new[] { 60 }, sleeps);
    }

    [Fact]
    public void KeyboardBacklight_SetWmiKeyboardBrightness_Target50_ForceNudgeFalse_WritesOnceWithoutSleep()
    {
        var (transport, service, sleeps) = CreateBacklightHarness(initialBrightness: 0, timeoutSeconds: 30);

        var ok = service.SetWmiKeyboardBrightness(50, verify: true, forceNudge: false);

        Assert.True(ok);
        var write = Assert.Single(transport.ActionWrites);
        AssertBacklightCommand(write, expectedBrightness: 50, expectedTimeout: 30, expectedHotkey: TestHotkey);
        Assert.Empty(sleeps);
    }

    [Theory]
    [InlineData(0b0010_0011UL << 8, new[] { PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Turbo })]
    [InlineData(0b0111_0011UL << 8, new[] { PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Performance, PowerProfile.Turbo, PowerProfile.Eco })]
    [InlineData(null, new PowerProfile[0])]
    public void CapabilitiesProvider_ReadSupportedProfiles_DecodesBitmap(ulong? rawValue, PowerProfile[] expected)
    {
        var transport = new FakeAcerWmiTransport();
        if (rawValue is { } raw)
            transport.GamingMethodReads[(AcerWmiProtocol.GetGamingMiscSetting, AcerWmiProtocol.SupportedProfilesSetting)] = raw;

        var profiles = AcerCapabilitiesProvider.ReadSupportedProfiles(transport);

        Assert.Equal(expected, profiles);
    }

    [Fact]
    public void CoolBoostSupported_IsFalse_OnEcHidChannel_And_GetCoolBoost_ChecksStatusByte()
    {
        // 1. On EC HID channel, CoolBoostSupported MUST be false even when APGeAction(0x0007) advertises CoolBoost
        var ecHid = new EcHidInfo(
            DevicePath: @"\\?\hid#vid_1025&pid_174b",
            VendorId: 0x1025,
            ProductId: 0x174B,
            UsagePage: 0xFF05,
            Usage: 0x0001,
            FeatureLength: 65,
            Version: "0.6",
            Capability: 4,
            Modes: new[] { PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Performance, PowerProfile.Turbo },
            BatteryBoost: 1,
            Adapter: 1,
            OverclockProfiles: 4,
            ModeLimit: 0,
            UsbCAdapter: 0);

        var ecHidCaps = new AcerCapabilities(
            Manufacturer: "Acer",
            Model: "Nitro AN16S-61",
            BiosVersion: "V1.05",
            Smbios: AcerSmbios.Empty,
            Wmi: new AcerWmiSurface(
                GamingClassPresent: true,
                ActionClassPresent: true,
                GamingMethods: new[] { AcerWmiProtocol.GetGamingMiscSetting, AcerWmiProtocol.SetGamingMiscSetting },
                SupportedProfiles: new[] { PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Performance },
                ActionFunction: AcerActionFunction.CoolBoost),
            EcHid: ecHid,
            Profile: AcerModelProfile.Unknown);

        Assert.Equal(PowerModeChannel.EcHid, ecHidCaps.PowerModeChannel);
        var ecHidTransport = new FakeAcerWmiTransport();
        ecHidTransport.ActionReadValues[AcerWmiProtocol.CoolBoostRead] = 1UL << 8;
        var ecHidService = new AcerPowerModeService(ecHidTransport, getCapabilities: () => ecHidCaps);

        Assert.False(ecHidService.CoolBoostSupported);
        Assert.Null(ecHidService.GetCoolBoost());
        Assert.False(ecHidService.SetCoolBoost(true));
        Assert.Empty(ecHidTransport.ActionReads);
        Assert.Empty(ecHidTransport.ActionWrites);

        // 2. On WMI channel with CoolBoost supported, GetCoolBoost rejects non-zero low status byte
        var wmiTransport = new FakeAcerWmiTransport();
        var wmiCaps = CreateCapabilities(AcerActionFunction.CoolBoost);
        Assert.Equal(PowerModeChannel.Wmi, wmiCaps.PowerModeChannel);
        var wmiService = new AcerPowerModeService(wmiTransport, getCapabilities: () => wmiCaps);
        Assert.True(wmiService.CoolBoostSupported);

        wmiTransport.ActionReadValues[AcerWmiProtocol.CoolBoostRead] = (1UL << 8) | 0x01UL;
        Assert.Null(wmiService.GetCoolBoost());

        wmiTransport.ActionReadValues[AcerWmiProtocol.CoolBoostRead] = (1UL << 8) | 0xE5UL;
        Assert.Null(wmiService.GetCoolBoost());

        wmiTransport.ActionReadValues[AcerWmiProtocol.CoolBoostRead] = 1UL << 8;
        Assert.Equal(true, wmiService.GetCoolBoost());

        wmiTransport.ActionReadValues[AcerWmiProtocol.CoolBoostRead] = 0UL;
        Assert.Equal(false, wmiService.GetCoolBoost());
    }

    [Theory]
    [InlineData(1UL << 16, true, (int)AcerActionFunction.CoolBoost)]
    [InlineData(6UL << 16, true, (int)AcerActionFunction.OperatingMode)]
    [InlineData(0x08UL << 16, true, (int)AcerActionFunction.Unknown)]
    [InlineData(0UL, false, (int)AcerActionFunction.Unknown)]
    public void CapabilitiesProvider_ReadActionFunction_DecodesMarkerByte(
        ulong rawValue,
        bool present,
        int expectedValue)
    {
        var expected = (AcerActionFunction)expectedValue;
        var transport = new FakeAcerWmiTransport();
        if (present)
            transport.ActionReadValues[0x0007u] = rawValue;

        var actual = AcerCapabilitiesProvider.ReadActionFunction(transport);

        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData((0x01UL << 16) | 0x01UL, (int)AcerActionFunction.Unknown)] // non-zero status byte 0
    [InlineData((0x06UL << 16) | 0xE5UL, (int)AcerActionFunction.Unknown)] // non-zero status byte 0
    [InlineData((0x0FUL << 16) | 0x02UL, (int)AcerActionFunction.Unknown)] // non-zero status byte 0
    [InlineData(0x01UL << 16, (int)AcerActionFunction.CoolBoost)]          // bit 0 only
    [InlineData(0x06UL << 16, (int)AcerActionFunction.OperatingMode)]      // Silent | Performance
    [InlineData(0x07UL << 16, (int)AcerActionFunction.OperatingMode)]      // CoolBoost | Silent | Performance
    [InlineData(0x0EUL << 16, (int)AcerActionFunction.OperatingMode)]      // Silent | Performance | Turbo
    [InlineData(0x0FUL << 16, (int)AcerActionFunction.OperatingMode)]      // CoolBoost | Silent | Performance | Turbo
    [InlineData(0x00UL << 16, (int)AcerActionFunction.Unknown)]            // empty mask
    [InlineData(0x08UL << 16, (int)AcerActionFunction.Unknown)]            // Turbo bit alone (no Silent|Perf, no CoolBoost)
    [InlineData(0x02UL << 16, (int)AcerActionFunction.Unknown)]            // Silent bit alone
    [InlineData(0x04UL << 16, (int)AcerActionFunction.Unknown)]            // Performance bit alone
    public void ReadActionFunction_Decodes4BitMask_AndChecksStatusByte(ulong rawValue, int expectedValue)
    {
        var transport = new FakeAcerWmiTransport();
        transport.ActionReadValues[0x0007u] = rawValue;

        Assert.Equal((AcerActionFunction)expectedValue, AcerCapabilitiesProvider.ReadActionFunction(transport));
    }

    [Fact]
    public void CapabilitiesProvider_ProbeWmi_CombinesGamingSurfaceProfilesAndActionFunction()
    {
        var transport = new FakeAcerWmiTransport
        {
            ActionClassPresent = true
        };
        transport.ClassMethods[AcerWmiProtocol.GamingClass] =
        [
            AcerWmiProtocol.GetGamingMiscSetting,
            AcerWmiProtocol.SetGamingMiscSetting
        ];
        transport.GamingMethodReads[(AcerWmiProtocol.GetGamingMiscSetting, AcerWmiProtocol.SupportedProfilesSetting)] =
            0b0011_0011UL << 8; // Quiet, Balanced, Performance, Turbo
        transport.ActionReadValues[0x0007u] = 1UL << 16; // CoolBoost

        var surface = AcerCapabilitiesProvider.ProbeWmi(transport);

        Assert.True(surface.GamingClassPresent);
        Assert.True(surface.ActionClassPresent);
        Assert.Equal(
            [PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Performance, PowerProfile.Turbo],
            surface.SupportedProfiles);
        Assert.Equal(AcerActionFunction.CoolBoost, surface.ActionFunction);
    }

    [Fact]
    public void CapabilitiesProvider_ProbeWmi_EmptyMaskWithConfirmed0x0BAndSmbiosGate_FallsBackToNitroBaseline()
    {
        var transport = new FakeAcerWmiTransport
        {
            ActionClassPresent = false
        };
        transport.ClassMethods[AcerWmiProtocol.GamingClass] =
        [
            AcerWmiProtocol.GetGamingMiscSetting,
            AcerWmiProtocol.SetGamingMiscSetting
        ];
        // Older firmware answers 1 on 0x0A (status low byte = 1, mask byte = 0)
        transport.GamingMethodReads[(AcerWmiProtocol.GetGamingMiscSetting, AcerWmiProtocol.SupportedProfilesSetting)] = 1UL;
        // 2022 Nitro 5 (SMBIOS 2.86 + valid GetGamingMiscSetting(0x0B) status 0, mode 1) confirms WMI 0x0B baseline.
        transport.GamingMethodReads[(AcerWmiProtocol.GetGamingMiscSetting, (uint)AcerWmiProtocol.PowerModeOpcode)] = 0x0100UL;
        var smbios2022 = new AcerSmbios(2, 0x56, Array.Empty<AcerSmbiosRecord>(), Array.Empty<AcerHotkeyRecord>());

        var surface = AcerCapabilitiesProvider.ProbeWmi(transport, smbios2022);

        Assert.True(surface.GamingClassPresent);
        Assert.False(surface.ActionClassPresent);
        Assert.Equal(
            [PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Performance],
            surface.SupportedProfiles);
        Assert.Equal(AcerActionFunction.Unknown, surface.ActionFunction);

        // Without SMBIOS >= 2.86 / OperatingModesListed, legacy BIOS falls through to WindowsPowerPlan instead of WMI 0x0B.
        var legacySurface = AcerCapabilitiesProvider.ProbeWmi(transport, AcerSmbios.Empty);
        Assert.Empty(legacySurface.SupportedProfiles);
        var legacyCaps = new AcerCapabilities("Acer", "Nitro AN515-57", "V1.20", AcerSmbios.Empty, legacySurface, null, AcerModelProfile.Unknown);
        Assert.Equal(PowerModeChannel.WindowsPowerPlan, legacyCaps.PowerModeChannel);
    }

    [Theory]
    [InlineData(0xFFFFFFFFUL)]
    [InlineData(0x00003301UL)]
    [InlineData(0x00007301UL)]
    public void ReadSupportedProfiles_NonZeroStatusByte_ReturnsEmptyAndNeverDecodesGarbageTurboOrEco(ulong errorRaw)
    {
        var transport = new FakeAcerWmiTransport
        {
            ActionClassPresent = false
        };
        transport.ClassMethods[AcerWmiProtocol.GamingClass] =
        [
            AcerWmiProtocol.GetGamingMiscSetting,
            AcerWmiProtocol.SetGamingMiscSetting
        ];
        transport.GamingMethodReads[(AcerWmiProtocol.GetGamingMiscSetting, AcerWmiProtocol.SupportedProfilesSetting)] = errorRaw;

        // Non-zero status byte must NOT decode garbage Turbo/Eco bits from upper bytes.
        var direct = AcerCapabilitiesProvider.ReadSupportedProfiles(transport);
        Assert.Empty(direct);

        // Without confirmed 0x0B + SMBIOS >= 2.86, ProbeWmi leaves WMI profiles empty -> WindowsPowerPlan [Quiet, Balanced, Performance].
        var legacySurface = AcerCapabilitiesProvider.ProbeWmi(transport, AcerSmbios.Empty);
        Assert.Empty(legacySurface.SupportedProfiles);
        var legacyCaps = new AcerCapabilities("Acer", "Nitro AN515-57", "V1.20", AcerSmbios.Empty, legacySurface, null, AcerModelProfile.Unknown);
        Assert.Equal(PowerModeChannel.WindowsPowerPlan, legacyCaps.PowerModeChannel);
        Assert.Equal(
            [PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Performance],
            legacyCaps.AllowedModes(isOnline: true));
        Assert.DoesNotContain(PowerProfile.Turbo, legacyCaps.AllowedModes(isOnline: true));
        Assert.DoesNotContain(PowerProfile.Eco, legacyCaps.AllowedModes(isOnline: true));

        // With confirmed 0x0B + SMBIOS >= 2.86 (2022 Nitro 5), ProbeWmi selects WMI baseline without garbage Turbo/Eco.
        transport.GamingMethodReads[(AcerWmiProtocol.GetGamingMiscSetting, (uint)AcerWmiProtocol.PowerModeOpcode)] = 0x0100UL;
        var smbios2022 = new AcerSmbios(2, 0x56, Array.Empty<AcerSmbiosRecord>(), Array.Empty<AcerHotkeyRecord>());
        var wmi2022Surface = AcerCapabilitiesProvider.ProbeWmi(transport, smbios2022);
        Assert.Equal(
            [PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Performance],
            wmi2022Surface.SupportedProfiles);
        Assert.DoesNotContain(PowerProfile.Turbo, wmi2022Surface.SupportedProfiles);
        Assert.DoesNotContain(PowerProfile.Eco, wmi2022Surface.SupportedProfiles);
    }

    [Fact]
    public void Transport_EnsureMta_FromStaThread_HopsToMtaThreadAndPropagatesValuesAndExceptions()
    {
        RunWithApartment(ApartmentState.STA, () =>
        {
            int callerThreadId = Thread.CurrentThread.ManagedThreadId;
            Assert.Equal(ApartmentState.STA, Thread.CurrentThread.GetApartmentState());

            var funcResult = AcerWmiTransport.EnsureMta(() =>
                (ThreadId: Thread.CurrentThread.ManagedThreadId,
                 Apartment: Thread.CurrentThread.GetApartmentState(),
                 Value: 42));

            Assert.NotEqual(callerThreadId, funcResult.ThreadId);
            Assert.Equal(ApartmentState.MTA, funcResult.Apartment);
            Assert.Equal(42, funcResult.Value);

            int actionThreadId = -1;
            ApartmentState actionApartment = ApartmentState.Unknown;
            AcerWmiTransport.EnsureMta(() =>
            {
                actionThreadId = Thread.CurrentThread.ManagedThreadId;
                actionApartment = Thread.CurrentThread.GetApartmentState();
            });

            Assert.NotEqual(callerThreadId, actionThreadId);
            Assert.Equal(ApartmentState.MTA, actionApartment);

            var funcEx = Assert.Throws<InvalidOperationException>(() =>
                AcerWmiTransport.EnsureMta<int>(() => throw new InvalidOperationException("func-boom")));
            Assert.Equal("func-boom", funcEx.Message);

            var actionEx = Assert.Throws<InvalidOperationException>(() =>
                AcerWmiTransport.EnsureMta(() => throw new InvalidOperationException("action-boom")));
            Assert.Equal("action-boom", actionEx.Message);
        });
    }

    [Fact]
    public void Transport_EnsureMta_FromMtaThread_RunsInlineOnSameThread()
    {
        RunWithApartment(ApartmentState.MTA, () =>
        {
            int callerThreadId = Thread.CurrentThread.ManagedThreadId;
            Assert.Equal(ApartmentState.MTA, Thread.CurrentThread.GetApartmentState());

            var funcResult = AcerWmiTransport.EnsureMta(() =>
                (ThreadId: Thread.CurrentThread.ManagedThreadId,
                 Apartment: Thread.CurrentThread.GetApartmentState(),
                 Value: "inline"));

            Assert.Equal(callerThreadId, funcResult.ThreadId);
            Assert.Equal(ApartmentState.MTA, funcResult.Apartment);
            Assert.Equal("inline", funcResult.Value);

            int actionThreadId = -1;
            ApartmentState actionApartment = ApartmentState.Unknown;
            AcerWmiTransport.EnsureMta(() =>
            {
                actionThreadId = Thread.CurrentThread.ManagedThreadId;
                actionApartment = Thread.CurrentThread.GetApartmentState();
            });

            Assert.Equal(callerThreadId, actionThreadId);
            Assert.Equal(ApartmentState.MTA, actionApartment);
        });
    }

    [Fact]
    public void Transport_ExecuteLocked_FromStaThread_RunsOnMtaAndSupportsReentrantCallsWithoutDeadlock()
    {
        var transport = new AcerWmiTransport();

        RunWithApartment(ApartmentState.STA, () =>
        {
            int callerThreadId = Thread.CurrentThread.ManagedThreadId;
            Assert.Equal(ApartmentState.STA, Thread.CurrentThread.GetApartmentState());

            var result = transport.ExecuteLocked(() =>
            {
                int outerThreadId = Thread.CurrentThread.ManagedThreadId;
                var outerApartment = Thread.CurrentThread.GetApartmentState();

                var inner = transport.ExecuteLocked(() =>
                    (ThreadId: Thread.CurrentThread.ManagedThreadId,
                     Apartment: Thread.CurrentThread.GetApartmentState(),
                     Sum: 7 + 8));

                return (outerThreadId, outerApartment, inner);
            });

            Assert.NotEqual(callerThreadId, result.outerThreadId);
            Assert.Equal(ApartmentState.MTA, result.outerApartment);
            Assert.Equal(result.outerThreadId, result.inner.ThreadId);
            Assert.Equal(ApartmentState.MTA, result.inner.Apartment);
            Assert.Equal(15, result.inner.Sum);
        });
    }

    [Fact]
    public async Task Transport_TryGetClassMethods_ConcurrentStaAndMtaWithExecuteLocked_SerializesWithoutDeadlock()
    {
        var transport = new AcerWmiTransport();
        var tasks = new List<Task>();

        for (int i = 0; i < 4; i++)
        {
            tasks.Add(Task.Run(() =>
                RunWithApartment(ApartmentState.STA, () =>
                {
                    _ = transport.TryGetClassMethods(AcerWmiProtocol.GamingClass, out var methods);
                    Assert.NotNull(methods);
                    var executed = transport.ExecuteLocked(() => Thread.CurrentThread.GetApartmentState());
                    Assert.Equal(ApartmentState.MTA, executed);
                })));

            tasks.Add(Task.Run(() =>
            {
                _ = transport.TryGetClassMethods(AcerWmiProtocol.GamingClass, out var methods);
                Assert.NotNull(methods);
                var executed = transport.ExecuteLocked(() => Thread.CurrentThread.GetApartmentState());
                Assert.Equal(ApartmentState.MTA, executed);
            }));
        }

        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task FanTelemetry_SetFansAsync_Auto_ConcurrentCallsProbeReadbackOutsideExecuteLockedWithoutDeadlock()
    {
        var transport = new FakeAcerWmiTransport();
        transport.ClassMethods[AcerWmiProtocol.GamingClass] =
        [
            AcerWmiProtocol.SetGamingFanBehavior,
            AcerWmiProtocol.GetGamingFanBehavior
        ];
        transport.GamingMethodReads[(AcerWmiProtocol.GetGamingFanBehavior, AcerWmiProtocol.FanBehaviorQueryAll)] = 0x4100UL;

        using var bothProbing = new CountdownEvent(2);
        int probeCalls = 0;
        transport.TryGetClassMethodsHandler = className =>
        {
            Assert.False(transport.IsInsideExecuteLocked);
            if (Interlocked.Increment(ref probeCalls) <= 2)
            {
                bothProbing.Signal();
                Assert.True(bothProbing.Wait(TimeSpan.FromSeconds(5)), "Concurrent readback probes deadlocked.");
            }
            return (true, transport.ClassMethods[className]);
        };

        var service = new AcerFanTelemetryService(transport, delayAsync: (_, _) => Task.CompletedTask);
        var results = await Task.WhenAll(
            Task.Run(() => service.SetFansAsync(FanProfile.Auto)),
            Task.Run(() => service.SetFansAsync(FanProfile.Auto)),
            Task.Run(() => service.SetFansAsync(FanProfile.Auto)),
            Task.Run(() => service.SetFansAsync(FanProfile.Auto)));

        Assert.All(results, Assert.True);
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, 0x00E1UL)]
    public async Task FanTelemetry_WhenFanBehaviorCustomFails_ShortCircuitsWithoutInvokingFanSpeed(
        bool invoked,
        ulong? rawOutput)
    {
        var transport = new FakeAcerWmiTransport
        {
            RawGamingTryInvoker = (_, _) => (invoked, rawOutput)
        };
        var service = new AcerFanTelemetryService(transport, delayAsync: (_, _) => Task.CompletedTask);

        Assert.False(await service.SetCustomFansAsync(60, 75));
        Assert.Single(transport.GamingInvocations);
        Assert.Equal(
            (AcerWmiProtocol.SetGamingFanBehavior, AcerWmiProtocol.FanBehaviorCustom),
            transport.GamingInvocations[0]);

        transport.GamingInvocations.Clear();
        Assert.False(await service.SetFansAsync((FanProfile)60));
        Assert.Single(transport.GamingInvocations);
        Assert.Equal(
            (AcerWmiProtocol.SetGamingFanBehavior, AcerWmiProtocol.FanBehaviorCustom),
            transport.GamingInvocations[0]);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task FanTelemetry_SetFansAsync_Auto_WhenCanceledDuringReadbackDelay_ReturnsFalseWithoutThrowing(
        int cancelOnDelayIndex)
    {
        var transport = new FakeAcerWmiTransport();
        transport.ClassMethods[AcerWmiProtocol.GamingClass] = [AcerWmiProtocol.GetGamingFanBehavior];
        transport.GamingMethodReads[(AcerWmiProtocol.GetGamingFanBehavior, AcerWmiProtocol.FanBehaviorQueryAll)] = 0x8200UL;

        using var cts = new CancellationTokenSource();
        int delayCount = 0;
        var service = new AcerFanTelemetryService(
            transport,
            delayAsync: (_, ct) =>
            {
                if (++delayCount == cancelOnDelayIndex)
                {
                    cts.Cancel();
                    return Task.FromCanceled(ct);
                }
                return Task.CompletedTask;
            });

        var result = await service.SetFansAsync(FanProfile.Auto, ct: cts.Token);
        Assert.False(result);
    }

    private static void RunWithApartment(ApartmentState apartment, Action action)
    {
        Exception? caught = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                caught = ex;
            }
        });
        thread.SetApartmentState(apartment);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(10)), $"Timed out waiting for {apartment} test thread.");
        if (caught != null)
            ExceptionDispatchInfo.Capture(caught).Throw();
    }

    private static (FakeAcerWmiTransport Transport, AcerKeyboardBacklightService Service, List<int> Sleeps)
        CreateBacklightHarness(int initialBrightness, int timeoutSeconds)
    {
        var brightness = initialBrightness;
        var timeout = timeoutSeconds;
        var sleeps = new List<int>();
        var transport = new FakeAcerWmiTransport();

        transport.ActionReader = input =>
            input == TestKeyboardReadInput
                ? ((ulong)brightness << 32) | ((ulong)timeout << 40)
                : null;
        transport.ActionWriter = cmd =>
        {
            brightness = (int)((cmd >> 32) & 0xFF);
            timeout = (int)((cmd >> 40) & 0xFF);
            return true;
        };

        var service = new AcerKeyboardBacklightService(
            transport,
            sleep: ms => sleeps.Add(ms),
            hotkeyProvider: () => TestHotkey);

        return (transport, service, sleeps);
    }

    private static void AssertBacklightCommand(ulong cmd, int expectedBrightness, int expectedTimeout, int expectedHotkey)
    {
        Assert.Equal(expectedBrightness, (int)((cmd >> 32) & 0xFF));
        Assert.Equal(expectedTimeout, (int)((cmd >> 40) & 0xFF));
        Assert.Equal(expectedHotkey, (int)((cmd >> 8) & 0xFF));
    }

    private static AcerCapabilities CreateCapabilities(AcerActionFunction actionFunction)
    {
        var wmi = new AcerWmiSurface(
            GamingClassPresent: true,
            ActionClassPresent: actionFunction != AcerActionFunction.Unknown,
            GamingMethods: new[] { AcerWmiProtocol.GetGamingMiscSetting, AcerWmiProtocol.SetGamingMiscSetting },
            SupportedProfiles: new[] { PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Performance },
            ActionFunction: actionFunction);

        return new AcerCapabilities(
            Manufacturer: "Acer",
            Model: "Nitro AN515-58",
            BiosVersion: "V1.00",
            Smbios: AcerSmbios.Empty,
            Wmi: wmi,
            EcHid: null,
            Profile: AcerModelProfile.Unknown);
    }

    private sealed class FakeAcerWmiTransport : IAcerWmiTransport
    {
        private int _executeLockedDepth;
        public bool IsInsideExecuteLocked => Volatile.Read(ref _executeLockedDepth) > 0;

        public bool HardwareSupported { get; set; } = true;
        public bool GamingAvailable { get; set; } = true;
        public bool ActionClassPresent { get; set; } = true;

        public Dictionary<uint, ulong?> SensorValues { get; } = new();
        public Func<uint, ulong?>? SensorReader { get; set; }

        public Dictionary<(string Method, uint Input), ulong> GamingMethodReads { get; } = new();
        public List<(string Method, uint Input, bool LogFailure)> GamingMethodReadCalls { get; } = new();
        public Func<string, uint, bool, ulong?>? GamingMethodReader { get; set; }
        public Dictionary<(string Method, ulong Input), ulong?> RawGamingInvocations { get; } = new();
        public Func<string, ulong, (bool Invoked, ulong? Output)>? RawGamingTryInvoker { get; set; }
        public Func<string, ulong, bool>? GamingInvoker { get; set; }

        public Dictionary<uint, ulong> ActionReadValues { get; } = new();
        public Func<uint, ulong?>? ActionReader { get; set; }
        public Func<ulong, bool>? ActionWriter { get; set; }

        public Dictionary<string, string[]> ClassMethods { get; } = new(StringComparer.Ordinal);
        public Func<string, (bool Ok, string[] Methods)>? TryGetClassMethodsHandler { get; set; }

        public List<uint> SensorReads { get; } = new();
        public List<(string Method, ulong Input)> GamingInvocations { get; } = new();
        public List<uint> ActionReads { get; } = new();
        public List<ulong> ActionWrites { get; } = new();
        public int InvalidateGamingCalls { get; private set; }
        public int InvalidateBatteryCalls { get; private set; }

        public bool IsHardwareSupported() => HardwareSupported;
        public void InvalidateConnections() { }
        public void InvalidateGaming() => InvalidateGamingCalls++;
        public void InvalidateBattery() => InvalidateBatteryCalls++;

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

        public bool IsGamingAvailable() => GamingAvailable;

        public bool InvokeGaming(string methodName, ulong input)
        {
            GamingInvocations.Add((methodName, input));
            return GamingInvoker?.Invoke(methodName, input) ?? true;
        }

        public ulong? InvokeGamingRaw(string methodName, ulong input)
        {
            GamingInvocations.Add((methodName, input));
            return RawGamingInvocations.TryGetValue((methodName, input), out var result) ? result : null;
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
            if (RawGamingInvocations.TryGetValue((methodName, input), out var raw))
            {
                output = raw;
                return true;
            }
            if (GamingInvoker != null)
            {
                output = null;
                return GamingInvoker(methodName, input);
            }
            output = null;
            return true;
        }

        public ulong? ReadGamingMethod(string methodName, uint input, bool logFailure = true)
        {
            GamingMethodReadCalls.Add((methodName, input, logFailure));
            if (GamingMethodReader != null)
                return GamingMethodReader(methodName, input, logFailure);
            return GamingMethodReads.TryGetValue((methodName, input), out var value) ? value : null;
        }

        public ulong? ReadGamingSensorRaw(uint address)
        {
            SensorReads.Add(address);
            if (SensorReader != null)
                return SensorReader(address);
            return SensorValues.TryGetValue(address, out var value) ? value : null;
        }

        public ulong? ReadGamingScalar(string methodName, ulong input) => null;
        public bool WriteGamingScalar(string methodName, ulong input) => false;
        public bool WriteGamingArray(string methodName, byte[] input) => false;
        public byte[]? ReadGamingArray(string methodName) => null;
        public bool GamingInputIsArray(string methodName) => false;
        public string GamingInputShape(string methodName) => string.Empty;

        public bool TryReadActionFunction(uint input, out ulong value)
        {
            ActionReads.Add(input);
            if (ActionReader != null)
            {
                var dynamicValue = ActionReader(input);
                if (dynamicValue is { } found)
                {
                    value = found;
                    return true;
                }

                value = 0;
                return false;
            }

            return ActionReadValues.TryGetValue(input, out value);
        }

        public bool TryWriteActionFunction(ulong value)
        {
            ActionWrites.Add(value);
            return ActionWriter?.Invoke(value) ?? true;
        }

        public BatteryCalibrationStatusRaw? BatteryHealthStatusRaw { get; set; }

        public BatteryWriteResult TrySetBatteryHealthControl(byte batteryNo, byte functionMask, byte functionStatus) =>
            new(false, false, null);

        public BatteryCalibrationStatusRaw? GetBatteryHealthControlStatus(byte batteryNo, byte functionQuery) =>
            BatteryHealthStatusRaw;

        public WmiClassInfo ProbeGamingClass() =>
            ClassMethods.TryGetValue(AcerWmiProtocol.GamingClass, out var methods)
                ? new WmiClassInfo(true, null, methods)
                : new WmiClassInfo(false, null, Array.Empty<string>());

        public WmiClassInfo ProbeBatteryClass() => new(false, null, Array.Empty<string>());

        public bool TryGetClassMethods(string className, out string[] methods)
        {
            if (TryGetClassMethodsHandler != null)
            {
                var (ok, foundMethods) = TryGetClassMethodsHandler(className);
                methods = foundMethods;
                return ok;
            }

            if (ClassMethods.TryGetValue(className, out var found))
            {
                methods = found;
                return true;
            }

            methods = Array.Empty<string>();
            return false;
        }

        public bool IsActionClassPresent() => ActionClassPresent;

        public string[] GetClassMethods(string className) =>
            ClassMethods.TryGetValue(className, out var methods) ? methods : Array.Empty<string>();
    }
}
