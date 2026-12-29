using System;
using System.Collections.Generic;
using System.Linq;
using System.Management;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using System.Xml;
using Microsoft.Win32;
using NHelper.Diagnostics;
using NHelper.Simulation;

namespace NHelper.Managers;

public static class SystemInfoManager
{
    private static string? _cachedModel;
    private static HardwareNames? _cachedHardwareNames;

    public sealed record HardwareNames(
        string CpuShort,
        string? DiscreteGpuShort,
        string? IntegratedGpuShort,
        bool HasNvidiaGpu);

    private static readonly object BatteryPowerGate = new();
    private static bool _batteryPowerFailureLogged;

    public sealed record BatteryPowerTelemetry(
        bool PowerOnline,
        bool Charging,
        bool Discharging,
        int ChargeRateMw,
        int DischargeRateMw,
        int VoltageMv);

    /// <summary>Wear of the pack: what it holds now against what it was built to hold.</summary>
    public sealed record BatteryHealthInfo(int DesignCapacityMwh, int FullChargeCapacityMwh, int? CycleCount)
    {
        public int Percent => DesignCapacityMwh <= 0
            ? 0
            : (int)Math.Round(100.0 * FullChargeCapacityMwh / DesignCapacityMwh);
    }

    /// <summary>
    /// Design capacity, current full-charge capacity and cycle count. Read-only, no Acer interface
    /// involved, so it works on every laptop. Null when the pack reports no design capacity, which
    /// would make a percentage meaningless.
    /// </summary>
    public static BatteryHealthInfo? GetBatteryHealth() =>
        SimulationRuntime.ActiveBackend is { } sim
            ? sim.GetSimulatedBatteryHealth()
            : ReadBatteryClassDriver() ?? ReadBatteryClasses() ?? ReadBatteryReport();

    /// <summary>
    /// Windows' battery class driver: <c>IOCTL_BATTERY_QUERY_INFORMATION</c> on the battery device
    /// returns the design and full-charge capacities and the cycle count, without spawning
    /// <c>powercfg</c> and without the WMI classes some battery drivers refuse to instantiate (the
    /// AN16S-61's <c>BatteryStaticData</c> answers "Invalid query"). Read-only, no administrator
    /// rights. OpenSense uses the same surface (§TGP notes).
    /// </summary>
    private static BatteryHealthInfo? ReadBatteryClassDriver()
    {
        var batteryClass = BatteryInterfaceGuid;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (CM_Get_Device_Interface_List_Size(out var length, ref batteryClass, null, 0) != 0 || length == 0)
                return null;

            var paths = new char[length];
            var result = CM_Get_Device_Interface_List(ref batteryClass, null, paths, length, 0);
            if (result == 0x1A) continue; // a battery arrived between the two calls: ask again
            if (result != 0) return null;

            foreach (var path in new string(paths).Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                var handle = CreateFile(path, 0xC0000000, 3, IntPtr.Zero, 3, 0x80, IntPtr.Zero);
                if (handle == InvalidHandleValue) continue;

                try
                {
                    uint wait = 0, tag = 0;
                    if (!DeviceIoControl(handle, IoctlBatteryQueryTag, ref wait, sizeof(uint),
                            ref tag, sizeof(uint), out _, IntPtr.Zero) || tag == 0)
                        continue;

                    var query = new BatteryQueryInformation { BatteryTag = tag, InformationLevel = 0 };
                    var info = new BatteryInformation();
                    if (!DeviceIoControl(handle, IoctlBatteryQueryInformation, ref query,
                            (uint)Marshal.SizeOf<BatteryQueryInformation>(), ref info,
                            (uint)Marshal.SizeOf<BatteryInformation>(), out _, IntPtr.Zero))
                        continue;

                    // Relative units are not mWh: the report below is the reliable source for those.
                    if ((info.Capabilities & BatteryCapacityRelative) != 0) return null;
                    if (info.DesignedCapacity == 0 || info.FullChargedCapacity == 0) return null;

                    var cycles = info.CycleCount is > 0 and < uint.MaxValue ? (int)info.CycleCount : (int?)null;
                    Logger.Info($"System info: battery health from the battery class driver " +
                                $"({info.DesignedCapacity} / {info.FullChargedCapacity} mWh).");
                    return new BatteryHealthInfo(
                        (int)info.DesignedCapacity, (int)info.FullChargedCapacity, cycles);
                }
                finally
                {
                    CloseHandle(handle);
                }
            }

            return null;
        }

