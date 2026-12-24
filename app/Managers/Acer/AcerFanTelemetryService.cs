using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NHelper.Diagnostics;
using NHelper.Enums;
using NHelper.Helpers;

namespace NHelper.Managers.Acer;

internal sealed class AcerFanTelemetryService
{
    internal const int PowerModeFanSettleMs = 120;
    internal const int AutoReadbackSettleMs = 28;
    internal const int AutoRetryDelayMs = 30;
    internal const int WmiWriteSettleMs = 30;

    private readonly IAcerWmiTransport _transport;
    private readonly Func<bool> _isTurboSupported;
    private readonly Func<int, CancellationToken, Task> _delayAsync;
    private readonly object _readbackCacheGate = new();
    private bool? _hasGetGamingFanBehavior;
    private bool _topologyProbed;
    private AcerFanTopology? _fanTopology;
    private bool _unrecognizedAutoReadbackLogged;
    private bool _cpuOnlyAutoReadbackLogged;
    private readonly Dictionary<ulong, ulong> _loggedBehaviorRejections = new();
    private readonly HashSet<(ulong Primary, ulong Legacy)> _loggedBehaviorFallbacks = new();
    private readonly Dictionary<ulong, (bool TransportFailed, ulong GmOutput)> _loggedFanSpeedFailures = new();
    private bool _telemetryFailureLogged;

    private enum BehaviorWriteStatus
    {
        Accepted,
        TransportFailed,
        FirmwareRejected
    }

    private readonly record struct BehaviorWriteOutcome(
        bool Ok,
        ulong AppliedPayload,
        bool UsedLegacyFallback);

    private readonly record struct AutoReadbackOutcome(
        uint QueryInput,
        ulong? Raw,
        bool? Interpreted,
        bool CpuOnlyVerified);

