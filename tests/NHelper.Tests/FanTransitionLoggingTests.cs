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
public class FanTransitionLoggingTests
{
    private sealed class IsolatedLogScope : IDisposable
    {
        public string TempDir { get; }
        public string LogPath => Path.Combine(TempDir, "nhelper.log");

        public IsolatedLogScope()
        {
            TempDir = Path.Combine(Path.GetTempPath(), $"NHelper_FanLogTest_{Guid.NewGuid():N}");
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

    private static NHelperEngine CreateEngine(
        Func<FanProfile, int, CancellationToken, Task<bool>>? setFans = null,
        Func<int, int, int, CancellationToken, Task<bool>>? setCustom = null)
    {
        return new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange)
        {
            SkipHostSideEffectsForTest = true,
            SetPowerModeOverrideForTest = _ => Task.CompletedTask,
            SetFansWithSettleOverrideForTest = setFans ?? ((_, _, _) => Task.FromResult(true)),
            SetCustomFansWithSettleOverrideForTest = setCustom ?? ((_, _, _, _) => Task.FromResult(true))
        };
    }

    [Fact]
    public async Task RealTransitions_EmitCompactInfoWithTriggerAndSuppressDuplicateNoOps()
    {
        using var log = new IsolatedLogScope();
        using var engine = CreateEngine();

        // 1. Initial Auto transition
        await engine.SetPowerAndFanModeAsync(PowerProfile.Balanced, AppFanMode.Auto, showOsd: false, trigger: "user");
        var lines = log.ReadFanLines();
        Assert.Single(lines);
        Assert.Contains("[INFO]", lines[0], StringComparison.Ordinal);
        Assert.Contains("-> Auto", lines[0], StringComparison.Ordinal);
        Assert.Contains("trigger=user", lines[0], StringComparison.Ordinal);

        // Duplicate no-op Auto writes emit zero new fan lines
        await engine.SetFanModeAsync(AppFanMode.Auto);
        await engine.SetPowerModeAsync(PowerProfile.Balanced, showOsd: false, trigger: "power-change");
        Assert.Single(log.ReadFanLines());

        // 2. Max transition
        await engine.SetFanModeAsync(AppFanMode.Max);
        lines = log.ReadFanLines();
        Assert.Equal(2, lines.Length);
        Assert.Contains("[INFO]", lines[1], StringComparison.Ordinal);
        Assert.Contains("-> Max", lines[1], StringComparison.Ordinal);
        Assert.Contains("trigger=user", lines[1], StringComparison.Ordinal);

        // Duplicate Max emits zero new lines
        await engine.SetFanModeAsync(AppFanMode.Max);
        Assert.Equal(2, log.ReadFanLines().Length);

        // 3. app:restore back to Auto
        await engine.SetPowerAndFanModeAsync(PowerProfile.Balanced, AppFanMode.Auto, showOsd: false, trigger: "app:restore");
        lines = log.ReadFanLines();
        Assert.Equal(3, lines.Length);
        Assert.Contains("[INFO]", lines[2], StringComparison.Ordinal);
        Assert.Contains("-> Auto", lines[2], StringComparison.Ordinal);
        Assert.Contains("trigger=app:restore", lines[2], StringComparison.Ordinal);

        // 4. Custom transition
        await engine.SetFanModeAsync(AppFanMode.Custom);
        lines = log.ReadFanLines();
        Assert.Equal(4, lines.Length);
        Assert.Contains("[INFO]", lines[3], StringComparison.Ordinal);
        Assert.Contains("-> Custom", lines[3], StringComparison.Ordinal);
        Assert.Contains("trigger=user", lines[3], StringComparison.Ordinal);

        // 5. Quiet lock transition (locked=True)
        await engine.SetPowerModeAsync(PowerProfile.Quiet, showOsd: false, trigger: "user");
        lines = log.ReadFanLines();
        Assert.Equal(5, lines.Length);
        Assert.Contains("[INFO]", lines[4], StringComparison.Ordinal);
        Assert.Contains("-> Auto", lines[4], StringComparison.Ordinal);
        Assert.Contains("locked=True", lines[4], StringComparison.Ordinal);
        Assert.Contains("trigger=user", lines[4], StringComparison.Ordinal);

        // Duplicate Quiet reapply emits zero new lines
        await engine.SetPowerModeAsync(PowerProfile.Quiet, showOsd: false, trigger: "power-change");
        Assert.Equal(5, log.ReadFanLines().Length);
    }

