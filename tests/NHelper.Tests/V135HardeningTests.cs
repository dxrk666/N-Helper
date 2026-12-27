using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using NHelper.Diagnostics;
using NHelper.Engine;
using NHelper.Enums;
using NHelper.Hooks;
using NHelper.Managers;
using Xunit;

namespace NHelper.Tests;

[Collection("AppEventsStatic")]
public class V135HardeningTests
{
    // -------------------------------------------------------------------------
    // 1. GPU clock watchdog outcome split & 30s cooldown semantics
    // -------------------------------------------------------------------------

    [Fact]
    public async Task NvidiaGpuManager_EnsureClocksAppliedCoreAsync_ClassifiesOutcomesAccurately()
    {
        bool managingClocks = false;
        bool hasOwnedOffsets = false;
        bool gpuSleeping = false;
        (bool Ok, int Core, int Mem, string? Error) readResult = (true, 0, 0, null);
        (bool Ok, string? Error) writeResult = (true, null);
        int readCalls = 0;
        int writeCalls = 0;
        bool sleepAfterRead = false;
        bool sleepAfterWrite = false;

        Task<GpuClockEnsureResult> Run(PowerProfile profile = PowerProfile.Performance) =>
            NvidiaGpuManager.EnsureClocksAppliedCoreAsync(
                profile,
                isClockManagementEnabled: () => managingClocks,
                hasOwnedOffsets: () => hasOwnedOffsets,
                savedCoreOffset: _ => 100,
                savedMemoryOffset: _ => 200,
                clampOffsets: (c, m) => (c, m),
                isGpuSleeping: () => gpuSleeping,
                tryGetClocks: () =>
                {
                    readCalls++;
                    if (sleepAfterRead) gpuSleeping = true;
                    return readResult;
                },
                trySetClocks: (_, _, _) =>
                {
                    writeCalls++;
                    if (sleepAfterWrite) gpuSleeping = true;
                    return writeResult;
                },
                clearOwnedRecord: () => hasOwnedOffsets = false);

        // Not managing & no owned offsets -> NotNeeded (no NVAPI calls)
        Assert.Equal(GpuClockEnsureResult.NotNeeded, await Run());
        Assert.Equal(0, readCalls);

        // Managing clocks while GPU asleep in D3 -> Skipped (no NVAPI calls)
        managingClocks = true;
        gpuSleeping = true;
        Assert.Equal(GpuClockEnsureResult.Skipped, await Run());
        Assert.Equal(0, readCalls);

        // Awake in D0, NVAPI read fails (e.g. P0 state unavailable) -> NvapiError
        gpuSleeping = false;
        readResult = (false, 0, 0, "P0 unavailable");
        Assert.Equal(GpuClockEnsureResult.NvapiError, await Run());
        Assert.Equal(1, readCalls);
        Assert.Equal(0, writeCalls);

        // Read failed because dGPU dipped into D3 mid-call -> Skipped (retry when awake)
        sleepAfterRead = true;
        Assert.Equal(GpuClockEnsureResult.Skipped, await Run());
        sleepAfterRead = false;

        // Awake in D0, offsets drifted, NVAPI write rejected -> NvapiError
        gpuSleeping = false;
        readResult = (true, 0, 0, null);
        writeResult = (false, "NVAPI_NOT_SUPPORTED");
        Assert.Equal(GpuClockEnsureResult.NvapiError, await Run());
        Assert.Equal(1, writeCalls);

        // Write failed because dGPU dipped into D3 mid-call -> Skipped
        sleepAfterWrite = true;
        Assert.Equal(GpuClockEnsureResult.Skipped, await Run());
        sleepAfterWrite = false;

        // Awake in D0, write succeeds -> Applied
        gpuSleeping = false;
        writeResult = (true, null);
        Assert.Equal(GpuClockEnsureResult.Applied, await Run());
        Assert.Equal(3, writeCalls);
    }

