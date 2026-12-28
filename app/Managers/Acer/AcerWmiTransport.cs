using System;
using System.Collections.Generic;
using System.Linq;
using System.Management;
using System.Threading;
using System.Threading.Tasks;
using NHelper.Diagnostics;

namespace NHelper.Managers.Acer;

/// <summary>
/// Default <see cref="IAcerWmiTransport"/> backed by <see cref="System.Management"/>.
/// Caches WMI searchers, collections, and instances behind a single lock so sensor polling
/// and control writes do not contend on WMI or leak COM handles.
/// All WMI COM operations are dispatched onto an MTA thread outside <see cref="_gate"/>.
/// </summary>
internal sealed class AcerWmiTransport : IAcerWmiTransport
{
    private readonly object _gate = new();

    private ManagementObjectSearcher? _gamingSearcher;
    private ManagementObjectCollection? _gamingCollection;
    private ManagementObject? _gaming;

    private ManagementObjectSearcher? _batterySearcher;
    private ManagementObjectCollection? _batteryCollection;
    private ManagementObject? _battery;

    private ManagementObjectSearcher? _actionSearcher;
    private ManagementObjectCollection? _actionCollection;
    private ManagementObject? _action;
    private bool _actionUnavailable;

    private bool? _hardwareSupported;
    private readonly HashSet<string> _actionStatusLogged = new(StringComparer.Ordinal);
    private int _disposeWarnLogged;

    internal static T EnsureMta<T>(Func<T> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.MTA)
            return action();

