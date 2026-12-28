using System;

namespace NHelper.Managers.Acer;

internal readonly record struct WmiClassInfo(bool Available, string? ClassPath, string[] Methods);

internal readonly record struct BatteryWriteResult(bool ClassAvailable, bool Invoked, object? ReturnCode);

internal readonly record struct BatteryCalibrationStatusRaw(byte FunctionList, byte[]? FunctionStatuses);

/// <summary>
/// Thread-safe WMI transport over Acer's <c>root\wmi</c> classes
/// (<c>AcerGamingFunction</c>, <c>BatteryControl</c>, and <c>APGeAction</c>).
/// </summary>
internal interface IAcerWmiTransport
{
    bool IsHardwareSupported();
    void InvalidateConnections();
    void InvalidateGaming();
    void InvalidateBattery();
    T ExecuteLocked<T>(Func<T> action);
    bool IsGamingAvailable();
    bool InvokeGaming(string methodName, ulong input);
    ulong? InvokeGamingRaw(string methodName, ulong input);
    bool TryInvokeGamingRaw(string methodName, ulong input, out ulong? output);
    ulong? ReadGamingMethod(string methodName, uint input, bool logFailure = true);
    ulong? ReadGamingSensorRaw(uint address);
    ulong? ReadGamingScalar(string methodName, ulong input);
    bool WriteGamingScalar(string methodName, ulong input);
    bool WriteGamingArray(string methodName, byte[] input);
    byte[]? ReadGamingArray(string methodName);
    byte[]? ReadGamingArray(string methodName, bool logFailure, bool invalidateOnError) =>
        ReadGamingArray(methodName);
    bool GamingInputIsArray(string methodName);
    string GamingInputShape(string methodName);
    bool TryReadActionFunction(uint input, out ulong value);
    bool TryWriteActionFunction(ulong value);
    BatteryWriteResult TrySetBatteryHealthControl(byte batteryNo, byte functionMask, byte functionStatus);
    BatteryCalibrationStatusRaw? GetBatteryHealthControlStatus(byte batteryNo, byte functionQuery);
    WmiClassInfo ProbeGamingClass();
    WmiClassInfo ProbeBatteryClass();
    bool TryGetClassMethods(string className, out string[] methods);
    bool IsActionClassPresent();
    string[] GetClassMethods(string className);
}