    [Fact]
    public async Task TelemetryPoller_WatchdogCooldown_AdvancesOnAppliedAndNvapiError_NotOnSkipped()
    {
        Assert.True(TelemetryPoller.ShouldAdvanceGpuWatchdogCooldown(GpuClockEnsureResult.Applied));
        Assert.True(TelemetryPoller.ShouldAdvanceGpuWatchdogCooldown(GpuClockEnsureResult.NotNeeded));
        Assert.True(TelemetryPoller.ShouldAdvanceGpuWatchdogCooldown(GpuClockEnsureResult.NvapiError));
        Assert.False(TelemetryPoller.ShouldAdvanceGpuWatchdogCooldown(GpuClockEnsureResult.Skipped));

        long nowMs = 50_000;
        var nextOutcome = GpuClockEnsureResult.NvapiError;
        var calls = new List<PowerProfile>();

        using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange)
        {
            SkipHostSideEffectsForTest = true,
            EnsureGpuClocksOverrideForTest = profile =>
            {
                calls.Add(profile);
                return Task.FromResult(nextOutcome);
            }
        };

        using var cts = new CancellationTokenSource();
        using var poller = new TelemetryPoller(engine, cts.Token)
        {
            SkipExternalProbesForTest = true,
            UseHostGpuWatchdogForTest = true,
            TickCountMsProviderForTest = () => nowMs,
            IsGpuSleepingOverrideForTest = () => false,
            IsGpuClockWatchdogNeededOverrideForTest = () => true
        };

        // 1. NvapiError on awake D0 GPU MUST advance the 30s cooldown so it does NOT spam every 1.5s
        await poller.PollHardwareOnceAsync();
        Assert.Single(calls);

        nowMs += 1_500;
        await poller.PollHardwareOnceAsync();
        Assert.Single(calls);

        nowMs += TelemetryPoller.GpuClockWatchdogIntervalMs - 1_501;
        await poller.PollHardwareOnceAsync();
        Assert.Single(calls);

        // 2. Once 30s elapses, next tick tries again; if it returns Skipped (D3 dip), cooldown does NOT advance
        nextOutcome = GpuClockEnsureResult.Skipped;
        nowMs += 1;
        await poller.PollHardwareOnceAsync();
        Assert.Equal(2, calls.Count);

        // Retries immediately on next 1.5s tick because Skipped did not advance the cooldown
        nextOutcome = GpuClockEnsureResult.Applied;
        nowMs += 1_500;
        await poller.PollHardwareOnceAsync();
        Assert.Equal(3, calls.Count);

        // 3. After Applied, 30s cooldown is active again
        nowMs += TelemetryPoller.GpuClockWatchdogIntervalMs - 1;
        await poller.PollHardwareOnceAsync();
        Assert.Equal(3, calls.Count);

        // 4. Busy _powerGate returns Skipped without blocking and does NOT advance the 30s cooldown
        nowMs += 1;
        await engine.PowerGateForTest.WaitAsync(cts.Token);
        try
        {
            var direct = await engine.TryRunGpuClockWatchdogAsync(cts.Token);
            Assert.Equal(GpuClockEnsureResult.Skipped, direct);

            await poller.PollHardwareOnceAsync();
            Assert.Equal(3, calls.Count);
        }
        finally
        {
            engine.PowerGateForTest.Release();
        }