        return Task.Run(action).GetAwaiter().GetResult();
    }

    internal static void EnsureMta(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.MTA)
        {
            action();
            return;
        }

        Task.Run(action).GetAwaiter().GetResult();
    }

    private T RunLocked<T>(Func<T> action) =>
        EnsureMta(() =>
        {
            lock (_gate)
            {
                return action();
            }
        });

    private void RunLocked(Action action) =>
        EnsureMta(() =>
        {
            lock (_gate)
            {
                action();
            }
        });

    public void InvalidateConnections() =>
        RunLocked(() =>
        {
            InvalidateGamingLocked();
            InvalidateBatteryLocked();
            InvalidateActionLocked();
        });

    public void InvalidateGaming() => RunLocked(InvalidateGamingLocked);

    public void InvalidateBattery() => RunLocked(InvalidateBatteryLocked);

    public T ExecuteLocked<T>(Func<T> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        return RunLocked(action);
    }

    public bool IsHardwareSupported() =>
        RunLocked(() =>
        {
            if (_hardwareSupported.HasValue) return _hardwareSupported.Value;

            try
            {
                _hardwareSupported = GetGamingInstanceLocked() != null;
            }
            catch (Exception ex)
            {
                Logger.Warn("WMI: AcerGamingFunction is not available.", ex);
                InvalidateGamingLocked();
                _hardwareSupported = false;
            }

            if (_hardwareSupported == false)
                Logger.Warn("WMI: Acer gaming WMI interface not found (unsupported model, or not elevated).");

            return _hardwareSupported.Value;
        });

    public bool IsGamingAvailable() =>
        RunLocked(() => GetGamingInstanceLocked() != null);

    public bool InvokeGaming(string methodName, ulong input) =>
        RunLocked(() => TryInvokeGamingCoreLocked(methodName, input.ToString(), readOutput: false, logFailure: true, out _));

    public ulong? InvokeGamingRaw(string methodName, ulong input) =>
        RunLocked(() =>
            TryInvokeGamingCoreLocked(methodName, input.ToString(), readOutput: true, logFailure: true, out var output)
                ? output
                : null);

    public bool TryInvokeGamingRaw(string methodName, ulong input, out ulong? output)
    {
        var (ok, raw) = RunLocked(() =>
        {
            var invoked = TryInvokeGamingCoreLocked(
                methodName,
                input.ToString(),
                readOutput: true,
                logFailure: true,
                out var value);
            return (invoked, value);
        });
        output = raw;
        return ok;
    }

    public ulong? ReadGamingMethod(string methodName, uint input, bool logFailure = true) =>
        RunLocked(() =>
            TryInvokeGamingCoreLocked(methodName, input, readOutput: true, logFailure: logFailure, out var output)
                ? output
                : null);

    public ulong? ReadGamingSensorRaw(uint address) =>
        RunLocked(() =>
        {
            try
            {
                var instance = GetGamingInstanceLocked();
                if (instance == null) return (ulong?)null;

                using var inParams = instance.GetMethodParameters(AcerWmiProtocol.GetGamingSysInfo);
                inParams["gmInput"] = address; // UInt32

                using var outParams = instance.InvokeMethod(AcerWmiProtocol.GetGamingSysInfo, inParams, null);
                var rawValue = ReadOutParamValue(outParams, "gmOutput", "outValue");
                return rawValue == null ? (ulong?)null : Convert.ToUInt64(rawValue);
            }
            catch
            {
                // One sensor failing (e.g. a sleeping dGPU) must not discard the cached instance or others.
                return (ulong?)null;
            }
        });

    public ulong? ReadGamingScalar(string methodName, ulong input) =>
        RunLocked(() =>
        {
            try
            {
                var instance = GetGamingInstanceLocked();
                if (instance == null) return (ulong?)null;

                using var inParams = instance.GetMethodParameters(methodName);
                SetSingleInput(inParams, input);
                using var outParams = instance.InvokeMethod(methodName, inParams, null);
                var raw = ReadOutParamValue(outParams, "gmOutput", "outValue");
                return raw == null ? (ulong?)null : Convert.ToUInt64(raw);
            }
            catch (Exception ex)
            {
                InvalidateGamingLocked();
                Logger.Warn($"WMI: {methodName} could not be read.", ex);
                return (ulong?)null;
            }
        });

    public bool WriteGamingScalar(string methodName, ulong input) =>
        RunLocked(() =>
        {
            try
            {
                var instance = GetGamingInstanceLocked();
                if (instance == null) return false;

                using var inParams = instance.GetMethodParameters(methodName);
                SetSingleInput(inParams, input);
                using var outParams = instance.InvokeMethod(methodName, inParams, null);
                if (outParams == null) return false;

                var raw = ReadOutParamValue(outParams, "gmOutput", "outValue");
                return raw == null || (Convert.ToUInt64(raw) & 0xFF) == 0;
            }
            catch (Exception ex)
            {
                InvalidateGamingLocked();
                Logger.Warn($"WMI: {methodName} failed.", ex);
                return false;
            }
        });

    public bool WriteGamingArray(string methodName, byte[] input) =>
        RunLocked(() =>
        {
            try
            {
                var instance = GetGamingInstanceLocked();
                if (instance == null) return false;

                using var inParams = instance.GetMethodParameters(methodName);
                var parameter = SingleInput(inParams);
                if (inParams is null || parameter == null || !parameter.IsArray) return false;

                inParams[parameter.Name] = input;
                using var outParams = instance.InvokeMethod(methodName, inParams, null);
                if (outParams == null) return false;

                var raw = ReadOutParamValue(outParams, "gmOutput", "outValue");
                return raw == null || raw is byte[] || (Convert.ToUInt64(raw) & 0xFF) == 0;
            }
            catch (Exception ex)
            {
                InvalidateGamingLocked();
                Logger.Warn($"WMI: {methodName} failed.", ex);
                return false;
            }
        });

    public byte[]? ReadGamingArray(string methodName) =>
        ReadGamingArray(methodName, logFailure: true, invalidateOnError: true);

    public byte[]? ReadGamingArray(string methodName, bool logFailure, bool invalidateOnError) =>
        RunLocked(() =>
        {
            try
            {
                var instance = GetGamingInstanceLocked();
                if (instance == null) return null;

                using var inParams = instance.GetMethodParameters(methodName);
                // Newer firmware takes an input here (PredatorSense passes 1); older declares none.
                if (SingleInput(inParams) is { } declared && !declared.IsArray)
                    SetSingleInput(inParams, 1);

                using var outParams = instance.InvokeMethod(methodName, inParams, null);
                if (outParams is null) return null;

                return SelectByteArrayOutput(
                    outParams.Properties.Cast<PropertyData>().Select(p => (p.Name, (object?)p.Value)));
            }
            catch (Exception ex)
            {
                if (invalidateOnError)
                    InvalidateGamingLocked();
                if (logFailure)
                    Logger.Warn($"WMI: {methodName} could not be read.", ex);
                return null;
            }
        });

    public bool GamingInputIsArray(string methodName) =>
        RunLocked(() =>
        {
            try
            {
                var instance = GetGamingInstanceLocked();
                if (instance == null) return false;

                using var inParams = instance.GetMethodParameters(methodName);
                return SingleInput(inParams)?.IsArray == true;
            }
            catch (Exception ex)
            {
                InvalidateGamingLocked();
                Logger.Warn($"WMI: {methodName} parameters could not be read.", ex);
                return false;
            }
        });

    public string GamingInputShape(string methodName) =>
        RunLocked(() =>
        {
            try
            {
                var instance = GetGamingInstanceLocked();
                if (instance == null) return "unavailable";

                using var inParams = instance.GetMethodParameters(methodName);
                if (SingleInput(inParams) is not { } parameter) return "none";
                return parameter.IsArray ? $"{parameter.Type}[]" : parameter.Type.ToString();
            }
            catch (Exception ex)
            {
                InvalidateGamingLocked();
                Logger.Warn($"WMI: {methodName} parameters could not be read.", ex);
                return "unknown";
            }
        });

    public bool TryReadActionFunction(uint input, out ulong value)
    {
        var (ok, readValue) = RunLocked(() =>
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var wasCached = _action != null;
                try
                {
                    var instance = GetActionLocked();
                    if (instance == null) return (false, 0UL);

                    using var inParams = instance.GetMethodParameters("GetFunction");
                    inParams["uiInput"] = input;
                    using var outParams = instance.InvokeMethod("GetFunction", inParams, null);
                    LogActionStatus("GetFunction", input, ActionStatus(outParams));

                    var raw = ReadOutParamValue(outParams, "uiOutput");
                    if (raw == null) return (false, 0UL);

                    return (true, Convert.ToUInt64(raw));
                }
                catch (Exception ex)
                {
                    InvalidateActionLocked();
                    if (wasCached && attempt == 0) continue;

                    Logger.Warn($"WMI: GetFunction(0x{input:X}) failed.", ex);
                    return (false, 0UL);
                }
            }

            return (false, 0UL);
        });

        value = readValue;
        return ok;
    }

    internal static bool IsActionWriteOutputSuccess(object? rawOutput, out ulong outputValue)
    {
        outputValue = 0;
        if (rawOutput == null)
            return true;

        outputValue = rawOutput switch
        {
            int i => unchecked((ulong)(uint)i),
            long l => unchecked((ulong)l),
            _ => Convert.ToUInt64(rawOutput)
        };
        return (outputValue & AcerWmiProtocol.ByteMask) == 0;
    }

    public bool TryWriteActionFunction(ulong value) =>
        RunLocked(() =>
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var wasCached = _action != null;
                try
                {
                    var instance = GetActionLocked();
                    if (instance == null) return false;

                    using var inParams = instance.GetMethodParameters("SetFunction");
                    inParams["uiInput"] = value;
                    using var outParams = instance.InvokeMethod("SetFunction", inParams, null);
                    LogActionStatus("SetFunction", value, ActionStatus(outParams));
                    if (outParams == null) return false;

                    var rawOutput = ReadOutParamValue(outParams, "uiOutput");
                    if (!IsActionWriteOutputSuccess(rawOutput, out var outputValue))
                    {
                        Logger.Warn($"WMI: SetFunction(0x{value:X16}) rejected by firmware (uiOutput=0x{outputValue:X}).");
                        return false;
                    }

                    return true;
                }
                catch (Exception ex)
                {
                    InvalidateActionLocked();
                    if (wasCached && attempt == 0) continue;

                    Logger.Warn($"WMI: SetFunction(0x{value:X16}) failed.", ex);
                    return false;
                }
            }

            return false;
        });

    public BatteryWriteResult TrySetBatteryHealthControl(byte batteryNo, byte functionMask, byte functionStatus) =>
        RunLocked(() =>
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var wasCached = _battery != null;
                try
                {
                    var instance = GetBatteryInstanceLocked();
                    if (instance == null)
                        return new BatteryWriteResult(false, false, null);

                    using var inParams = instance.GetMethodParameters(AcerWmiProtocol.SetBatteryHealthControl);
                    inParams["uBatteryNo"] = batteryNo;
                    inParams["uFunctionMask"] = functionMask;
                    inParams["uFunctionStatus"] = functionStatus;
                    inParams["uReservedIn"] = new byte[] { 0, 0, 0, 0, 0 };

                    using var outParams = instance.InvokeMethod(
                        AcerWmiProtocol.SetBatteryHealthControl, inParams, null);
                    var rawStatus = ReadOutParamValue(outParams, "uReturn");
                    return new BatteryWriteResult(true, true, rawStatus);
                }
                catch (Exception ex)
                {
                    InvalidateBatteryLocked();
                    if (wasCached && attempt == 0) continue;

                    Logger.Warn("WMI: SetBatteryHealthControl failed.", ex);
                    return new BatteryWriteResult(true, false, null);
                }
            }

            return new BatteryWriteResult(true, false, null);
        });

    public BatteryCalibrationStatusRaw? GetBatteryHealthControlStatus(byte batteryNo, byte functionQuery) =>
        RunLocked<BatteryCalibrationStatusRaw?>(() =>
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var wasCached = _battery != null;
                try
                {
                    var instance = GetBatteryInstanceLocked();
                    if (instance == null) return null;

                    using var inParams = instance.GetMethodParameters(
                        AcerWmiProtocol.GetBatteryHealthControlStatus);
                    inParams["uBatteryNo"] = batteryNo;
                    inParams["uFunctionQuery"] = functionQuery;
                    inParams["uReserved"] = new byte[] { 0, 0 };

                    using var outParams = instance.InvokeMethod(
                        AcerWmiProtocol.GetBatteryHealthControlStatus, inParams, null);

                    var rawReturn = ReadOutParamValue(outParams, "uReturn");
                    if (BatteryCalibrationManager.ParseReturnCode(rawReturn) != 0)
                        return null;

                    var list = ReadOutParamValue(outParams, "uFunctionList");
                    if (list == null) return null;

                    var listByte = Convert.ToByte(list);
                    if (listByte == 0xFF)
                    {
                        Logger.Warn("WMI: GetBatteryHealthControlStatus returned uFunctionList=0xFF; treating probe as failed.");
                        return null;
                    }

                    var statuses = ReadOutParamValue(outParams, "uFunctionStatus") as byte[];
                    return new BatteryCalibrationStatusRaw(listByte, statuses);
                }
                catch (Exception ex)
                {
                    InvalidateBatteryLocked();
                    if (wasCached && attempt == 0) continue;

                    Logger.Warn("WMI: could not read the battery health control status.", ex);
                    return null;
                }
            }

            return null;
        });

    public WmiClassInfo ProbeGamingClass() =>
        RunLocked(() =>
        {
            try
            {
                var gaming = GetGamingInstanceLocked();
                if (gaming == null)
                    return new WmiClassInfo(false, null, Array.Empty<string>());

                return new WmiClassInfo(
                    true,
                    gaming.ClassPath?.ToString(),
                    GetClassMethods(AcerWmiProtocol.GamingClass));
            }
            catch
            {
                InvalidateGamingLocked();
                throw;
            }
        });

    public WmiClassInfo ProbeBatteryClass() =>
        RunLocked(() =>
        {
            try
            {
                var battery = GetBatteryInstanceLocked();
                if (battery == null)
                    return new WmiClassInfo(false, null, Array.Empty<string>());

                return new WmiClassInfo(
                    true,
                    battery.ClassPath?.ToString(),
                    GetClassMethods(AcerWmiProtocol.BatteryClass));
            }
            catch
            {
                InvalidateBatteryLocked();
                throw;
            }
        });

    public bool TryGetClassMethods(string className, out string[] methods)
    {
        var (ok, foundMethods) = RunLocked(() =>
        {
            try
            {
                using var managementClass = new ManagementClass(
                    AcerWmiProtocol.WmiNamespace, className, null);
                var result = managementClass.Methods
                    .Cast<MethodData>()
                    .Select(method => method.Name)
                    .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                return (true, result);
            }
            catch
            {
                return (false, Array.Empty<string>());
            }
        });

        methods = foundMethods;
        return ok;
    }

    public bool IsActionClassPresent() =>
        EnsureMta(() =>
        {
            try
            {
                using var actionClass = new ManagementClass(
                    AcerWmiProtocol.WmiNamespace, AcerWmiProtocol.ActionClass, null);
                actionClass.Get();
                return true;
            }
            catch
            {
                return false;
            }
        });

    public string[] GetClassMethods(string className) =>
        EnsureMta(() =>
        {
            try
            {
                using var managementClass = new ManagementClass(
                    AcerWmiProtocol.WmiNamespace, className, null);
                return managementClass.Methods
                    .Cast<MethodData>()
                    .Select(method => method.Name)
                    .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
            }
            catch (Exception ex)
            {
                Logger.Warn($"WMI: could not enumerate methods for {className}.", ex);
                return Array.Empty<string>();
            }
        });

    private bool TryInvokeGamingCoreLocked(
        string methodName,
        object input,
        bool readOutput,
        bool logFailure,
        out ulong? output)
    {
        output = null;

        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                var instance = GetGamingInstanceLocked();
                if (instance == null) return false;

                using var inParams = instance.GetMethodParameters(methodName);
                inParams["gmInput"] = input;
                using var outParams = instance.InvokeMethod(methodName, inParams, null);
                if (outParams == null) return false;

                if (readOutput)
                {
                    var raw = ReadOutParamValue(outParams, "gmOutput", "outValue");
                    output = raw == null ? null : Convert.ToUInt64(raw);
                }

                return true;
            }
            catch (Exception ex)
            {
                InvalidateGamingLocked();
                if (attempt == 1 && logFailure)
                    Logger.Warn($"WMI: {methodName} failed.", ex);
            }
        }

        return false;
    }

    /// <summary>
    /// The method's own return code, or 0 when the provider does not expose one. The indexer
    /// throws <c>ManagementException: Not found</c> for a missing property, which must not be
    /// mistaken for a failed call.
    /// </summary>
    private static uint ActionStatus(ManagementBaseObject? outParams)
    {
        if (outParams is null) return 0;

        try
        {
            foreach (PropertyData property in outParams.Properties)
            {
                if (!string.Equals(property.Name, "ReturnValue", StringComparison.OrdinalIgnoreCase))
                    continue;
                return property.Value is null ? 0u : Convert.ToUInt32(property.Value);
            }
        }
        catch
        {
            // No status to report: the call itself still stands.
        }

        return 0;
    }

    /// <summary>Records a non-zero method status once, so a refusal is visible without spam.</summary>
    private void LogActionStatus(string operation, ulong input, uint status)
    {
        if (status == 0) return;

        lock (_actionStatusLogged)
        {
            if (!_actionStatusLogged.Add($"{operation}:{input:X16}:{status:X8}")) return;
        }

        Logger.Warn($"WMI: {operation}(0x{input:X16}) answered status 0x{status:X8}.");
    }

    /// <summary>
    /// Safely reads the first matching output property without letting ManagementBaseObject's
    /// property indexer throw "Not found" before fallback names can be checked.
    /// </summary>
    private static object? ReadOutParamValue(ManagementBaseObject? outParams, params string[] names)
    {
        if (outParams is null) return null;

        foreach (var target in names)
        {
            foreach (PropertyData property in outParams.Properties)
            {
                if (string.Equals(property.Name, target, StringComparison.OrdinalIgnoreCase))
                    return property.Value;
            }
        }

        return null;
    }

    /// <summary>
    /// Picks the byte array output from a WMI call, preferring <c>gmOutput</c>, then <c>outValue</c>,
    /// and finally the first non-<c>ReturnValue</c> <c>byte[]</c> property for OEM variants.
    /// </summary>
    internal static byte[]? SelectByteArrayOutput(IEnumerable<(string Name, object? Value)> properties)
    {
        ArgumentNullException.ThrowIfNull(properties);

        byte[]? outValue = null;
        byte[]? fallback = null;

        foreach (var (name, value) in properties)
        {
            if (value is not byte[] bytes)
                continue;

            if (string.Equals(name, "gmOutput", StringComparison.OrdinalIgnoreCase))
                return bytes;

            if (string.Equals(name, "outValue", StringComparison.OrdinalIgnoreCase))
                outValue ??= bytes;
            else if (!string.Equals(name, "ReturnValue", StringComparison.OrdinalIgnoreCase))
                fallback ??= bytes;
        }

        return outValue ?? fallback;
    }

    /// <summary>The method's one input parameter, skipping the return value.</summary>
    private static PropertyData? SingleInput(ManagementBaseObject? inParams) =>
        inParams?.Properties.Cast<PropertyData>().FirstOrDefault(p => p.Name != "ReturnValue");

    /// <summary>Sets that parameter with the width the firmware declared, not as a string.</summary>
    private static void SetSingleInput(ManagementBaseObject? inParams, ulong value)
    {
        if (inParams is null || SingleInput(inParams) is not { } parameter) return;

        inParams[parameter.Name] = parameter.Type switch
        {
            CimType.UInt8 => (byte)value,
            CimType.UInt16 => (ushort)value,
            CimType.UInt32 => (uint)value,
            CimType.SInt32 => (int)value,
            _ => (object)value
        };
    }

    private ManagementObject? GetGamingInstanceLocked()
    {
        if (_gaming != null) return _gaming;

        _gaming = AcquireWmiInstance(
            AcerWmiProtocol.GamingClass,
            out _gamingSearcher,
            out _gamingCollection);
        return _gaming;
    }

    private ManagementObject? GetBatteryInstanceLocked()
    {
        if (_battery != null) return _battery;

        _battery = AcquireWmiInstance(
            AcerWmiProtocol.BatteryClass,
            out _batterySearcher,
            out _batteryCollection);
        return _battery;
    }

    private ManagementObject? GetActionLocked()
    {
        if (_action != null) return _action;
        if (_actionUnavailable) return null;

        try
        {
            _action = AcquireWmiInstance(
                AcerWmiProtocol.ActionClass,
                out _actionSearcher,
                out _actionCollection);
            if (_action == null)
                _actionUnavailable = true;
            return _action;
        }
        catch (ManagementException ex) when (ex.ErrorCode is ManagementStatus.InvalidClass or ManagementStatus.NotFound or ManagementStatus.InvalidNamespace)
        {
            _actionUnavailable = true;
            return null;
        }
    }

    private ManagementObject? AcquireWmiInstance(
        string className,
        out ManagementObjectSearcher? searcherOut,
        out ManagementObjectCollection? collectionOut)
    {
        ManagementObjectSearcher? searcher = null;
        ManagementObjectCollection? collection = null;
        ManagementObject? found = null;
        try
        {
            searcher = new ManagementObjectSearcher(
                AcerWmiProtocol.WmiNamespace,
                $"SELECT * FROM {className}");
            collection = searcher.Get();

            foreach (ManagementObject instance in collection)
            {
                found = instance;
                break;
            }
        }
        finally
        {
            if (found == null)
            {
                // Release local WMI handles on both empty result and exception so
                // callers do not need to call Invalidate*Locked() after a failed lookup.
                DisposeQuietly(collection, $"{className} collection");
                DisposeQuietly(searcher, $"{className} searcher");
            }
        }

        if (found == null)
        {
            searcherOut = null;
            collectionOut = null;
            return null;
        }

        searcherOut = searcher;
        collectionOut = collection;
        return found;
    }

    private void InvalidateGamingLocked()
    {
        DisposeQuietly(_gaming, "gaming instance");
        DisposeQuietly(_gamingCollection, "gaming collection");
        DisposeQuietly(_gamingSearcher, "gaming searcher");
        _gaming = null;
        _gamingCollection = null;
        _gamingSearcher = null;
    }

    private void InvalidateBatteryLocked()
    {
        DisposeQuietly(_battery, "battery instance");
        DisposeQuietly(_batteryCollection, "battery collection");
        DisposeQuietly(_batterySearcher, "battery searcher");
        _battery = null;
        _batteryCollection = null;
        _batterySearcher = null;
    }

    private void InvalidateActionLocked()
    {
        DisposeQuietly(_action, "action instance");
        DisposeQuietly(_actionCollection, "action collection");
        DisposeQuietly(_actionSearcher, "action searcher");
        _action = null;
        _actionCollection = null;
        _actionSearcher = null;
        _actionUnavailable = false;
    }

    private void DisposeQuietly(IDisposable? resource, string label)
    {
        if (resource == null) return;

        try
        {
            resource.Dispose();
        }
        catch (Exception ex)
        {
            if (Interlocked.Exchange(ref _disposeWarnLogged, 1) == 0)
                Logger.Warn($"WMI: failed to dispose {label} COM handle.", ex);
        }
    }
}
