using System;
using NHelper.Managers;

namespace NHelper.Helpers;

public readonly record struct AntiThrottleDecision(
    bool ShouldOverrideAuto,
    int CpuBoostPercent,
    int GpuBoostPercent,
    bool SensorFault,
    bool HoldPrevious = false);

/// <summary>
/// Thermal protection controller (ported from OpenSense's Anti-throttle design) used in both
/// Auto and Custom fan modes:
/// When chips sustain temperatures approaching throttling limits for <see cref="RequiredEngageTicks"/>
/// consecutive ticks, linearly ramps protective fan boost from a 65% floor up to 100%
/// (CPU: limit-12..limit-6 -> 83..89 C on Ryzen 7 8845HS; GPU: limit-6..limit -> 81..87 C).
/// Holds on transient 1-2 tick sensor glitches and signals a sensor fault after 3 consecutive
/// invalid CPU readings so Auto mode yields back to firmware Auto and Custom mode enters Auto failsafe.
/// </summary>
public sealed class AntiThrottleController
{
    public const string SettingKey = "AntiThrottleEnabled";
    public const int AmdCpuThermalLimitC = 95;
    public const int IntelCpuThermalLimitC = 100;
    public const int DefaultGpuThermalLimitC = 87;
    public const int MaxMissingSensorTicks = 3;
    public const int RequiredEngageTicks = 3;
    public const int MinOverridePercent = 65;
    public const double ReleaseHysteresisC = 3.0;

    private int _missingCpuTicks;
    private int _engageTicks;
    private bool _overrideActive;
    private int _lastCpuBoost;
    private int _lastGpuBoost;

    public static bool IsEnabled
    {
        get => SettingsManager.Get(SettingKey, 0) == 1;
        set => SettingsManager.Save(SettingKey, value ? 1 : 0);
    }

    public static int CpuLimitForCurrentHardware =>
        PawnIo.HasAmdCpu ? AmdCpuThermalLimitC : IntelCpuThermalLimitC;

    public void Reset()
    {
        _missingCpuTicks = 0;
        _engageTicks = 0;
        _overrideActive = false;
        _lastCpuBoost = 0;
        _lastGpuBoost = 0;
    }

    /// <summary>
    /// Computes linear protective boost percentage across [startC, fullC]:
    /// returns 0 below startC (or on non-finite inputs), otherwise maps [startC, fullC] -> [MinOverridePercent (65), 100]
    /// so overriding firmware Auto under heavy load can never command slower fans than Auto.
    /// </summary>
    public static int ComputeBoostPercent(double tempC, double startC, double fullC)
    {
        if (!double.IsFinite(tempC) || !double.IsFinite(startC) || !double.IsFinite(fullC) ||
            tempC < startC || fullC <= startC)
            return 0;
        if (tempC >= fullC) return 100;
        var ratio = (tempC - startC) / (fullC - startC);
        var pct = (int)Math.Round(MinOverridePercent + ratio * (100.0 - MinOverridePercent));
        return Math.Clamp(pct, MinOverridePercent, 100);
    }

    /// <summary>
    /// Evaluates current CPU and GPU temperatures in Auto or Custom mode with 3 C release hysteresis
    /// so hovering near 83 C CPU / 81 C GPU does not cause rapid fan surging.
    /// Pass gpuTempC &lt;= 0 when the dGPU is sleeping in D3 so it never triggers false fan overrides.
    /// </summary>
    public AntiThrottleDecision Evaluate(
        double cpuTempC,
        double gpuTempC,
        int cpuLimitC = AmdCpuThermalLimitC,
        int gpuLimitC = DefaultGpuThermalLimitC)
    {
        if (!(cpuTempC is > 0 and <= 150))
        {
            _missingCpuTicks++;
            if (_missingCpuTicks >= MaxMissingSensorTicks)
            {
                _overrideActive = false;
                _engageTicks = 0;
                _lastCpuBoost = 0;
                _lastGpuBoost = 0;
                return new AntiThrottleDecision(false, 0, 0, SensorFault: true, HoldPrevious: false);
            }
            return new AntiThrottleDecision(false, 0, 0, SensorFault: false, HoldPrevious: true);
        }

        _missingCpuTicks = 0;

        var cpuStart = cpuLimitC - 12.0;
        var gpuStart = gpuLimitC - 6.0;
        var cpuBoost = ComputeBoostPercent(cpuTempC, cpuStart, cpuLimitC - 6.0);
        var gpuValid = gpuTempC is > 0 and <= 150;
        var gpuBoost = gpuValid
            ? ComputeBoostPercent(gpuTempC, gpuStart, gpuLimitC)
            : 0;

        if (cpuBoost == 0 && gpuBoost == 0)
        {
            _engageTicks = 0;

            // Release hysteresis: hold at protective floor until both chips cool by ReleaseHysteresisC.
            var cpuStillWarm = _overrideActive && cpuTempC >= cpuStart - ReleaseHysteresisC;
            var gpuStillWarm = _overrideActive && gpuValid && gpuTempC >= gpuStart - ReleaseHysteresisC;
            if (cpuStillWarm || gpuStillWarm)
            {
                var heldCpu = cpuStillWarm ? MinOverridePercent : (_lastCpuBoost > 0 ? Math.Min(_lastCpuBoost, MinOverridePercent) : 45);
                var heldGpu = gpuStillWarm ? MinOverridePercent : (_lastGpuBoost > 0 ? Math.Min(_lastGpuBoost, MinOverridePercent) : 45);
                return new AntiThrottleDecision(
                    ShouldOverrideAuto: true,
                    CpuBoostPercent: FanSafety.Clamp(heldCpu),
                    GpuBoostPercent: FanSafety.Clamp(heldGpu),
                    SensorFault: false,
                    HoldPrevious: false);
            }

            _overrideActive = false;
            _engageTicks = 0;
            _lastCpuBoost = 0;
            _lastGpuBoost = 0;
            return new AntiThrottleDecision(false, 0, 0, SensorFault: false, HoldPrevious: false);
        }

        if (!_overrideActive)
        {
            _engageTicks++;
            if (_engageTicks < RequiredEngageTicks)
                return new AntiThrottleDecision(false, 0, 0, SensorFault: false, HoldPrevious: false);
        }

        _overrideActive = true;
        _engageTicks = RequiredEngageTicks;
        var finalCpu = cpuBoost > 0 ? FanSafety.Clamp(cpuBoost) : FanSafety.Clamp(Math.Max(45, gpuBoost * 2 / 3));
        var finalGpu = gpuBoost > 0 ? FanSafety.Clamp(gpuBoost) : FanSafety.Clamp(Math.Max(45, cpuBoost * 2 / 3));
        _lastCpuBoost = finalCpu;
        _lastGpuBoost = finalGpu;

        return new AntiThrottleDecision(
            ShouldOverrideAuto: true,
            CpuBoostPercent: finalCpu,
            GpuBoostPercent: finalGpu,
            SensorFault: false,
            HoldPrevious: false);
    }
}