        // Next free tick (+1.5s) runs immediately
        nowMs += 1_500;
        await poller.PollHardwareOnceAsync();
        Assert.Equal(4, calls.Count);
    }

    // -------------------------------------------------------------------------
    // 2. EcProbe probeVersion bumped to 16 for Stage 6 legacy NitroSense 3.1 diagnostics
    // -------------------------------------------------------------------------

    [Fact]
    public void EcProbe_ProbeVersion_IsBumpedTo16InReportHeader_AndBuildsV16DiagnosticFields()
    {
        Assert.Equal(16, EcProbe.ProbeVersion);

        var header = EcProbe.CreateReportHeader();
        Assert.Equal(16, header["probeVersion"]);
        Assert.Equal(true, header["readOnly"]);

        var smbios = new AcerSmbios(
            GamingMajor: 2,
            GamingMinor: 0x53,
            GamingRecords: new[] { new AcerSmbiosRecord((byte)AcerGamingRecord.KeyboardColor, 2) },
            HotkeyFunctions: Array.Empty<AcerHotkeyRecord>(),
            LegacyRgbKeyboard: true);
        var wmi = new AcerWmiSurface(
            GamingClassPresent: true,
            ActionClassPresent: true,
            GamingMethods: new[] { AcerWmiProtocol.SetGamingRgbKb, AcerWmiProtocol.SetGamingKBBacklight },
            SupportedProfiles: Array.Empty<PowerProfile>(),
            ActionFunction: AcerActionFunction.CoolBoost);
        var caps = new AcerCapabilities("Acer", "Nitro AN515-57", "V1.20", smbios, wmi, null, AcerModelProfile.Unknown);

        var sections = EcProbe.BuildV16DiagnosticSections(
            caps,
            powerMode0BRaw: 0x0100UL,
            activeWindowsSchemeGuid: "381b4222-f694-41f0-9685-ff5bb260df2e",
            activeWindowsPlanProfile: PowerProfile.Balanced,
            acerAgentBkHotkey: null,
            nitroSense3BkHotkey: 0x84);

        Assert.Equal(true, sections.Smbios["legacyRgbKeyboard"]);
        Assert.Equal(false, sections.Wmi["hasGetGamingRgbKb"]);
        Assert.Equal("Balanced(1)", sections.Wmi["currentPowerMode0B"]);
        Assert.Equal("WindowsPowerPlan", sections.Wmi["powerModeChannel"]);
        Assert.Equal("381b4222-f694-41f0-9685-ff5bb260df2e", sections.Power["activeWindowsSchemeGuid"]);
        Assert.Equal(0x84, sections.Registry["nitroSense3BkHotkey"]);
    }

    // -------------------------------------------------------------------------
    // 3. NitroKeyHook.EnumerateRawHidReports unsigned ulong bounds check
    // -------------------------------------------------------------------------

    [Fact]
    public void NitroKeyHook_EnumerateRawHidReports_HandlesNormalReportsAndUnsignedOverflowEdgeCases()
    {
        const uint HeaderSize = 24;

        static byte[] BuildRawHidBuffer(uint dwType, uint headerSize, uint dwSizeHid, uint dwCount, params byte[] payload)
        {
            var buf = new byte[headerSize + 8 + payload.Length];
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), dwType);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan((int)headerSize, 4), dwSizeHid);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan((int)headerSize + 4, 4), dwCount);
            payload.CopyTo(buf, (int)headerSize + 8);
            return buf;
        }

        static List<AcerRawHidEventKind> Collect(byte[] buffer, uint headerSize = HeaderSize)
        {
            var events = new List<AcerRawHidEventKind>();
            NitroKeyHook.EnumerateRawHidReports(buffer, headerSize, report =>
                events.Add(NitroKeyHook.ParseAcerGamingHidReport(report)));
            return events;
        }

        // 1. Multi-report batch preserving existing Nitro, Mode, and Backlight Fn reports
        var batch = BuildRawHidBuffer(
            dwType: 2,
            headerSize: HeaderSize,
            dwSizeHid: 3,
            dwCount: 6,
            0x04, 0x81, 0xFF, // NitroKey
            0x04, 0x85, 0xFF, // ModeKey
            0x04, 0x7C, 0xFF, // BacklightBrightnessUp
            0x04, 0x7D, 0xFF, // BacklightBrightnessDown
            0x04, 0x89, 0xFF, // BacklightAutoOffDisabled
            0x04, 0x8A, 0xFF  // BacklightAutoOffEnabled
        );
        Assert.Equal(
            new[]
            {
                AcerRawHidEventKind.NitroKey,
                AcerRawHidEventKind.ModeKey,
                AcerRawHidEventKind.BacklightBrightnessUp,
                AcerRawHidEventKind.BacklightBrightnessDown,
                AcerRawHidEventKind.BacklightAutoOffDisabled,
                AcerRawHidEventKind.BacklightAutoOffEnabled
            },
            Collect(batch));

        // 2. Signed-int overflow payloads MUST NOT throw or dispatch out-of-bounds spans
        Assert.Empty(Collect(BuildRawHidBuffer(2, HeaderSize, uint.MaxValue, 2, 0x04, 0x81, 0xFF)));
        Assert.Empty(Collect(BuildRawHidBuffer(2, HeaderSize, 0x8000_0000u, 2, 0x04, 0x81, 0xFF)));
        Assert.Empty(Collect(BuildRawHidBuffer(2, HeaderSize, 0x8000_0001u, 1, 0x04, 0x81, 0xFF)));
        Assert.Empty(Collect(BuildRawHidBuffer(2, HeaderSize, (uint)int.MaxValue, 2, 0x04, 0x81, 0xFF)));

        // 3. Huge dwCount with small valid dwSizeHid stops cleanly at buffer end (no hang or wrap)
        var hugeCount = BuildRawHidBuffer(
            2, HeaderSize, dwSizeHid: 3, dwCount: uint.MaxValue,
            0x04, 0x81, 0xFF,
            0x04, 0x85, 0xFF);
        Assert.Equal(
            new[] { AcerRawHidEventKind.NitroKey, AcerRawHidEventKind.ModeKey },
            Collect(hugeCount));

        // 4. Truncated trailing report is skipped while complete leading report is dispatched
        var truncated = BuildRawHidBuffer(
            2, HeaderSize, dwSizeHid: 4, dwCount: 2,
            0x04, 0x85, 0xFF, 0x00,
            0x04, 0x81);
        Assert.Equal(new[] { AcerRawHidEventKind.ModeKey }, Collect(truncated));

        // 5. Malformed headerSize (uint.MaxValue / < 4) and non-HID dwType are rejected cleanly
        Assert.Empty(Collect(batch, headerSize: uint.MaxValue));
        Assert.Empty(Collect(batch, headerSize: 2));
        Assert.Empty(Collect(BuildRawHidBuffer(dwType: 1, HeaderSize, 3, 1, 0x04, 0x81, 0xFF)));

        // 6. Fallback path (dwSizeHid == 0 or dwCount == 0) still dispatches remaining raw payload
        Assert.Equal(
            new[] { AcerRawHidEventKind.NitroKey },
            Collect(BuildRawHidBuffer(2, HeaderSize, dwSizeHid: 0, dwCount: 0, 0x04, 0x81, 0xFF)));
    }

    // -------------------------------------------------------------------------
    // 4. AcerKeyboard HidP_GetCaps try/catch + monotonic cache generation
    // -------------------------------------------------------------------------

    [Fact]
    public void AcerKeyboard_TryReadHidCaps_CatchesExceptionAndCleansUpResources()
    {
        var preparsedToken = new IntPtr(0x1234);

        // Case A: HidP_GetCaps throws -> returns false, frees preparsed, disposes handle
        var handleA = new TrackingDisposable();
        IntPtr freedA = IntPtr.Zero;
        bool okA = AcerKeyboard.TryReadHidCaps<int>(
            preparsedToken,
            handleA,
            getCaps: _ => throw new ExternalException("Simulated HidP_GetCaps native failure"),
            freePreparsed: p => freedA = p,
            out var capsA);
        Assert.False(okA);
        Assert.Equal(0, capsA);
        Assert.Equal(preparsedToken, freedA);
        Assert.Equal(1, handleA.DisposeCount);

        // Case B: HidP_GetCaps returns negative status -> returns false, frees preparsed, disposes handle
        var handleB = new TrackingDisposable();
        IntPtr freedB = IntPtr.Zero;
        bool okB = AcerKeyboard.TryReadHidCaps<int>(
            preparsedToken,
            handleB,
            getCaps: _ => (-1, 42),
            freePreparsed: p => freedB = p,
            out var capsB);
        Assert.False(okB);
        Assert.Equal(0, capsB);
        Assert.Equal(preparsedToken, freedB);
        Assert.Equal(1, handleB.DisposeCount);

        // Case C: HidP_GetCaps succeeds -> returns true with caps, transfers ownership (no premature free/dispose)
        var handleC = new TrackingDisposable();
        IntPtr freedC = IntPtr.Zero;
        bool okC = AcerKeyboard.TryReadHidCaps<int>(
            preparsedToken,
            handleC,
            getCaps: _ => (0x00110000, 99),
            freePreparsed: p => freedC = p,
            out var capsC);
        Assert.True(okC);
        Assert.Equal(99, capsC);
        Assert.Equal(IntPtr.Zero, freedC);
        Assert.Equal(0, handleC.DisposeCount);
    }

    [Fact]
    public async Task AcerKeyboard_InvalidateCache_DuringInFlightProbe_DiscardsStaleResult()
    {
        AcerKeyboard.CachedDeviceOverrideForTest = null;
        AcerKeyboard.InvalidateCache();

        using var probeEntered = new ManualResetEventSlim(false);
        using var allowProbeFinish = new ManualResetEventSlim(false);
        int probeCalls = 0;

        var staleDevice = new AcerKeyboard.CachedDeviceInfo(
            Path: @"\\?\hid#stale", VendorId: 0x0CF2, ProductId: 0x0001, ReportLength: 16, ZoneCount: 4, HasLidDevice: false);
        var freshDevice = new AcerKeyboard.CachedDeviceInfo(
            Path: @"\\?\hid#fresh", VendorId: 0x0CF2, ProductId: 0x0002, ReportLength: 16, ZoneCount: 4, HasLidDevice: true);

        AcerKeyboard.ProbeDeviceOverrideForTest = () =>
        {
            int call = Interlocked.Increment(ref probeCalls);
            if (call == 1)
            {
                probeEntered.Set();
                Assert.True(allowProbeFinish.Wait(TimeSpan.FromSeconds(5)));
                return staleDevice;
            }
            return freshDevice;
        };

        try
        {
            long genBefore = AcerKeyboard.CacheGenerationForTest;

            // Start uncached probe on background thread; it pauses outside CacheGate
            var staleTask = Task.Run(() => AcerKeyboard.GetCachedOrProbe());
            Assert.True(probeEntered.Wait(TimeSpan.FromSeconds(5)));

            // InvalidateCache() MUST acquire CacheGate immediately (not held across HID I/O) and bump generation
            AcerKeyboard.InvalidateCache();
            Assert.True(AcerKeyboard.CacheGenerationForTest > genBefore);

            // Release the stale in-flight probe; its stale result MUST be discarded and NOT populate cache
            allowProbeFinish.Set();
            var staleResult = await staleTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Null(staleResult);
            Assert.False(AcerKeyboard.IsCachePopulatedForTest);
            Assert.Equal(1, Volatile.Read(ref probeCalls));

            // Subsequent call runs a fresh probe and caches freshDevice
            var freshResult = AcerKeyboard.GetCachedOrProbe();
            Assert.Equal(freshDevice, freshResult);
            Assert.True(AcerKeyboard.IsCachePopulatedForTest);
            Assert.Equal(2, Volatile.Read(ref probeCalls));

            // Next call hits the cache without probing again
            Assert.Equal(freshDevice, AcerKeyboard.GetCachedOrProbe());
            Assert.Equal(2, Volatile.Read(ref probeCalls));
        }
        finally
        {
            allowProbeFinish.Set();
            AcerKeyboard.ProbeDeviceOverrideForTest = null;
            AcerKeyboard.CachedDeviceOverrideForTest = null;
            AcerKeyboard.InvalidateCache();
        }
    }

    // -------------------------------------------------------------------------
    // 5. HandleResumeAsync targeted NVIDIA DDS re-probe & NvidiaDds.HasDefinitiveResult
    // -------------------------------------------------------------------------

    [Fact]
    public void NvidiaDds_HasDefinitiveResult_TracksD3TransientAndLatchedStates()
    {
        try
        {
            bool asleep = true;
            string? dllPath = @"C:\fake\nvcpl.dll";
            bool? probeReturn = null;
            int probeCalls = 0;

            NvidiaDds.ResetForTest();
            NvidiaDds.IsGpuAsleepOverrideForTest = () => asleep;
            NvidiaDds.ResolveNvCplPathOverrideForTest = () => dllPath;
            NvidiaDds.ProbeOverrideForTest = (_, _) =>
            {
                probeCalls++;
                return probeReturn;
            };

            // 1. D3 asleep -> returns null, does NOT probe, HasDefinitiveResult remains false
            Assert.False(NvidiaDds.HasDefinitiveResult);
            Assert.Null(NvidiaDds.IsSupported());
            Assert.Equal(0, probeCalls);
            Assert.False(NvidiaDds.HasDefinitiveResult);

            // 2. Awake, transient null -> returns null, HasDefinitiveResult remains false (allows later retry)
            asleep = false;
            probeReturn = null;
            Assert.Null(NvidiaDds.IsSupported());
            Assert.Equal(1, probeCalls);
            Assert.False(NvidiaDds.HasDefinitiveResult);

            // 3. Awake, definitive true -> latches true and sets HasDefinitiveResult = true
            probeReturn = true;
            Assert.True(NvidiaDds.IsSupported());
            Assert.Equal(2, probeCalls);
            Assert.True(NvidiaDds.HasDefinitiveResult);

            // Cached thereafter without re-probing
            Assert.True(NvidiaDds.IsSupported());
            Assert.Equal(2, probeCalls);

            // 4. Definitive false -> latches false and sets HasDefinitiveResult = true
            NvidiaDds.ResetForTest();
            probeReturn = false;
            Assert.False(NvidiaDds.IsSupported());
            Assert.True(NvidiaDds.HasDefinitiveResult);

            // 5. Missing nvcpl.dll -> latches null and sets HasDefinitiveResult = true
            NvidiaDds.ResetForTest();
            dllPath = null;
            Assert.Null(NvidiaDds.IsSupported());
            Assert.True(NvidiaDds.HasDefinitiveResult);
        }
        finally
        {
            NvidiaDds.IsGpuAsleepOverrideForTest = null;
            NvidiaDds.ResolveNvCplPathOverrideForTest = null;
            NvidiaDds.ProbeOverrideForTest = null;
            NvidiaDds.ResetForTest();
        }
    }

    [Fact]
    public async Task HandleResumeAsync_ReprobesNvidiaDdsOnlyWhenPendingAndAwake_AndUpdatesState()
    {
        static NHelperEngine CreateResumeEngine()
        {
            var engine = NHelperEngine.CreateUninitializedForTest(hasNvidiaGpu: true);
            engine.SetPowerModeOverrideForTest = _ => Task.CompletedTask;
            engine.SetFansWithSettleOverrideForTest = (_, _, _) => Task.FromResult(true);
            engine.ClampModeOverrideForTest = (p, _) => p;
            return engine;
        }

        // Case 1: Already IsAdvancedOptimus (via WMI HasAutomaticDds fallback while dGPU slept at boot)
        // -> HandleResumeAsync skips DDS re-probe and NEVER regresses HasAutomaticDds state
        using (var engine = CreateResumeEngine())
        {
            await engine.ProbeSecondaryInitialHardwareStateForTestAsync(
                new NHelperEngine.SecondaryHardwareProbeDeps(
                    IsNvidiaDdsSupported: () => null,
                    ReadGpuMuxAsync: () => Task.FromResult<GpuMuxState?>(new GpuMuxState(Mask: 7, Mode: 3))));
            Assert.True(engine.IsAdvancedOptimus);
            Assert.False(engine.GpuMuxSupported);

            int ddsCalls = 0;
            engine.ResumeGpuAsleepOverrideForTest = () => false;
            engine.ResumeNvidiaDdsHasDefinitiveResultOverrideForTest = () => false;
            engine.ResumeNvidiaDdsIsSupportedOverrideForTest = () =>
            {
                ddsCalls++;
                return false;
            };

            await engine.HandleResumeForTestAsync();
            Assert.Equal(0, ddsCalls);
            Assert.True(engine.IsAdvancedOptimus);
            Assert.False(engine.GpuMuxSupported);
        }

        // Case 2: !IsAdvancedOptimus but NvidiaDds.HasDefinitiveResult == true -> skips re-probe
        using (var engine = CreateResumeEngine())
        {
            await engine.ProbeSecondaryInitialHardwareStateForTestAsync(
                new NHelperEngine.SecondaryHardwareProbeDeps(
                    IsNvidiaDdsSupported: () => false,
                    ReadGpuMuxAsync: () => Task.FromResult<GpuMuxState?>(new GpuMuxState(Mask: 3, Mode: 2))));
            Assert.False(engine.IsAdvancedOptimus);
            Assert.True(engine.GpuMuxSupported);

            int ddsCalls = 0;
            engine.ResumeGpuAsleepOverrideForTest = () => false;
            engine.ResumeNvidiaDdsHasDefinitiveResultOverrideForTest = () => true;
            engine.ResumeNvidiaDdsIsSupportedOverrideForTest = () =>
            {
                ddsCalls++;
                return true;
            };

            await engine.HandleResumeForTestAsync();
            Assert.Equal(0, ddsCalls);
            Assert.False(engine.IsAdvancedOptimus);
            Assert.True(engine.GpuMuxSupported);
        }

        // Case 3: !IsAdvancedOptimus && !HasDefinitiveResult -> respects D3 sleep guard, handles null/false/throw safely,
        // and updates IsAdvancedOptimus = true, GpuMuxSupported = false + StateChanged when DDS resolves to true
        using (var engine = CreateResumeEngine())
        {
            await engine.ProbeSecondaryInitialHardwareStateForTestAsync(
                new NHelperEngine.SecondaryHardwareProbeDeps(
                    IsNvidiaDdsSupported: () => null,
                    ReadGpuMuxAsync: () => Task.FromResult<GpuMuxState?>(new GpuMuxState(Mask: 3, Mode: 2))));
            Assert.False(engine.IsAdvancedOptimus);
            Assert.True(engine.GpuMuxSupported);

            bool gpuAsleep = true;
            bool hasDefinitive = false;
            Func<bool?> probeAction = () => true;
            int ddsCalls = 0;
            int stateChangedCount = 0;

            engine.ResumeGpuAsleepOverrideForTest = () => gpuAsleep;
            engine.ResumeNvidiaDdsHasDefinitiveResultOverrideForTest = () => hasDefinitive;
            engine.ResumeNvidiaDdsIsSupportedOverrideForTest = () =>
            {
                ddsCalls++;
                return probeAction();
            };
            engine.StateChanged += () => stateChangedCount++;

            // 3a. dGPU asleep in D3 -> skipped (never wakes dGPU)
            await engine.HandleResumeForTestAsync();
            Assert.Equal(0, ddsCalls);
            Assert.False(engine.IsAdvancedOptimus);
            Assert.True(engine.GpuMuxSupported);

            // 3b. Awake, probe throws -> non-throwing, state preserved
            gpuAsleep = false;
            probeAction = () => throw new InvalidOperationException("Simulated transient failure");
            await engine.HandleResumeForTestAsync();
            Assert.Equal(1, ddsCalls);
            Assert.False(engine.IsAdvancedOptimus);
            Assert.True(engine.GpuMuxSupported);

            // 3c. Awake, probe returns null -> state preserved
            probeAction = () => null;
            await engine.HandleResumeForTestAsync();
            Assert.Equal(2, ddsCalls);
            Assert.False(engine.IsAdvancedOptimus);
            Assert.True(engine.GpuMuxSupported);

            // 3d. Awake, probe returns false -> state preserved
            probeAction = () => false;
            await engine.HandleResumeForTestAsync();
            Assert.Equal(3, ddsCalls);
            Assert.False(engine.IsAdvancedOptimus);
            Assert.True(engine.GpuMuxSupported);

            // 3e. Awake, probe resolves to true -> sets IsAdvancedOptimus = true, GpuMuxSupported = false, triggers StateChanged
            int beforeTrueStateChanged = stateChangedCount;
            probeAction = () => true;
            await engine.HandleResumeForTestAsync();
            Assert.Equal(4, ddsCalls);
            Assert.True(engine.IsAdvancedOptimus);
            Assert.False(engine.GpuMuxSupported);
            Assert.Equal(beforeTrueStateChanged + 1, stateChangedCount);

            // 3f. Next resume skips re-probe now that IsAdvancedOptimus == true
            await engine.HandleResumeForTestAsync();
            Assert.Equal(4, ddsCalls);
        }

        // Case 4: End-to-end with real NvidiaDds.HasDefinitiveResult + NvidiaDds.IsSupported()
        try
        {
            bool gpuAsleep = true;
            int nativeProbeCalls = 0;

            NvidiaDds.ResetForTest();
            NvidiaDds.IsGpuAsleepOverrideForTest = () => gpuAsleep;
            NvidiaDds.ResolveNvCplPathOverrideForTest = () => @"C:\fake\nvcpl.dll";
            NvidiaDds.ProbeOverrideForTest = (_, _) =>
            {
                nativeProbeCalls++;
                return true;
            };

            using var engine = CreateResumeEngine();
            await engine.ProbeSecondaryInitialHardwareStateForTestAsync(
                new NHelperEngine.SecondaryHardwareProbeDeps(
                    IsNvidiaDdsSupported: NvidiaDds.IsSupported,
                    ReadGpuMuxAsync: () => Task.FromResult<GpuMuxState?>(new GpuMuxState(Mask: 3, Mode: 2))));

            Assert.False(engine.IsAdvancedOptimus);
            Assert.True(engine.GpuMuxSupported);
            Assert.False(NvidiaDds.HasDefinitiveResult);
            Assert.Equal(0, nativeProbeCalls);

            // Wire only the sleep override so HandleResumeAsync uses real NvidiaDds.HasDefinitiveResult & NvidiaDds.IsSupported()
            engine.ResumeGpuAsleepOverrideForTest = () => gpuAsleep;

            // Resume while still asleep -> skipped
            await engine.HandleResumeForTestAsync();
            Assert.Equal(0, nativeProbeCalls);
            Assert.False(NvidiaDds.HasDefinitiveResult);
            Assert.False(engine.IsAdvancedOptimus);

            // Resume once awake -> probes real NvidiaDds, latches HasDefinitiveResult, hides BIOS MUX
            gpuAsleep = false;
            int stateChanges = 0;
            engine.StateChanged += () => stateChanges++;
            await engine.HandleResumeForTestAsync();
            Assert.Equal(1, nativeProbeCalls);
            Assert.True(NvidiaDds.HasDefinitiveResult);
            Assert.True(engine.IsAdvancedOptimus);
            Assert.False(engine.GpuMuxSupported);
            Assert.Equal(1, stateChanges);
        }
        finally
        {
            NvidiaDds.IsGpuAsleepOverrideForTest = null;
            NvidiaDds.ResolveNvCplPathOverrideForTest = null;
            NvidiaDds.ProbeOverrideForTest = null;
            NvidiaDds.ResetForTest();
        }
    }

    private sealed class TrackingDisposable : IDisposable
    {
        public int DisposeCount { get; private set; }
        public void Dispose() => DisposeCount++;
    }
}