    public AcerFanTelemetryService(
        IAcerWmiTransport transport,
        Func<bool>? isTurboSupported = null,
        Func<int, CancellationToken, Task>? delayAsync = null)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _isTurboSupported = isTurboSupported ?? (() => false);
        _delayAsync = delayAsync ?? (static (ms, ct) => Task.Delay(ms, ct));
    }

    public async Task<bool> SetFansAsync(FanProfile profile, int settleDelayMs = 0, CancellationToken ct = default)
    {
        if (profile is not (FanProfile.Auto or FanProfile.Max))
        {
            // Legacy Quiet/Medium values act as a fixed custom percentage.
            var speed = FanSafety.Clamp((int)profile);
            return await SetCustomFansCoreAsync(speed, speed, settleDelayMs, ct).ConfigureAwait(false);
        }

        if (settleDelayMs > 0)
            await _delayAsync(settleDelayMs, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        var mode = profile == FanProfile.Auto ? FanBehaviorMode.Auto : FanBehaviorMode.Max;

        var (topology, writeOutcome) = await Task.Run(() =>
        {
            var detected = GetFanTopology();
            var outcome = _transport.ExecuteLocked(() => InvokeFanBehaviorWithFallbackLocked(mode, detected));
            return (detected, outcome);
        }).ConfigureAwait(false);

        if (!writeOutcome.Ok || profile != FanProfile.Auto || ct.IsCancellationRequested || !SupportsFanBehaviorReadback())
            return writeOutcome.Ok;

        try
        {
            await _delayAsync(AutoReadbackSettleMs, ct).ConfigureAwait(false);
            var readback = await Task.Run(() =>
                _transport.ExecuteLocked(() => ReadAutoFanBehaviorLocked(topology))).ConfigureAwait(false);
            if (readback.Interpreted == true)
            {
                if (readback.CpuOnlyVerified)
                    LogCpuOnlyAutoReadbackOnce(readback.Raw, topology);
                return true;
            }

            if (readback.Interpreted == null)
            {
                LogUnrecognizedAutoReadbackOnce(readback);
                return true;
            }

            Logger.Warn(
                $"WMI: SetGamingFanBehavior(Auto, 0x{writeOutcome.AppliedPayload:X}) readback mismatch " +
                $"(gmInput=0x{readback.QueryInput:X}, gmOutput=0x{readback.Raw!.Value:X}); retrying Auto once.");

            await _delayAsync(AutoRetryDelayMs, ct).ConfigureAwait(false);
            var retryWriteOk = await Task.Run(() =>
                _transport.ExecuteLocked(() => InvokeFanBehaviorLocked(writeOutcome.AppliedPayload))).ConfigureAwait(false);
            if (!retryWriteOk)
                return false;

            await _delayAsync(AutoReadbackSettleMs, ct).ConfigureAwait(false);
            var retryReadback = await Task.Run(() =>
                _transport.ExecuteLocked(() => ReadAutoFanBehaviorLocked(topology))).ConfigureAwait(false);
            if (retryReadback.Interpreted == true)
            {
                if (retryReadback.CpuOnlyVerified)
                    LogCpuOnlyAutoReadbackOnce(retryReadback.Raw, topology);
                return true;
            }

            if (retryReadback.Interpreted != false)
                return true;

            if (!writeOutcome.UsedLegacyFallback &&
                GetAlternateAutoPayload(topology, writeOutcome.AppliedPayload) is { } altPayload)
            {
                Logger.Warn(
                    $"WMI: SetGamingFanBehavior(Auto, 0x{writeOutcome.AppliedPayload:X}) still mismatched after retry " +
                    $"(gmInput=0x{retryReadback.QueryInput:X}, gmOutput=0x{retryReadback.Raw!.Value:X}); " +
                    $"trying alternate payload 0x{altPayload:X}.");

                await _delayAsync(AutoRetryDelayMs, ct).ConfigureAwait(false);
                var altWriteOk = await Task.Run(() =>
                    _transport.ExecuteLocked(() => InvokeFanBehaviorLocked(altPayload))).ConfigureAwait(false);
                if (!altWriteOk)
                    return true;

                await _delayAsync(AutoReadbackSettleMs, ct).ConfigureAwait(false);
                var altReadback = await Task.Run(() =>
                    _transport.ExecuteLocked(() => ReadAutoFanBehaviorLocked(topology))).ConfigureAwait(false);
                if (altReadback.Interpreted == false)
                {
                    Logger.Warn(
                        $"WMI: SetGamingFanBehavior(Auto, 0x{altPayload:X}) still mismatched after alternate retry " +
                        $"(gmInput=0x{altReadback.QueryInput:X}, gmOutput=0x{altReadback.Raw!.Value:X}).");
                }
                else if (altReadback.Interpreted == true && altReadback.CpuOnlyVerified)
                {
                    LogCpuOnlyAutoReadbackOnce(altReadback.Raw, topology);
                }

                return true;
            }

            Logger.Warn(
                $"WMI: SetGamingFanBehavior(Auto) still mismatched after retry " +
                $"(gmInput=0x{retryReadback.QueryInput:X}, gmOutput=0x{retryReadback.Raw!.Value:X}).");

            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    public Task<bool> SetCustomFansAsync(int cpuSpeed, int gpuSpeed, int settleDelayMs = 0, CancellationToken ct = default)
    {
        // Clamp at the hardware boundary as well as in the UI so a stale registry value
        // or curve cannot request 0% or an out-of-range speed.
        cpuSpeed = FanSafety.Clamp(cpuSpeed);
        gpuSpeed = FanSafety.Clamp(gpuSpeed);

        return SetCustomFansCoreAsync(cpuSpeed, gpuSpeed, settleDelayMs, ct);
    }

    private async Task<bool> SetCustomFansCoreAsync(int cpuSpeed, int gpuSpeed, int settleDelayMs, CancellationToken ct)
    {
        if (settleDelayMs > 0)
            await _delayAsync(settleDelayMs, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        var (topology, behaviorOutcome) = await Task.Run(() =>
        {
            var detected = GetFanTopology();
            var outcome = _transport.ExecuteLocked(() => InvokeFanBehaviorWithFallbackLocked(FanBehaviorMode.Custom, detected));
            return (detected, outcome);
        }).ConfigureAwait(false);
        if (!behaviorOutcome.Ok)
            return false;

        var channels = GetSpeedChannels(topology, cpuSpeed, gpuSpeed);
        var allOk = true;
        foreach (var (device, percent) in channels)
        {
            await _delayAsync(WmiWriteSettleMs, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var channelOk = await Task.Run(() =>
                _transport.ExecuteLocked(() => InvokeFanSpeed(device, percent))).ConfigureAwait(false);
            allOk &= channelOk;
        }

        return allOk;
    }

    internal static bool? TryInterpretAutoReadback(ulong? raw)
    {
        if (raw is not { } value)
            return null;
        if ((value & AcerWmiProtocol.ByteMask) != 0)
            return null;
        if ((value >> 16) != 0)
            return null;

        var modeByte = (byte)((value >> 8) & 0xFF);
        if (modeByte == 0x00)
            return null;

        var cpuMode = modeByte & 0x03;
        var gpuMode = (modeByte >> 6) & 0x03;

        if (cpuMode is 2 or 3 || gpuMode is 2 or 3)
            return false;
        if ((modeByte & 0x3C) != 0)
            return null;
        if (cpuMode == 1 || gpuMode == 1)
            return true;

        return null;
    }

    internal static bool? TryInterpretAutoReadback(ulong? raw, uint queryMask)
    {
        if (raw is not { } value)
            return null;
        if ((value & AcerWmiProtocol.ByteMask) != 0)
            return null;

        var mask = queryMask & AcerWmiProtocol.FanMaskAllKnown;
        if (mask == 0)
            return null;

        var maxShift = (mask & AcerWmiProtocol.FanMaskGpu2) != 0 ? 18 : 16;
        if ((value >> maxShift) != 0)
            return null;

        var cpuMode = (int)((value >> 8) & 0x03);
        var sys1Mode = (int)((value >> 10) & 0x03);
        var sys2Mode = (int)((value >> 12) & 0x03);
        var gpu1Mode = (int)((value >> 14) & 0x03);
        var gpu2Mode = (int)((value >> 16) & 0x03);

        // Legacy combined query 0x0F is used on both 2-fan (CPU+GPU1, where SYS1/SYS2 read 0)
        // and 4-fan (CPU+SYS1+SYS2+GPU1) models. Require both CPU and GPU1 to confirm Auto,
        // while treating any active Max/Custom (2 or 3) bit as a mismatch.
        if (mask == AcerWmiProtocol.FanBehaviorQueryAll)
        {
            if (cpuMode is 2 or 3 || gpu1Mode is 2 or 3)
                return false;

            if (cpuMode == 1 && gpu1Mode == 1)
            {
                if (sys1Mode is 2 or 3 || sys2Mode is 2 or 3)
                    return false;
                return true;
            }

            return null;
        }

        bool anyMismatch = false;
        bool allAuto = true;
        bool unexpectedSysBits = false;

        if ((mask & AcerWmiProtocol.FanMaskCpu) != 0)
        {
            if (cpuMode is 2 or 3) anyMismatch = true;
            else if (cpuMode != 1) allAuto = false;
        }

        if ((mask & AcerWmiProtocol.FanMaskSys1) != 0)
        {
            if (sys1Mode is 2 or 3) anyMismatch = true;
            else if (sys1Mode != 1) allAuto = false;
        }
        else if (sys1Mode != 0)
        {
            unexpectedSysBits = true;
        }

        if ((mask & AcerWmiProtocol.FanMaskSys2) != 0)
        {
            if (sys2Mode is 2 or 3) anyMismatch = true;
            else if (sys2Mode != 1) allAuto = false;
        }
        else if (sys2Mode != 0)
        {
            unexpectedSysBits = true;
        }

        if ((mask & AcerWmiProtocol.FanMaskGpu1) != 0)
        {
            if (gpu1Mode is 2 or 3) anyMismatch = true;
            else if (gpu1Mode != 1) allAuto = false;
        }

        if ((mask & AcerWmiProtocol.FanMaskGpu2) != 0)
        {
            if (gpu2Mode is 2 or 3) anyMismatch = true;
            else if (gpu2Mode != 1) allAuto = false;
        }

        if (anyMismatch)
            return false;
        if (unexpectedSysBits)
            return null;

        return allAuto ? true : null;
    }

    private AcerFanTopology? GetFanTopology()
    {
        lock (_readbackCacheGate)
        {
            if (_topologyProbed)
                return _fanTopology;
        }

        // Probe outside _readbackCacheGate so _transport._gate is never nested under it.
        var raw = _transport.ReadGamingSensorRaw(AcerWmiProtocol.FanTopologyQuery);
        var detected = AcerWmiProtocol.TryParseFanTopology(raw, out var parsed)
            ? parsed
            : (AcerFanTopology?)null;

        var shouldCache = raw.HasValue || _transport.IsGamingAvailable();
        var shouldLog = false;
        if (shouldCache)
        {
            lock (_readbackCacheGate)
            {
                if (!_topologyProbed)
                {
                    _fanTopology = detected;
                    _topologyProbed = true;
                    shouldLog = detected.HasValue;
                }
                else
                {
                    detected = _fanTopology;
                }
            }
        }

        if (shouldLog && detected is { } topo && raw is { } rawValue)
        {
            Logger.Info(
                $"WMI: fan topology detected (cpu={topo.HasCpu}, gpu1={topo.HasGpu1}, gpu2={topo.HasGpu2}, " +
                $"sys1={topo.HasSys1}, sys2={topo.HasSys2}, mask=0x{topo.BehaviorMask:X2}, raw=0x{rawValue:X}).");
        }

        return detected;
    }

    private static ulong LegacyBehaviorPayload(FanBehaviorMode mode) => mode switch
    {
        FanBehaviorMode.Auto => AcerWmiProtocol.FanBehaviorAuto,
        FanBehaviorMode.Max => AcerWmiProtocol.FanBehaviorMax,
        FanBehaviorMode.Custom => AcerWmiProtocol.FanBehaviorCustom,
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, null)
    };

    private static ulong? GetAlternateAutoPayload(AcerFanTopology? topology, ulong appliedPayload)
    {
        if (topology is not { } topo)
            return null;

        var topologyPayload = AcerWmiProtocol.BuildFanBehaviorPayload(FanBehaviorMode.Auto, topo.BehaviorMask);
        if (topologyPayload == AcerWmiProtocol.FanBehaviorAuto)
            return null;

        return appliedPayload == topologyPayload
            ? AcerWmiProtocol.FanBehaviorAuto
            : topologyPayload;
    }

    private static (ulong DeviceMask, int Percent)[] GetSpeedChannels(
        AcerFanTopology? topology,
        int cpuSpeed,
        int gpuSpeed)
    {
        if (topology is { } topo)
        {
            var channels = new List<(ulong DeviceMask, int Percent)>(3);
            if (topo.HasCpu)
                channels.Add((AcerWmiProtocol.CpuFanDevice, cpuSpeed));
            if (topo.HasGpu1)
                channels.Add((AcerWmiProtocol.GpuFanDeviceB, gpuSpeed));
            if (topo.HasGpu2)
                channels.Add((AcerWmiProtocol.GpuFanDevice2, gpuSpeed));

            if (channels.Count > 0)
                return channels.ToArray();
        }

        return
        [
            (AcerWmiProtocol.CpuFanDevice, cpuSpeed),
            (AcerWmiProtocol.GpuFanDeviceA, gpuSpeed),
            (AcerWmiProtocol.GpuFanDeviceB, gpuSpeed)
        ];
    }

    private BehaviorWriteOutcome InvokeFanBehaviorWithFallbackLocked(
        FanBehaviorMode mode,
        AcerFanTopology? topology)
    {
        var legacyPayload = LegacyBehaviorPayload(mode);
        var primaryPayload = topology is { } topo
            ? AcerWmiProtocol.BuildFanBehaviorPayload(mode, topo.BehaviorMask)
            : legacyPayload;

        var primaryStatus = InvokeFanBehaviorDetailedLocked(primaryPayload);
        if (primaryStatus == BehaviorWriteStatus.Accepted)
        {
            if (primaryPayload != legacyPayload)
            {
                lock (_readbackCacheGate)
                {
                    _loggedBehaviorFallbacks.Remove((primaryPayload, legacyPayload));
                }
            }

            return new BehaviorWriteOutcome(Ok: true, AppliedPayload: primaryPayload, UsedLegacyFallback: false);
        }

        if (primaryStatus == BehaviorWriteStatus.FirmwareRejected && primaryPayload != legacyPayload)
        {
            bool shouldLog;
            lock (_readbackCacheGate)
            {
                shouldLog = _loggedBehaviorFallbacks.Add((primaryPayload, legacyPayload));
            }

            if (shouldLog)
            {
                Logger.Info(
                    $"WMI: SetGamingFanBehavior(0x{primaryPayload:X}) rejected; falling back to legacy payload 0x{legacyPayload:X}.");
            }

            if (InvokeFanBehaviorDetailedLocked(legacyPayload) == BehaviorWriteStatus.Accepted)
                return new BehaviorWriteOutcome(Ok: true, AppliedPayload: legacyPayload, UsedLegacyFallback: true);
        }

        return new BehaviorWriteOutcome(Ok: false, AppliedPayload: primaryPayload, UsedLegacyFallback: false);
    }

    private bool InvokeFanBehaviorLocked(ulong payload) =>
        InvokeFanBehaviorDetailedLocked(payload) == BehaviorWriteStatus.Accepted;

    private BehaviorWriteStatus InvokeFanBehaviorDetailedLocked(ulong payload)
    {
        if (!_transport.TryInvokeGamingRaw(AcerWmiProtocol.SetGamingFanBehavior, payload, out var raw))
            return BehaviorWriteStatus.TransportFailed;

        if (raw is { } value && (value & AcerWmiProtocol.ByteMask) != 0)
        {
            bool shouldLog;
            lock (_readbackCacheGate)
            {
                if (_loggedBehaviorRejections.TryGetValue(payload, out var prev) && prev == value)
                {
                    shouldLog = false;
                }
                else
                {
                    _loggedBehaviorRejections[payload] = value;
                    shouldLog = true;
                }
            }

            if (shouldLog)
                Logger.Warn($"WMI: SetGamingFanBehavior(0x{payload:X}) rejected by firmware (gmOutput=0x{value:X}).");

            return BehaviorWriteStatus.FirmwareRejected;
        }

        lock (_readbackCacheGate)
        {
            _loggedBehaviorRejections.Remove(payload);
        }

        return BehaviorWriteStatus.Accepted;
    }

    private bool SupportsFanBehaviorReadback()
    {
        lock (_readbackCacheGate)
        {
            if (_hasGetGamingFanBehavior is { } cached)
                return cached;
        }

        // Probe outside _readbackCacheGate so _transport._gate is never nested under it.
        if (!_transport.TryGetClassMethods(AcerWmiProtocol.GamingClass, out var methods))
            return false;

        var present = false;
        foreach (var method in methods)
        {
            if (string.Equals(method, AcerWmiProtocol.GetGamingFanBehavior, StringComparison.OrdinalIgnoreCase))
            {
                present = true;
                break;
            }
        }

        lock (_readbackCacheGate)
        {
            _hasGetGamingFanBehavior = present;
        }

        return present;
    }

    private AutoReadbackOutcome ReadAutoFanBehaviorLocked(AcerFanTopology? topology)
    {
        if (topology is { } topo)
            return ReadAutoFanBehaviorWithTopologyLocked(topo);

        var allRaw = _transport.ReadGamingMethod(
            AcerWmiProtocol.GetGamingFanBehavior,
            AcerWmiProtocol.FanBehaviorQueryAll,
            logFailure: false);
        if (!(allRaw is { } allValue && (allValue & AcerWmiProtocol.ByteMask) != 0))
        {
            return new AutoReadbackOutcome(
                AcerWmiProtocol.FanBehaviorQueryAll,
                allRaw,
                TryInterpretAutoReadback(allRaw, AcerWmiProtocol.FanBehaviorQueryAll),
                CpuOnlyVerified: false);
        }

        // 0x0F rejected with a non-zero status byte: fall back to CPU (0x01), then verify GPU (0x08 -> 0x04 -> 0x02).
        var cpuRaw = _transport.ReadGamingMethod(
            AcerWmiProtocol.GetGamingFanBehavior,
            AcerWmiProtocol.FanBehaviorQueryCpu,
            logFailure: false);
        var cpuInterpreted = TryInterpretAutoReadback(cpuRaw, AcerWmiProtocol.FanBehaviorQueryCpu);
        if (cpuInterpreted != true)
        {
            return new AutoReadbackOutcome(
                AcerWmiProtocol.FanBehaviorQueryCpu,
                cpuRaw,
                cpuInterpreted,
                CpuOnlyVerified: false);
        }

        if (TryReadGpuAutoFallbackLocked(includeGpu1: true) is { } gpuOutcome)
            return gpuOutcome;

        return new AutoReadbackOutcome(
            AcerWmiProtocol.FanBehaviorQueryCpu,
            cpuRaw,
            Interpreted: true,
            CpuOnlyVerified: true);
    }

    private AutoReadbackOutcome ReadAutoFanBehaviorWithTopologyLocked(AcerFanTopology topo)
    {
        var primaryQuery = topo.BehaviorMask;
        var primaryRaw = _transport.ReadGamingMethod(
            AcerWmiProtocol.GetGamingFanBehavior,
            primaryQuery,
            logFailure: false);
        var primaryInterpreted = TryInterpretAutoReadback(primaryRaw, primaryQuery);
        if (primaryInterpreted.HasValue)
        {
            return new AutoReadbackOutcome(
                primaryQuery,
                primaryRaw,
                primaryInterpreted,
                CpuOnlyVerified: false);
        }

        // Primary topology mask failed or returned unrecognized bits (e.g. 0x0000): fall back to legacy 0x0F if different.
        if (primaryQuery != AcerWmiProtocol.FanBehaviorQueryAll)
        {
            var allRaw = _transport.ReadGamingMethod(
                AcerWmiProtocol.GetGamingFanBehavior,
                AcerWmiProtocol.FanBehaviorQueryAll,
                logFailure: false);
            var allInterpreted = TryInterpretAutoReadback(allRaw, AcerWmiProtocol.FanBehaviorQueryAll);
            if (allInterpreted.HasValue)
            {
                return new AutoReadbackOutcome(
                    AcerWmiProtocol.FanBehaviorQueryAll,
                    allRaw,
                    allInterpreted,
                    CpuOnlyVerified: false);
            }
        }

        // Combined queries failed: per-fan fallback for detected fans.
        ulong? cpuRaw = null;
        bool cpuVerified = false;
        uint lastVerifiedQuery = primaryQuery;
        ulong? lastVerifiedRaw = primaryRaw;

        if (topo.HasCpu && primaryQuery != AcerWmiProtocol.FanBehaviorQueryCpu)
        {
            cpuRaw = _transport.ReadGamingMethod(
                AcerWmiProtocol.GetGamingFanBehavior,
                AcerWmiProtocol.FanBehaviorQueryCpu,
                logFailure: false);
            var cpuInterpreted = TryInterpretAutoReadback(cpuRaw, AcerWmiProtocol.FanBehaviorQueryCpu);
            if (cpuInterpreted != true)
            {
                return new AutoReadbackOutcome(
                    AcerWmiProtocol.FanBehaviorQueryCpu,
                    cpuRaw,
                    cpuInterpreted,
                    CpuOnlyVerified: false);
            }

            cpuVerified = true;
            lastVerifiedQuery = AcerWmiProtocol.FanBehaviorQueryCpu;
            lastVerifiedRaw = cpuRaw;
        }

        bool gpu1Verified = false;
        if (topo.HasGpu1)
        {
            if (TryReadGpuAutoFallbackLocked(includeGpu1: primaryQuery != AcerWmiProtocol.FanBehaviorQueryGpu1) is { } gpuOutcome)
            {
                if (gpuOutcome.Interpreted != true)
                    return gpuOutcome;

                gpu1Verified = true;
                lastVerifiedQuery = gpuOutcome.QueryInput;
                lastVerifiedRaw = gpuOutcome.Raw;
            }
        }

        if (topo.HasGpu2 && primaryQuery != AcerWmiProtocol.FanBehaviorQueryGpu2)
        {
            var gpu2Raw = _transport.ReadGamingMethod(
                AcerWmiProtocol.GetGamingFanBehavior,
                AcerWmiProtocol.FanBehaviorQueryGpu2,
                logFailure: false);
            var gpu2Interpreted = TryInterpretAutoReadback(gpu2Raw, AcerWmiProtocol.FanBehaviorQueryGpu2);
            if (gpu2Interpreted == false)
            {
                return new AutoReadbackOutcome(
                    AcerWmiProtocol.FanBehaviorQueryGpu2,
                    gpu2Raw,
                    false,
                    CpuOnlyVerified: false);
            }

            if (gpu2Interpreted == true)
            {
                lastVerifiedQuery = AcerWmiProtocol.FanBehaviorQueryGpu2;
                lastVerifiedRaw = gpu2Raw;
            }
        }

        if (topo.HasGpu1 && !gpu1Verified)
        {
            if (cpuVerified)
            {
                return new AutoReadbackOutcome(
                    AcerWmiProtocol.FanBehaviorQueryCpu,
                    cpuRaw,
                    Interpreted: true,
                    CpuOnlyVerified: true);
            }

            return new AutoReadbackOutcome(
                primaryQuery,
                primaryRaw,
                Interpreted: null,
                CpuOnlyVerified: false);
        }

        if (cpuVerified || gpu1Verified || lastVerifiedRaw != primaryRaw)
        {
            return new AutoReadbackOutcome(
                lastVerifiedQuery,
                lastVerifiedRaw,
                Interpreted: true,
                CpuOnlyVerified: false);
        }

        return new AutoReadbackOutcome(
            primaryQuery,
            primaryRaw,
            Interpreted: null,
            CpuOnlyVerified: false);
    }

    private AutoReadbackOutcome? TryReadGpuAutoFallbackLocked(bool includeGpu1)
    {
        if (includeGpu1)
        {
            var gpu1Raw = _transport.ReadGamingMethod(
                AcerWmiProtocol.GetGamingFanBehavior,
                AcerWmiProtocol.FanBehaviorQueryGpu1,
                logFailure: false);
            var gpu1Interpreted = TryInterpretAutoReadback(gpu1Raw, AcerWmiProtocol.FanBehaviorQueryGpu1);
            if (gpu1Interpreted.HasValue)
            {
                return new AutoReadbackOutcome(
                    AcerWmiProtocol.FanBehaviorQueryGpu1,
                    gpu1Raw,
                    gpu1Interpreted,
                    CpuOnlyVerified: false);
            }
        }

        var gpuBRaw = _transport.ReadGamingMethod(
            AcerWmiProtocol.GetGamingFanBehavior,
            AcerWmiProtocol.FanBehaviorQueryGpuB,
            logFailure: false);
        var gpuBInterpreted = TryInterpretAutoReadback(gpuBRaw);
        if (gpuBInterpreted.HasValue)
        {
            return new AutoReadbackOutcome(
                AcerWmiProtocol.FanBehaviorQueryGpuB,
                gpuBRaw,
                gpuBInterpreted,
                CpuOnlyVerified: false);
        }

        var gpuARaw = _transport.ReadGamingMethod(
            AcerWmiProtocol.GetGamingFanBehavior,
            AcerWmiProtocol.FanBehaviorQueryGpuA,
            logFailure: false);
        var gpuAInterpreted = TryInterpretAutoReadback(gpuARaw);
        if (gpuAInterpreted.HasValue)
        {
            return new AutoReadbackOutcome(
                AcerWmiProtocol.FanBehaviorQueryGpuA,
                gpuARaw,
                gpuAInterpreted,
                CpuOnlyVerified: false);
        }

        return null;
    }

    private void LogUnrecognizedAutoReadbackOnce(AutoReadbackOutcome readback)
    {
        bool shouldLog;
        lock (_readbackCacheGate)
        {
            shouldLog = !_unrecognizedAutoReadbackLogged;
            _unrecognizedAutoReadbackLogged = true;
        }

        if (shouldLog)
        {
            Logger.Info(
                $"WMI: GetGamingFanBehavior(0x{readback.QueryInput:X}) returned {(readback.Raw is { } r ? $"0x{r:X}" : "null")} " +
                "after Auto write; readback format unrecognized/unsupported, skipping retry.");
        }
    }

    private void LogCpuOnlyAutoReadbackOnce(ulong? cpuRaw, AcerFanTopology? topology)
    {
        bool shouldLog;
        lock (_readbackCacheGate)
        {
            shouldLog = !_cpuOnlyAutoReadbackLogged;
            _cpuOnlyAutoReadbackLogged = true;
        }

        if (shouldLog)
        {
            var primaryQuery = topology?.BehaviorMask ?? AcerWmiProtocol.FanBehaviorQueryAll;
            Logger.Info(
                $"WMI: GetGamingFanBehavior(0x{primaryQuery:X}) failed and fallback " +
                $"0x{AcerWmiProtocol.FanBehaviorQueryCpu:X} returned {(cpuRaw is { } r ? $"0x{r:X}" : "null")} " +
                "(confirmed CPU fan Auto only; GPU fan state unverified via 0x8/0x4/0x2).");
        }
    }

    public (int CpuTemp, int CpuRpm, int GpuTemp, int GpuRpm) GetSystemTelemetry()
    {
        return _transport.ExecuteLocked<(int CpuTemp, int CpuRpm, int GpuTemp, int GpuRpm)>(() =>
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    if (!_transport.IsGamingAvailable()) return default;

                    var cpuTemp = ReadSensor(AcerWmiProtocol.CpuTemperature, AcerWmiProtocol.ByteMask);
                    var cpuRpm = ReadSensor(AcerWmiProtocol.CpuFanRpm, AcerWmiProtocol.WordMask);
                    var gpuRpm = ReadSensor(AcerWmiProtocol.GpuFanRpm, AcerWmiProtocol.WordMask);

                    var gpuTemp = ReadSensor(AcerWmiProtocol.GpuTemperaturePrimary, AcerWmiProtocol.ByteMask);
                    if (gpuTemp is null or 0) gpuTemp = ReadSensor(AcerWmiProtocol.GpuTemperatureFallbackA, AcerWmiProtocol.ByteMask);
                    if (gpuTemp is null or 0) gpuTemp = ReadSensor(AcerWmiProtocol.GpuTemperatureFallbackB, AcerWmiProtocol.ByteMask);

                    if (cpuTemp == null && cpuRpm == null && gpuTemp == null && gpuRpm == null)
                        throw new InvalidOperationException("All Acer sensor reads failed.");

                    _telemetryFailureLogged = false;
                    return (cpuTemp ?? 0, cpuRpm ?? 0, gpuTemp ?? 0, gpuRpm ?? 0);
                }
                catch (Exception ex)
                {
                    _transport.InvalidateGaming();
                    if (attempt == 0) continue;

                    if (!_telemetryFailureLogged)
                    {
                        Logger.Warn("WMI: telemetry read failed; will retry on the next poll.", ex);
                        _telemetryFailureLogged = true;
                    }
                }
            }

            return default;
        });
    }

    public Dictionary<string, object?> GetDiagnosticsSnapshot()
    {
        var result = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        var errors = new List<string>();

        try { result["hardwareSupported"] = _transport.IsHardwareSupported(); }
        catch (Exception ex) { errors.Add($"hardwareSupported: {ex.Message}"); }

        try { result["turboSupported"] = _isTurboSupported(); }
        catch (Exception ex) { errors.Add($"turboSupported: {ex.Message}"); }

        try
        {
            var telemetry = GetSystemTelemetry();
            result["telemetry"] = new Dictionary<string, object?>
            {
                ["cpuTemperatureC"] = telemetry.CpuTemp,
                ["cpuFanRpm"] = telemetry.CpuRpm,
                ["gpuTemperatureC"] = telemetry.GpuTemp,
                ["gpuFanRpm"] = telemetry.GpuRpm
            };
        }
        catch (Exception ex)
        {
            errors.Add($"telemetry: {ex.Message}");
            Logger.Warn("WMI: diagnostics telemetry read failed.", ex);
        }

        result["gamingClassAvailable"] = false;
        result["batteryClassAvailable"] = false;

        _transport.ExecuteLocked(() =>
        {
            try
            {
                var gaming = _transport.ProbeGamingClass();
                result["gamingClassAvailable"] = gaming.Available;
                if (gaming.Available)
                {
                    result["gamingClassPath"] = gaming.ClassPath;
                    result["gamingMethods"] = gaming.Methods;
                    result["supportedProfiles"] = ReadSupportedProfiles();

                    var probes = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                    AddSensorProbe(probes, "cpuTemperature",
                        AcerWmiProtocol.CpuTemperature, AcerWmiProtocol.ByteMask);
                    AddSensorProbe(probes, "cpuFanRpm",
                        AcerWmiProtocol.CpuFanRpm, AcerWmiProtocol.WordMask);
                    AddSensorProbe(probes, "gpuTemperaturePrimary",
                        AcerWmiProtocol.GpuTemperaturePrimary, AcerWmiProtocol.ByteMask);
                    AddSensorProbe(probes, "gpuTemperatureFallbackA",
                        AcerWmiProtocol.GpuTemperatureFallbackA, AcerWmiProtocol.ByteMask);
                    AddSensorProbe(probes, "gpuTemperatureFallbackB",
                        AcerWmiProtocol.GpuTemperatureFallbackB, AcerWmiProtocol.ByteMask);
                    AddSensorProbe(probes, "gpuFanRpm",
                        AcerWmiProtocol.GpuFanRpm, AcerWmiProtocol.WordMask);
                    result["sensorProbes"] = probes;
                }
            }
            catch (Exception ex)
            {
                _transport.InvalidateGaming();
                errors.Add($"gamingClass: {ex.Message}");
                Logger.Warn("WMI: diagnostics gaming-class probe failed.", ex);
            }

            try
            {
                var battery = _transport.ProbeBatteryClass();
                result["batteryClassAvailable"] = battery.Available;
                if (battery.Available)
                {
                    result["batteryClassPath"] = battery.ClassPath;
                    result["batteryMethods"] = battery.Methods;
                }
            }
            catch (Exception ex)
            {
                _transport.InvalidateBattery();
                errors.Add($"batteryClass: {ex.Message}");
                Logger.Warn("WMI: diagnostics battery-class probe failed.", ex);
            }

            return true;
        });

        result["errors"] = errors;
        return result;
    }

    private Dictionary<string, object?>? ReadSupportedProfiles()
    {
        try
        {
            var rawValue = _transport.ReadGamingMethod(
                AcerWmiProtocol.GetGamingMiscSetting,
                AcerWmiProtocol.SupportedProfilesSetting,
                logFailure: false);
            if (rawValue is not { } raw) return null;

            var bitmap = (int)((raw >> 8) & 0xFF);
            return new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["raw"] = raw,
                ["bitmap"] = bitmap,
                ["turboBit"] = AcerWmiProtocol.TurboProfileBit,
                ["turboSupported"] = (bitmap & (1 << AcerWmiProtocol.TurboProfileBit)) != 0
            };
        }
        catch (Exception ex)
        {
            Logger.Warn("WMI: diagnostics supported-profile query failed.", ex);
            return null;
        }
    }

    private void AddSensorProbe(
        Dictionary<string, object?> probes,
        string name,
        uint address,
        ulong bitmask)
    {
        probes[$"{name}Value"] = ReadSensor(address, bitmask);
        probes[$"{name}Address"] = $"0x{address:X4}";
    }

    private int? ReadSensor(uint address, ulong bitmask) =>
        _transport.ReadGamingSensorRaw(address) is { } v ? (int)((v >> 8) & bitmask) : null;

    private bool InvokeFanSpeed(ulong deviceMask, int percent)
    {
        var payload = AcerWmiProtocol.FanSpeedPayload(deviceMask, percent);
        if (!_transport.TryInvokeGamingRaw(AcerWmiProtocol.SetGamingFanSpeed, payload, out var raw))
        {
            bool shouldLog;
            lock (_readbackCacheGate)
            {
                if (_loggedFanSpeedFailures.TryGetValue(deviceMask, out var prev) && prev.TransportFailed)
                {
                    shouldLog = false;
                }
                else
                {
                    _loggedFanSpeedFailures[deviceMask] = (true, 0UL);
                    shouldLog = true;
                }
            }

            if (shouldLog)
                Logger.Warn($"WMI: failed to set fan speed for device {deviceMask} to {percent}% (payload=0x{payload:X}).");

            return false;
        }

        if (raw is { } value && (value & AcerWmiProtocol.ByteMask) != 0)
        {
            bool shouldLog;
            lock (_readbackCacheGate)
            {
                if (_loggedFanSpeedFailures.TryGetValue(deviceMask, out var prev) &&
                    !prev.TransportFailed &&
                    prev.GmOutput == value)
                {
                    shouldLog = false;
                }
                else
                {
                    _loggedFanSpeedFailures[deviceMask] = (false, value);
                    shouldLog = true;
                }
            }

            if (shouldLog)
            {
                Logger.Warn(
                    $"WMI: SetGamingFanSpeed(device={deviceMask}, speed={percent}%, payload=0x{payload:X}) " +
                    $"rejected by firmware (gmOutput=0x{value:X}).");
            }

            return false;
        }

        lock (_readbackCacheGate)
        {
            _loggedFanSpeedFailures.Remove(deviceMask);
        }

        return true;
    }
}
