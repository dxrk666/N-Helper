using System;
using System.Collections.Generic;
using System.Linq;
using NHelper.Enums;
using NHelper.Managers;

namespace NHelper.Helpers;

/// <summary>
/// Immutable integer control point on a fan speed curve (temperature in °C, speed in %).
/// Replaces legacy WPF System.Windows.Point with a zero-WPF value type.
/// </summary>
public readonly record struct FanPoint(int TempC, int SpeedPct)
{
    public int X => TempC;
    public int Y => SpeedPct;
}

public static class FanCurveHelper
{
    public const int MinTempC = 30;
    public const int MaxTempC = 100;

    public static List<FanPoint> GetDefaultCpuCurve(PowerProfile profile)
    {
        return profile switch
        {
            PowerProfile.Eco or PowerProfile.Quiet => new List<FanPoint> { new(30, 20), new(50, 30), new(70, 45), new(85, 60), new(100, 70) },
            PowerProfile.Performance => new List<FanPoint> { new(30, 40), new(45, 50), new(60, 70), new(80, 90), new(100, 100) },
            PowerProfile.Turbo => new List<FanPoint> { new(30, 50), new(45, 65), new(60, 80), new(75, 100), new(100, 100) },
            _ => new List<FanPoint> { new(30, 20), new(45, 35), new(60, 50), new(75, 70), new(100, 100) }
        };
    }

    public static List<FanPoint> GetDefaultGpuCurve(PowerProfile profile)
    {
        return profile switch
        {
            PowerProfile.Eco or PowerProfile.Quiet => new List<FanPoint> { new(30, 20), new(50, 35), new(70, 50), new(85, 65), new(100, 75) },
            PowerProfile.Performance => new List<FanPoint> { new(30, 40), new(45, 55), new(60, 75), new(80, 95), new(100, 100) },
            PowerProfile.Turbo => new List<FanPoint> { new(30, 50), new(45, 70), new(60, 85), new(75, 100), new(100, 100) },
            _ => new List<FanPoint> { new(30, 20), new(45, 40), new(60, 55), new(75, 75), new(100, 100) }
        };
    }

    public static int InterpolateSpeed(IReadOnlyList<FanPoint>? curve, int currentTemp)
    {
        if (curve == null || curve.Count == 0) return FanSafety.Clamp(50);

        var sorted = curve.OrderBy(p => p.TempC).ToList();
        if (currentTemp <= sorted[0].TempC) return FanSafety.Clamp(sorted[0].SpeedPct);
        if (currentTemp >= sorted[^1].TempC) return FanSafety.Clamp(sorted[^1].SpeedPct);

        for (int i = 0; i < sorted.Count - 1; i++)
        {
            if (currentTemp >= sorted[i].TempC && currentTemp <= sorted[i + 1].TempC)
            {
                double span = sorted[i + 1].TempC - sorted[i].TempC;
                if (span == 0) return FanSafety.Clamp(sorted[i].SpeedPct);

                double t = (currentTemp - sorted[i].TempC) / span;
                return FanSafety.Clamp((int)Math.Round(sorted[i].SpeedPct + t * (sorted[i + 1].SpeedPct - sorted[i].SpeedPct)));
            }
        }
        return FanSafety.Clamp(sorted[^1].SpeedPct);
    }

    /// <summary>
    /// Applies the non-disableable hardware thermal floor (<see cref="FanSafety.ApplyThermalFloor"/>)
    /// to a target fan percentage at the given temperature.
    /// </summary>
    public static int ApplyThermalFloor(int targetPercent, int tempC) =>
        FanSafety.ApplyThermalFloor(targetPercent, tempC);

    /// <summary>
    /// Evaluates <see cref="InterpolateSpeed"/> and clamps the result up to the hardware thermal
    /// floor for temperatures at or above 95 °C / 98 °C.
    /// </summary>
    public static int InterpolateSpeedWithThermalFloor(IReadOnlyList<FanPoint>? curve, int currentTemp) =>
        FanSafety.ApplyThermalFloor(InterpolateSpeed(curve, currentTemp), currentTemp);

    public static string SerializeCurve(IEnumerable<FanPoint> points)
    {
        return string.Join(";", points
            .OrderBy(p => p.TempC)
            .Select(p => $"{Math.Clamp(p.TempC, MinTempC, MaxTempC)},{FanSafety.Clamp(p.SpeedPct)}"));
    }

    public static List<FanPoint> ParseCurve(string? data, IReadOnlyList<FanPoint> defaultCurve)
    {
        if (string.IsNullOrWhiteSpace(data)) return new List<FanPoint>(defaultCurve);

        try
        {
            var pts = new List<FanPoint>();
            foreach (var pair in data.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = pair.Split(',');
                if (parts.Length == 2 && int.TryParse(parts[0], out int x) && int.TryParse(parts[1], out int y))
                {
                    pts.Add(new FanPoint(Math.Clamp(x, MinTempC, MaxTempC), FanSafety.Clamp(y)));
                }
            }
            return pts.Count >= 2 ? pts.OrderBy(p => p.TempC).ToList() : new List<FanPoint>(defaultCurve);
        }
        catch
        {
            return new List<FanPoint>(defaultCurve);
        }
    }

    public static void SaveCurveToRegistry(string keyName, IEnumerable<FanPoint> points)
    {
        SettingsManager.Save(keyName, SerializeCurve(points));
    }

    public static List<FanPoint> LoadCurveFromRegistry(string keyName, IReadOnlyList<FanPoint> defaultCurve)
    {
        string data = SettingsManager.Get(keyName, "");
        return ParseCurve(data, defaultCurve);
    }
}