    [Fact]
    public async Task TelemetryTicks_CustomAndAntiThrottle_EmitZeroSteadyStateSpamAndSingleEngageReleaseLines()
    {
        using var log = new IsolatedLogScope();
        long nowMs = 100_000;
        using var engine = CreateEngine();
        engine.TickCountMsProviderForTest = () => nowMs;
        engine.SetAntiThrottle(true, 90);

        // Enter Custom mode on Balanced -> 1 INFO line
        await engine.SetPowerAndFanModeAsync(PowerProfile.Balanced, AppFanMode.Custom, showOsd: false, trigger: "user");
        Assert.Single(log.ReadFanLines());
        nowMs += NHelperEngine.AntiThrottleModeSwitchGraceMs;

        // 10 consecutive telemetry ticks in Custom emit 0 new lines
        var warmSnapshot = engine.Telemetry with { CpuTempC = 65, GpuTempC = 55, GpuSleepingD3 = true };
        for (int i = 0; i < 10; i++)
        {
            await engine.HandleTelemetrySnapshotForTestAsync(warmSnapshot);
        }
        Assert.Single(log.ReadFanLines());

        // Hot ticks in Custom + AntiThrottle emit antiThrottle=True once, then 0 lines on subsequent hot ticks
        var hotSnapshot = engine.Telemetry with { CpuTempC = 92, GpuTempC = 55, GpuSleepingD3 = true };
        for (int i = 0; i < 5; i++)
        {
            await engine.HandleTelemetrySnapshotForTestAsync(hotSnapshot);
        }
        var lines = log.ReadFanLines();
        Assert.Equal(2, lines.Length);
        Assert.Contains("[INFO]", lines[1], StringComparison.Ordinal);
        Assert.Contains("-> Custom", lines[1], StringComparison.Ordinal);
        Assert.Contains("antiThrottle=True", lines[1], StringComparison.Ordinal);

        // Cool ticks in Custom + AntiThrottle after 50 s minimum hold emit antiThrottle=False once, then 0 lines on subsequent cool ticks
        nowMs += NHelper.Helpers.AntiThrottleController.MinHoldDurationMs;
        var coolSnapshot = engine.Telemetry with { CpuTempC = 60, GpuTempC = 45, GpuSleepingD3 = true };
        for (int i = 0; i < 5; i++)
        {
            await engine.HandleTelemetrySnapshotForTestAsync(coolSnapshot);
        }
        lines = log.ReadFanLines();
        Assert.Equal(3, lines.Length);
        Assert.Contains("[INFO]", lines[2], StringComparison.Ordinal);
        Assert.Contains("-> Custom", lines[2], StringComparison.Ordinal);
        Assert.Contains("antiThrottle=False", lines[2], StringComparison.Ordinal);

        // Switch to Auto -> 4th INFO line
        await engine.SetFanModeAsync(AppFanMode.Auto);
        nowMs += NHelperEngine.AntiThrottleModeSwitchGraceMs;
        Assert.Equal(4, log.ReadFanLines().Length);

        // 10 hot ticks in Auto + AntiThrottle -> exactly 1 anti-throttle:engage line
        for (int i = 0; i < 10; i++)
        {
            await engine.HandleTelemetrySnapshotForTestAsync(hotSnapshot);
        }
        lines = log.ReadFanLines();
        Assert.Equal(5, lines.Length);
        Assert.Contains("[INFO]", lines[4], StringComparison.Ordinal);
        Assert.Contains("antiThrottle=True", lines[4], StringComparison.Ordinal);
        Assert.Contains("trigger=anti-throttle:engage", lines[4], StringComparison.Ordinal);

        // Cool ticks after 50 s minimum hold -> exactly 1 anti-throttle:release line
        nowMs += NHelper.Helpers.AntiThrottleController.MinHoldDurationMs;
        for (int i = 0; i < 5; i++)
        {
            await engine.HandleTelemetrySnapshotForTestAsync(coolSnapshot);
        }
        lines = log.ReadFanLines();
        Assert.Equal(6, lines.Length);
        Assert.Contains("[INFO]", lines[5], StringComparison.Ordinal);
        Assert.Contains("antiThrottle=False", lines[5], StringComparison.Ordinal);
        Assert.Contains("trigger=anti-throttle:release", lines[5], StringComparison.Ordinal);
    }