        return null;
    }

    /// <summary>
    /// The direct WMI classes, the fallback where the battery class driver does not answer. Some
    /// battery drivers fail to instantiate BatteryStaticData even though the class is listed (the
    /// AN16S-61 does), hence the report fallback below.
    /// </summary>
    private static BatteryHealthInfo? ReadBatteryClasses()
    {
        try
        {
            int design = 0;
            int? cycles = null;

            using (var searcher = new ManagementObjectSearcher(
                       @"root\wmi", "SELECT DesignedCapacity, CycleCount FROM BatteryStaticData"))
            using (var results = searcher.Get())
            {
                foreach (ManagementBaseObject item in results)
                {
                    using (item)
                    {
                        design = Convert.ToInt32(item["DesignedCapacity"] ?? 0);
                        if (item["CycleCount"] is { } reported && Convert.ToInt32(reported) > 0)
                            cycles = Convert.ToInt32(reported);
                        break;
                    }
                }
            }

            var full = 0;
            using (var searcher = new ManagementObjectSearcher(
                       @"root\wmi", "SELECT FullChargedCapacity FROM BatteryFullChargedCapacity"))
            using (var results = searcher.Get())
            {
                foreach (ManagementBaseObject item in results)
                {
                    using (item)
                    {
                        full = Convert.ToInt32(item["FullChargedCapacity"] ?? 0);
                        break;
                    }
                }
            }

            return design > 0 && full > 0 ? new BatteryHealthInfo(design, full, cycles) : null;
        }
        catch (Exception ex) when (ex is ManagementException or UnauthorizedAccessException or FormatException
                                       or InvalidCastException)
        {
            Logger.Info($"System info: BatteryStaticData unavailable ({ex.Message}); using the battery report.");
            return null;
        }
    }

    /// <summary>
    /// <c>powercfg /batteryreport /xml</c> carries the same figures Windows shows, including the
    /// design capacity the class above cannot always provide. Written to a temp file, parsed, deleted.
    /// </summary>
    private static BatteryHealthInfo? ReadBatteryReport()
    {
        var path = Path.Combine(Path.GetTempPath(), $"nhelper-battery-{Guid.NewGuid():N}.xml");
        try
        {
            var start = new ProcessStartInfo("powercfg.exe", $"/batteryreport /xml /output \"{path}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            using var process = Process.Start(start);
            if (process is null) return null;

            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(5000))
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                return null;
            }
            _ = stdoutTask.GetAwaiter().GetResult();
            _ = stderrTask.GetAwaiter().GetResult();

            if (!File.Exists(path)) return null;

            var document = XDocument.Load(path);
            XNamespace ns = "http://schemas.microsoft.com/battery/2012";
            var battery = document.Descendants(ns + "Battery")
                .FirstOrDefault(b => (int?)b.Element(ns + "DesignCapacity") > 0);
            if (battery is null) return null;

            var design = (int?)battery.Element(ns + "DesignCapacity") ?? 0;
            var full = (int?)battery.Element(ns + "FullChargeCapacity") ?? 0;
            var cycles = (int?)battery.Element(ns + "CycleCount");
            if (design <= 0 || full <= 0) return null;

            return new BatteryHealthInfo(design, full, cycles is > 0 ? cycles : null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException)
        {
            Logger.Warn("System info: the battery report could not be read.", ex);
            return null;
        }
        finally
        {
            try { if (File.Exists(path)) File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    public static string GetSystemModel()
    {
        if (SimulationRuntime.ActiveProfile is { } simProfile)
            return simProfile.ModelName;

        if (_cachedModel != null) return _cachedModel;
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT Model FROM Win32_ComputerSystem");
            using var collection = searcher.Get();
            foreach (ManagementBaseObject item in collection)
            {
                using (item)
                {
                    _cachedModel = item["Model"]?.ToString() ?? "Unknown System";
                    return _cachedModel;
                }
            }
        }
        catch { }
        return "Unknown System";
    }

    /// <summary>
    /// Reads the battery's measured charge/discharge rate. Windows does not expose the adapter's
    /// rated wattage through this class, so callers must label these values accordingly.
    /// BatteryStatus is a keyless WMI singleton, so it cannot be refreshed with
    /// <see cref="ManagementObject.Get"/>; query it again on every poll instead.
    /// </summary>
    public static BatteryPowerTelemetry GetBatteryPowerTelemetry()
    {
        if (SimulationRuntime.ActiveBackend is { } sim)
            return sim.GetSimulatedBatteryPowerTelemetry();

        lock (BatteryPowerGate)
        {
            try
            {
                using var searcher = new ManagementObjectSearcher(
                    @"root\wmi",
                    "SELECT PowerOnline, Charging, Discharging, ChargeRate, DischargeRate, Voltage " +
                    "FROM BatteryStatus");
                using var collection = searcher.Get();

                foreach (ManagementBaseObject item in collection)
                {
                    using (item)
                    {
                        if (item is not ManagementObject instance) continue;

                        _batteryPowerFailureLogged = false;
                        return new BatteryPowerTelemetry(
                            ReadBool(instance, "PowerOnline"),
                            ReadBool(instance, "Charging"),
                            ReadBool(instance, "Discharging"),
                            ReadInt(instance, "ChargeRate"),
                            ReadInt(instance, "DischargeRate"),
                            ReadInt(instance, "Voltage"));
                    }
                }

                return new BatteryPowerTelemetry(false, false, false, 0, 0, 0);
            }
            catch (Exception ex)
            {
                if (!_batteryPowerFailureLogged)
                {
                    Logger.Warn("System info: battery power telemetry failed; will retry.", ex);
                    _batteryPowerFailureLogged = true;
                }

                return new BatteryPowerTelemetry(false, false, false, 0, 0, 0);
            }
        }
    }

    /// <summary>
    /// Read-only hardware snapshot for diagnostics. Serial numbers, UUIDs, and other unique
    /// identifiers are deliberately excluded so the bundle is safe to attach to an issue.
    /// </summary>
    public static Dictionary<string, object?> GetDiagnosticsSnapshot()
    {
        if (SimulationRuntime.IsActive)
            return new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["simulated"] = true };

        var result = GetHardwareSnapshot();
        var batteryPower = GetBatteryPowerTelemetry();
        result["batteryPower"] = new Dictionary<string, object?>
        {
            ["powerOnline"] = batteryPower.PowerOnline,
            ["charging"] = batteryPower.Charging,
            ["discharging"] = batteryPower.Discharging,
            ["chargeRateMw"] = batteryPower.ChargeRateMw,
            ["dischargeRateMw"] = batteryPower.DischargeRateMw,
            ["voltageMv"] = batteryPower.VoltageMv
        };
        result["os"] = GetOsSnapshot();
        return result;
    }

    private static bool ReadBool(ManagementBaseObject instance, string property) =>
        instance[property] is bool value && value;

    private static int ReadInt(ManagementBaseObject instance, string property)
    {
        try
        {
            return Convert.ToInt32(instance[property] ?? 0);
        }
        catch
        {
            return 0;
        }
    }

    private static Dictionary<string, object?> GetHardwareSnapshot()
    {
        var result = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

        result["computer"] = QueryOne(
            "SELECT Manufacturer, Model, SystemType, TotalPhysicalMemory, NumberOfLogicalProcessors, PCSystemType " +
            "FROM Win32_ComputerSystem",
            "Manufacturer", "Model", "SystemType", "TotalPhysicalMemory",
            "NumberOfLogicalProcessors", "PCSystemType");

        result["bios"] = QueryOne(
            "SELECT Manufacturer, SMBIOSBIOSVersion, ReleaseDate FROM Win32_BIOS",
            "Manufacturer", "SMBIOSBIOSVersion", "ReleaseDate");

        result["baseboard"] = QueryOne(
            "SELECT Manufacturer, Product, Version FROM Win32_BaseBoard",
            "Manufacturer", "Product", "Version");

        result["cpus"] = QueryMany(
            "SELECT Name, NumberOfCores, NumberOfLogicalProcessors, MaxClockSpeed, CurrentClockSpeed, " +
            "LoadPercentage, Status FROM Win32_Processor",
            8,
            "Name", "NumberOfCores", "NumberOfLogicalProcessors", "MaxClockSpeed",
            "CurrentClockSpeed", "LoadPercentage", "Status");

        result["memoryModules"] = QueryMany(
            "SELECT BankLabel, DeviceLocator, Capacity, Speed, Manufacturer, PartNumber, SMBIOSMemoryType " +
            "FROM Win32_PhysicalMemory",
            16,
            "BankLabel", "DeviceLocator", "Capacity", "Speed", "Manufacturer", "PartNumber", "SMBIOSMemoryType");

        result["gpus"] = QueryMany(
            "SELECT Name, DriverVersion, DriverDate, VideoProcessor, AdapterRAM, Status, " +
            "CurrentHorizontalResolution, CurrentVerticalResolution, CurrentRefreshRate " +
            "FROM Win32_VideoController",
            8,
            "Name", "DriverVersion", "DriverDate", "VideoProcessor", "AdapterRAM", "Status",
            "CurrentHorizontalResolution", "CurrentVerticalResolution", "CurrentRefreshRate");

        result["battery"] = QueryOne(
            "SELECT Name, EstimatedChargeRemaining, BatteryStatus, Chemistry, DesignVoltage " +
            "FROM Win32_Battery",
            "Name", "EstimatedChargeRemaining", "BatteryStatus", "Chemistry", "DesignVoltage");

        result["chassis"] = QueryOne(
            "SELECT ChassisTypes, Manufacturer, Version FROM Win32_SystemEnclosure",
            "ChassisTypes", "Manufacturer", "Version");

        result["storage"] = QueryMany(
            "SELECT Model, InterfaceType, MediaType, Size, Status FROM Win32_DiskDrive",
            8,
            "Model", "InterfaceType", "MediaType", "Size", "Status");

        result["devices"] = QueryMany(
            "SELECT Name, Status, ClassGuid FROM Win32_PnPEntity " +
            "WHERE Name LIKE '%Acer%' OR Name LIKE '%NVIDIA%'",
            50,
            "Name", "Status", "ClassGuid");

        return result;
    }

    private static Dictionary<string, object?> GetOsSnapshot()
    {
        return QueryOne(
            "SELECT Caption, Version, BuildNumber, OSArchitecture, LastBootUpTime, " +
            "TotalVisibleMemorySize, FreePhysicalMemory, Locale FROM Win32_OperatingSystem",
            "Caption", "Version", "BuildNumber", "OSArchitecture", "LastBootUpTime",
            "TotalVisibleMemorySize", "FreePhysicalMemory", "Locale");
    }

    private static Dictionary<string, object?> QueryOne(string wql, params string[] properties)
    {
        var result = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var searcher = new ManagementObjectSearcher(wql);
            using var collection = searcher.Get();
            foreach (ManagementBaseObject item in collection)
            {
                using (item)
                {
                    foreach (var property in properties)
                    {
                        try { result[property] = Normalize(item[property]); }
                        catch { /* property missing on this WMI provider */ }
                    }
                }

                break;
            }
        }
        catch (Exception ex)
        {
            Logger.Warn($"System info: query failed ({wql}).", ex);
            result["Error"] = ex.Message;
        }

        return result;
    }

    private static List<Dictionary<string, object?>> QueryMany(
        string wql,
        int maxRows,
        params string[] properties)
    {
        var result = new List<Dictionary<string, object?>>();
        try
        {
            using var searcher = new ManagementObjectSearcher(wql);
            using var collection = searcher.Get();
            foreach (ManagementBaseObject item in collection)
            {
                using (item)
                {
                    if (result.Count >= maxRows) break;

                    var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                    foreach (var property in properties)
                    {
                        try { row[property] = Normalize(item[property]); }
                        catch { /* property missing on this WMI provider */ }
                    }

                    result.Add(row);
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Warn($"System info: query failed ({wql}).", ex);
            result.Add(new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Error"] = ex.Message
            });
        }

        return result;
    }

    private static object? Normalize(object? value)
    {
        return value switch
        {
            null => null,
            DateTime dateTime => dateTime.ToString("O"),
            Array array => array.Cast<object?>().Select(Normalize).ToArray(),
            string or bool or byte or sbyte or short or ushort or int or uint or long or ulong
                or float or double or decimal => value,
            _ => value.ToString()
        };
    }

    /// <summary>
    /// Cached, D3-safe hardware display names for UI headers and telemetry cards.
    /// Reads CPU name from HKLM and GPU names from WMI metadata (never wakes sleeping NVIDIA dGPUs).
    /// </summary>
    public static HardwareNames GetHardwareNames()
    {
        if (SimulationRuntime.ActiveBackend is { } sim)
            return sim.GetSimulatedHardwareNames();

        if (_cachedHardwareNames != null) return _cachedHardwareNames;

        string rawCpu = ReadRawCpuName();
        var gpus = ReadRawGpuNames();

        string? discrete = null;
        string? integrated = null;
        bool hasNvidia = false;

        foreach (var g in gpus)
        {
            if (g.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase))
            {
                hasNvidia = true;
                discrete ??= ShortenGpuName(g);
            }
            else if (g.Contains("Radeon RX", StringComparison.OrdinalIgnoreCase) ||
                     g.Contains("Intel Arc", StringComparison.OrdinalIgnoreCase))
            {
                discrete ??= ShortenGpuName(g);
            }
            else if (g.Contains("Radeon", StringComparison.OrdinalIgnoreCase) ||
                     g.Contains("Intel", StringComparison.OrdinalIgnoreCase))
            {
                integrated ??= ShortenGpuName(g);
            }
        }

        _cachedHardwareNames = new HardwareNames(
            CpuShort: ShortenCpuName(rawCpu),
            DiscreteGpuShort: discrete,
            IntegratedGpuShort: integrated,
            HasNvidiaGpu: hasNvidia);

        return _cachedHardwareNames;
    }

    private static string ReadRawCpuName()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            if (key?.GetValue("ProcessorNameString") is string name && !string.IsNullOrWhiteSpace(name))
                return name.Trim();
        }
        catch { }

        return "CPU";
    }

    private static List<string> ReadRawGpuNames()
    {
        var list = new List<string>();
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT Name FROM Win32_VideoController");
            using var results = searcher.Get();
            foreach (ManagementBaseObject item in results)
            {
                using (item)
                {
                    var name = item["Name"]?.ToString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(name) &&
                        !name.Contains("Microsoft Basic", StringComparison.OrdinalIgnoreCase))
                    {
                        list.Add(name);
                    }
                }
            }
        }
        catch { }

        return list;
    }

    public static string ShortenCpuName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "CPU";

        var s = raw.Trim();
        s = Regex.Replace(s, @"\(R\)|\(TM\)|\(C\)", "", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\s+w/\s+Radeon.*$", "", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\s+with\s+Radeon.*$", "", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\s*@\s*[\d.]+\s*GHz.*$", "", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"^\d+(?:th|st|nd|rd)\s+Gen\s+", "", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"^(?:AMD|Intel)\s+", "", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\b(?:Processor|CPU|Mobile|Series)\b", "", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\s{2,}", " ").Trim();

        return string.IsNullOrWhiteSpace(s) ? "CPU" : s;
    }

    public static string ShortenGpuName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "GPU";

        var s = raw.Trim();
        bool isIntel = s.Contains("Intel", StringComparison.OrdinalIgnoreCase);
        s = Regex.Replace(s, @"\(R\)|\(TM\)|\(C\)", "", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"^NVIDIA\s+GeForce\s+", "", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"^NVIDIA\s+", "", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"^AMD\s+", "", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"^Intel\s+", "", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\s+Laptop\s+GPU$", "", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\s+Mobile$", "", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\s+Graphics$", "", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\s{2,}", " ").Trim();

        if (isIntel && (s.Equals("UHD", StringComparison.OrdinalIgnoreCase) || s.Equals("HD", StringComparison.OrdinalIgnoreCase)))
            s = "Intel " + s;

        return string.IsNullOrWhiteSpace(s) ? "GPU" : s;
    }

    // --- battery class driver -------------------------------------------------------------

    private const uint IoctlBatteryQueryTag = 0x294040;
    private const uint IoctlBatteryQueryInformation = 0x294044;
    private const uint BatteryCapacityRelative = 0x40000000;

    private static readonly Guid BatteryInterfaceGuid = new("72631E54-78A4-11D0-BCF7-00AA00B7B32A");
    private static readonly IntPtr InvalidHandleValue = new(-1);

    [StructLayout(LayoutKind.Sequential)]
    private struct BatteryQueryInformation
    {
        public uint BatteryTag;
        public uint InformationLevel;
        public int AtRate;
    }

    [StructLayout(LayoutKind.Explicit, Size = 36)]
    private struct BatteryInformation
    {
        [FieldOffset(0)] public uint Capabilities;
        [FieldOffset(12)] public uint DesignedCapacity;
        [FieldOffset(16)] public uint FullChargedCapacity;
        [FieldOffset(32)] public uint CycleCount;
    }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_Interface_List_Size(
        out uint length, ref Guid interfaceClass, string? deviceId, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_Interface_List(
        ref Guid interfaceClass, string? deviceId, [Out] char[] buffer, uint bufferLength, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFile(
        string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes,
        uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        IntPtr device, uint ioControlCode, ref uint input, uint inputSize,
        ref uint output, uint outputSize, out uint returned, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        IntPtr device, uint ioControlCode, ref BatteryQueryInformation input, uint inputSize,
        ref BatteryInformation output, uint outputSize, out uint returned, IntPtr overlapped);
}
