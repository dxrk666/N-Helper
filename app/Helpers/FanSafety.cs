using System;

namespace NHelper.Helpers;

/// <summary>
/// Lower bound for user-controlled fan speeds. N-Helper allows the firmware's full
/// usable range down to 1%; every custom/manual path is clamped here so a stale or
/// malformed registry value cannot request 0% or an out-of-range value.
/// </summary>
public static class FanSafety
{
    public const int MinPercent = 1;
    public const int ThermalFloorTempC = 95;
    public const int ThermalFloorPercent = 85;
    public const int ThermalCeilingTempC = 98;
    public const int ThermalCeilingPercent = 100;

    public static int Clamp(int percent) => Math.Clamp(percent, MinPercent, 100);

    /// <summary>
    /// Non-disableable hardware thermal floor for Custom fan control:
    /// enforces &gt;= 85% at &gt;= 95 °C and 100% at &gt;= 98 °C, leaving temperatures below 95 °C untouched.
    /// </summary>
    public static int ApplyThermalFloor(int targetPercent, int cpuTempC)
    {
        int clamped = Clamp(targetPercent);
        if (cpuTempC >= ThermalCeilingTempC)
            return Math.Max(clamped, ThermalCeilingPercent);
        if (cpuTempC >= ThermalFloorTempC)
            return Math.Max(clamped, ThermalFloorPercent);
        return clamped;
    }
}