    [Fact]
    public async Task TelemetryTickWriteFailures_DeduplicateWarnUntilRecoveryAndDoNotAdvanceLoggedState()
    {
        using var log = new IsolatedLogScope();
        long nowMs = 100_000;
        bool customWriteSucceeds = true;
        using var engine = CreateEngine(
            setCustom: (_, _, _, _) => Task.FromResult(customWriteSucceeds));
        engine.TickCountMsProviderForTest = () => nowMs;

        // 1. Start in Custom (succeeds -> 1 INFO line)
        await engine.SetPowerAndFanModeAsync(PowerProfile.Balanced, AppFanMode.Custom, showOsd: false, trigger: "user");
        Assert.Single(log.ReadFanLines());
        nowMs += NHelperEngine.AntiThrottleModeSwitchGraceMs;

        // 2. Repeated tick write failures deduplicate WARN to a single line
        customWriteSucceeds = false;
        var snapshot = engine.Telemetry with { CpuTempC = 65, GpuTempC = 50, GpuSleepingD3 = true };
        for (int i = 0; i < 10; i++)
        {
            await engine.HandleTelemetrySnapshotForTestAsync(snapshot);
        }

        var warnLines = log.ReadFanLines().Where(l => l.Contains("[WARN]", StringComparison.Ordinal)).ToArray();
        Assert.Single(warnLines);
        Assert.Contains("fan write failed", warnLines[0], StringComparison.Ordinal);
        Assert.Contains("trigger=tick", warnLines[0], StringComparison.Ordinal);

        // 3. Recovery clears failure dedup without spurious INFO (state unchanged)
        customWriteSucceeds = true;
        await engine.HandleTelemetrySnapshotForTestAsync(snapshot);
        await engine.HandleTelemetrySnapshotForTestAsync(snapshot);
        Assert.Equal(2, log.ReadFanLines().Length);

        // 4. Subsequent failure after recovery logs WARN once again
        customWriteSucceeds = false;
        for (int i = 0; i < 5; i++)
        {
            await engine.HandleTelemetrySnapshotForTestAsync(snapshot);
        }
        warnLines = log.ReadFanLines().Where(l => l.Contains("[WARN]", StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, warnLines.Length);

        // 5. Failed transition in Auto+AntiThrottle does NOT advance state, so recovery logs engage INFO
        engine.SetAntiThrottle(true, 90);
        await engine.SetFanModeAsync(AppFanMode.Auto);
        nowMs += NHelperEngine.AntiThrottleModeSwitchGraceMs;
        var beforeEngageCount = log.ReadFanLines().Length;
        customWriteSucceeds = false;
        var hotSnapshot = engine.Telemetry with { CpuTempC = 92, GpuTempC = 50, GpuSleepingD3 = true };
        // Ticks 1-2 satisfy engage dwell; ticks 3-4 fail write and deduplicate to a single WARN.
        for (int i = 0; i < 4; i++)
        {
            await engine.HandleTelemetrySnapshotForTestAsync(hotSnapshot);
        }

        var afterFailedEngage = log.ReadFanLines().Skip(beforeEngageCount).ToArray();
        Assert.Single(afterFailedEngage);
        Assert.Contains("[WARN]", afterFailedEngage[0], StringComparison.Ordinal);
        Assert.Contains("trigger=anti-throttle:engage", afterFailedEngage[0], StringComparison.Ordinal);

        customWriteSucceeds = true;
        await engine.HandleTelemetrySnapshotForTestAsync(hotSnapshot);
        var afterRecoveredEngage = log.ReadFanLines().Skip(beforeEngageCount).ToArray();
        Assert.Equal(2, afterRecoveredEngage.Length);
        Assert.Contains("[INFO]", afterRecoveredEngage[1], StringComparison.Ordinal);
        Assert.Contains("antiThrottle=True", afterRecoveredEngage[1], StringComparison.Ordinal);
        Assert.Contains("trigger=anti-throttle:engage", afterRecoveredEngage[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task AcerFanTelemetryService_LogsWarnOnFirmwareRejectionAndOneTimeInfoOnUnrecognizedAutoReadback()
    {
        using var log = new IsolatedLogScope();

        // 1. Firmware rejection (gmOutput = 0xE1) logs WARN and returns false
        var rejectTransport = new LoggingTestTransport
        {
            TryInvokeHandler = (_, _) => (true, 0x00E1UL)
        };
        var rejectService = new AcerFanTelemetryService(rejectTransport, delayAsync: (_, _) => Task.CompletedTask);
        Assert.False(await rejectService.SetFansAsync(FanProfile.Auto));

        var rejectLines = log.ReadAllLines()
            .Where(l => l.Contains("rejected by firmware", StringComparison.Ordinal))
            .ToArray();
        Assert.Single(rejectLines);
        Assert.Contains("[WARN]", rejectLines[0], StringComparison.Ordinal);
        Assert.Contains("gmOutput=0xE1", rejectLines[0], StringComparison.Ordinal);

        // 2. Unrecognized Auto readback (0x0000) logs deduplicated one-time INFO and returns true
        var unrecognizedTransport = new LoggingTestTransport
        {
            TryInvokeHandler = (_, _) => (true, 0x0000UL),
            ReadMethodHandler = (_, _, _) => 0x0000UL,
            GamingMethods = [AcerWmiProtocol.SetGamingFanBehavior, AcerWmiProtocol.GetGamingFanBehavior]
        };
        var unrecognizedService = new AcerFanTelemetryService(unrecognizedTransport, delayAsync: (_, _) => Task.CompletedTask);

        Assert.True(await unrecognizedService.SetFansAsync(FanProfile.Auto));
        Assert.True(await unrecognizedService.SetFansAsync(FanProfile.Auto));
        Assert.True(await unrecognizedService.SetFansAsync(FanProfile.Auto));

        var unrecognizedLines = log.ReadAllLines()
            .Where(l => l.Contains("readback format unrecognized/unsupported", StringComparison.Ordinal))
            .ToArray();
        Assert.Single(unrecognizedLines);
        Assert.Contains("[INFO]", unrecognizedLines[0], StringComparison.Ordinal);
        Assert.Contains("GetGamingFanBehavior(0xF)", unrecognizedLines[0], StringComparison.Ordinal);
        Assert.Contains("0x0", unrecognizedLines[0], StringComparison.Ordinal);
    }

    private sealed class LoggingTestTransport : IAcerWmiTransport
    {
        public Func<string, ulong, (bool Invoked, ulong? Output)>? TryInvokeHandler { get; set; }
        public Func<string, uint, bool, ulong?>? ReadMethodHandler { get; set; }
        public string[] GamingMethods { get; set; } = Array.Empty<string>();

        public bool IsHardwareSupported() => true;
        public void InvalidateConnections() { }
        public void InvalidateGaming() { }
        public void InvalidateBattery() { }
        public T ExecuteLocked<T>(Func<T> action) => action();
        public bool IsGamingAvailable() => true;
        public bool InvokeGaming(string methodName, ulong input) => true;
        public ulong? InvokeGamingRaw(string methodName, ulong input) => null;

        public bool TryInvokeGamingRaw(string methodName, ulong input, out ulong? output)
        {
            if (TryInvokeHandler != null)
            {
                var (invoked, raw) = TryInvokeHandler(methodName, input);
                output = raw;
                return invoked;
            }
            output = 0x0000UL;
            return true;
        }

        public ulong? ReadGamingMethod(string methodName, uint input, bool logFailure = true) =>
            ReadMethodHandler?.Invoke(methodName, input, logFailure);

        public ulong? ReadGamingSensorRaw(uint address) => null;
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
        public WmiClassInfo ProbeGamingClass() => new(true, null, GamingMethods);
        public WmiClassInfo ProbeBatteryClass() => new(false, null, Array.Empty<string>());

        public bool TryGetClassMethods(string className, out string[] methods)
        {
            if (className == AcerWmiProtocol.GamingClass && GamingMethods.Length > 0)
            {
                methods = GamingMethods;
                return true;
            }
            methods = Array.Empty<string>();
            return false;
        }

        public bool IsActionClassPresent() => false;
        public string[] GetClassMethods(string className) =>
            className == AcerWmiProtocol.GamingClass ? GamingMethods : Array.Empty<string>();
    }
}
