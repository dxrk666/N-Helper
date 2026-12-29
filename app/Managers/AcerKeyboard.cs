using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;
using NHelper.Diagnostics;

namespace NHelper.Managers;

/// <summary>Effects the keyboard controller understands, in its own LightingHID (0xFF5A) wire encoding.</summary>
public enum KeyboardEffect : byte
{
    Direct = 1,
    Static = 2,
    Breathing = 4,
    Neon = 5,

    /// <summary>
    /// The controller's own operating-mode effect: it blinks the keyboard and drives the power/mode
    /// key and cover logo with it. Its colour bytes are palette keys, not a colour — see
    /// <see cref="AcerWmiManager"/>'s mode colours.
    /// </summary>
    OperatingMode = 6,

    Wave = 7,
    Shifting = 8,
    Zoom = 9,
    Meteor = 10,
    Twinkling = 11,
    Combo = 12,
    Ripple = 13,
    Snake = 14,
    Disco = 15
}

/// <summary>A colour as the keyboard takes it.</summary>
public readonly record struct KeyboardColor(byte R, byte G, byte B)
{
    public static KeyboardColor White { get; } = new(255, 255, 255);

    public string ToHex() => $"#{R:X2}{G:X2}{B:X2}";

    /// <summary><c>#RRGGBB</c> (the # is optional); white for anything unparseable.</summary>
    public static KeyboardColor FromHex(string? hex)
    {
        var s = (hex ?? string.Empty).TrimStart('#');
        return s.Length == 6 &&
               uint.TryParse(s, System.Globalization.NumberStyles.AllowHexSpecifier,
                   System.Globalization.CultureInfo.InvariantCulture, out var rgb)
            ? new KeyboardColor((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb)
            : White;
    }
}

/// <summary>
/// The keyboard's LightingHID / ENEK lighting controller on HID UsagePage <c>0xFF5A</c>.
///
/// Discovers any HID device exposing UsagePage <c>0xFF5A</c> regardless of VID/PID or Usage,
/// verifies device IDs via Report <c>0xA1</c> (<c>0x21</c> = Keyboard, <c>0x83</c> = Lid),
/// queries zone count via Report <c>0xA2</c> / <c>0xA3</c> (Usage <c>0x35</c>), and sizes
/// feature report buffers dynamically from <c>FeatureReportByteLength</c> (at least 11 bytes).
/// </summary>
/// <summary>
/// Minimal simulation seam for LightingHID (<c>0xFF5A</c>) discovery and feature writes
/// so simulation sessions never enumerate real USB HID devices.
/// </summary>
internal interface ILightingHidSimulationBackend
{
    AcerKeyboard.CachedDeviceInfo? ProbeDevice();
    bool SendFeature(byte[] packet, string operation);
}

internal static class AcerKeyboard
{
    public const ushort UsagePage = 0xFF5A;

    private const byte ReportIdDeviceList = 0xA1;
    private const byte ReportIdSelectDevice = 0xA2;
    private const byte ReportIdDeviceInfo = 0xA3;
    private const byte ReportIdSetMode = 0xA4;
    private const byte KeyboardDevice = 0x21;

    /// <summary>The cover logo on the lid (<c>0x83</c>, verified from Report <c>0xA1</c>).</summary>
    public const byte LidDevice = 0x83;

    private const ushort UsageZoneCount = 0x35;
    internal const int MinimumPacketLength = 11;
    internal const int StaticZoneDelayMs = 20;
    private const int QuerySettleDelayMs = 20;
    private const int HidRetryAttempts = 5;

    public const int DefaultZoneCount = 4;
    public const int MaxZoneCount = 16;
    public const int MinSpeed = 1;
    public const int MaxSpeed = 9;

    internal sealed record CachedDeviceInfo(
        string Path,
        ushort VendorId,
        ushort ProductId,
        int ReportLength,
        int ZoneCount,
        bool HasLidDevice);

    private static readonly object CacheGate = new();
    private static bool _probed;
    private static long _cacheGeneration;
    private static CachedDeviceInfo? _cachedDevice;
    private static volatile ILightingHidSimulationBackend? _simulationBackend;

    internal static Action<int>? SleepOverride { get; set; }
    internal static Func<byte[], bool>? SendFeatureOverrideForTest { get; set; }
    internal static CachedDeviceInfo? CachedDeviceOverrideForTest { get; set; }
    internal static Func<CachedDeviceInfo?>? ProbeDeviceOverrideForTest { get; set; }

    internal static void ResetForSimulation() => InvalidateCache();

    internal static IDisposable UseSimulationBackend(ILightingHidSimulationBackend backend)
    {
        ArgumentNullException.ThrowIfNull(backend);
        ILightingHidSimulationBackend? previous;
        lock (CacheGate)
        {
            previous = _simulationBackend;
            _simulationBackend = backend;
            _cacheGeneration++;
            _probed = false;
            _cachedDevice = null;
        }
        return new SimulationBackendScope(backend, previous);
    }

    private sealed class SimulationBackendScope : IDisposable
    {
        private readonly ILightingHidSimulationBackend _installed;
        private readonly ILightingHidSimulationBackend? _previous;
        private int _disposed;

        public SimulationBackendScope(
            ILightingHidSimulationBackend installed,
            ILightingHidSimulationBackend? previous)
        {
            _installed = installed;
            _previous = previous;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            lock (CacheGate)
            {
                if (ReferenceEquals(_simulationBackend, _installed))
                    _simulationBackend = _previous;
                _cacheGeneration++;
                _probed = false;
                _cachedDevice = null;
            }
        }
    }

    /// <summary>Invalidates cached HID discovery metadata (call on resume or write errors).</summary>
    public static void InvalidateCache()
    {
        lock (CacheGate)
        {
            _cacheGeneration++;
            _probed = false;
            _cachedDevice = null;
        }
    }

    internal static bool IsCachePopulatedForTest
    {
        get
        {
            lock (CacheGate)
                return _probed;
        }
    }

    internal static long CacheGenerationForTest
    {
        get
        {
            lock (CacheGate)
                return _cacheGeneration;
        }
    }

    /// <summary>True when this machine exposes a LightingHID (<c>0xFF5A</c>) keyboard interface.</summary>
    public static bool IsAvailable() => GetCachedOrProbe() != null;

    /// <summary>The number of zones reported by the active LightingHID controller (defaults to 4).</summary>
    public static int ZoneCount => GetCachedOrProbe()?.ZoneCount ?? DefaultZoneCount;

    /// <summary>True when Report <c>0xA1</c> confirmed the lid logo device (<c>0x83</c>).</summary>
    public static bool HasLidDevice => GetCachedOrProbe()?.HasLidDevice ?? false;

    internal static CachedDeviceInfo? GetCachedOrProbe()
    {
        if (CachedDeviceOverrideForTest is { } testDevice)
            return testDevice;

        long generation;
        lock (CacheGate)
        {
            if (_probed)
                return _cachedDevice;
            generation = _cacheGeneration;
        }

        var discovered = ProbeDeviceOverrideForTest != null
            ? ProbeDeviceOverrideForTest()
            : _simulationBackend != null
                ? _simulationBackend.ProbeDevice()
                : ProbeDevice();

        lock (CacheGate)
        {
            if (_cacheGeneration != generation)
            {
                // InvalidateCache() ran while this probe was in flight outside the lock; discard the
                // stale result instead of repopulating the cache.
                return _probed ? _cachedDevice : null;
            }

            if (!_probed)
            {
                _cachedDevice = discovered;
                _probed = true;
            }
            return _cachedDevice;
        }
    }

    private static CachedDeviceInfo? ProbeDevice()
    {
        try
        {
            foreach (var path in HidDevice.Paths())
            {
                using var device = HidDevice.OpenPath(path);
                if (device == null) continue;
                if (device.UsagePage != UsagePage) continue;

                var reportLength = Math.Max((int)device.FeatureReportByteLength, MinimumPacketLength);
                var reportA1 = new byte[reportLength];
                reportA1[0] = ReportIdDeviceList;
                if (!TryGetFeatureWithRetry(device, reportA1))
                    continue;

                var (hasKeyboard, hasLid) = ParseDeviceAttributeReport(reportA1);
                if (!hasKeyboard)
                    continue;

                var zoneCount = QueryZoneCount(device, reportLength);
                Logger.Info(
                    $"Keyboard: LightingHID 0xFF5A discovered (VID=0x{device.VendorId:X4}, " +
                    $"PID=0x{device.ProductId:X4}, reportLen={reportLength}, zones={zoneCount}, lid={hasLid}).");

                return new CachedDeviceInfo(
                    path, device.VendorId, device.ProductId, reportLength, zoneCount, hasLid);
            }
        }
        catch (Exception ex)
        {
            Logger.Warn("Keyboard: could not probe LightingHID 0xFF5A interfaces.", ex);
        }

        return null;
    }

    private static int QueryZoneCount(HidDevice device, int reportLength)
    {
        try
        {
            var selectReport = new byte[reportLength];
            selectReport[0] = ReportIdSelectDevice;
            selectReport[1] = KeyboardDevice;
            if (!TrySetFeatureWithRetry(device, selectReport))
                return DefaultZoneCount;

            Sleep(QuerySettleDelayMs);

            var infoReport = new byte[reportLength];
            infoReport[0] = ReportIdDeviceInfo;
            if (!TryGetFeatureWithRetry(device, infoReport))
                return DefaultZoneCount;

            var parsed = device.ReadFeatureUsageValue(ReportIdDeviceInfo, UsageZoneCount, infoReport);
            if (parsed is >= 1 and <= MaxZoneCount)
                return (int)parsed.Value;
        }
        catch (Exception ex)
        {
            Logger.Warn("Keyboard: LightingHID 0xA2/0xA3 zone count query failed; falling back to 4 zones.", ex);
        }

        return DefaultZoneCount;
    }

    private static bool TryGetFeatureWithRetry(HidDevice device, byte[] report)
    {
        var reportId = report[0];
        for (var attempt = 0; attempt < HidRetryAttempts; attempt++)
        {
            if (attempt > 0) Sleep(QuerySettleDelayMs);
            Array.Clear(report);
            report[0] = reportId;
            if (device.GetFeature(report))
                return true;
        }

        var err = Marshal.GetLastWin32Error();
        Logger.Warn($"Keyboard: LightingHID GetFeature(0x{reportId:X2}) failed after {HidRetryAttempts} attempts (Win32 error {err}).");
        return false;
    }

    private static bool TrySetFeatureWithRetry(HidDevice device, byte[] report)
    {
        for (var attempt = 0; attempt < HidRetryAttempts; attempt++)
        {
            if (attempt > 0) Sleep(QuerySettleDelayMs);
            if (device.SetFeature(report))
                return true;
        }

        var err = Marshal.GetLastWin32Error();
        Logger.Warn($"Keyboard: LightingHID SetFeature(0x{report[0]:X2}) failed after {HidRetryAttempts} attempts (Win32 error {err}).");
        return false;
    }

    internal static (bool HasKeyboard, bool HasLid) ParseDeviceAttributeReport(ReadOnlySpan<byte> report)
    {
        if (report.Length < 2)
            return (false, false);

        var count = Math.Min((int)report[1], report.Length - 2);
        bool hasKeyboard = false;
        bool hasLid = false;
        for (var i = 0; i < count; i++)
        {
            var id = report[2 + i];
            if (id == KeyboardDevice) hasKeyboard = true;
            else if (id == LidDevice) hasLid = true;
        }

        return (hasKeyboard, hasLid);
    }

    private static ushort AllZonesMask(int zoneCount)
    {
        var clamped = Math.Clamp(zoneCount, 1, MaxZoneCount);
        return (ushort)((1 << clamped) - 1);
    }

    private static bool TakesDirection(KeyboardEffect effect) =>
        effect is KeyboardEffect.Wave or KeyboardEffect.Shifting or KeyboardEffect.Snake;

    internal static byte[] BuildZoneColorPacket(
        int zoneIndex,
        KeyboardColor color,
        int brightness,
        int reportLength = MinimumPacketLength)
    {
        var length = Math.Max(reportLength, MinimumPacketLength);
        var zoneMask = (ushort)(1 << Math.Clamp(zoneIndex, 0, MaxZoneCount - 1));
        var packet = new byte[length];
        packet[0] = ReportIdSetMode;
        packet[1] = KeyboardDevice;
        packet[2] = (byte)KeyboardEffect.Static;
        packet[3] = (byte)Math.Clamp(brightness, 0, 100);
        packet[4] = 0; // speed: unused by Static
        packet[5] = 0; // direction: 0 for static per-zone writes
        packet[6] = color.R;
        packet[7] = color.G;
        packet[8] = color.B;
        packet[9] = (byte)(zoneMask & 0xFF);
        packet[10] = (byte)((zoneMask >> 8) & 0xFF);
        return packet;
    }

    internal static byte[] BuildEffectPacket(
        KeyboardEffect effect,
        int brightness,
        int speed,
        bool leftwards,
        KeyboardColor color,
        byte device = KeyboardDevice,
        int zoneCount = DefaultZoneCount,
        int reportLength = MinimumPacketLength)
    {
        var length = Math.Max(reportLength, MinimumPacketLength);
        var zoneMask = AllZonesMask(zoneCount);
        var packet = new byte[length];
        packet[0] = ReportIdSetMode;
        packet[1] = device;
        packet[2] = (byte)effect;
        packet[3] = (byte)Math.Clamp(brightness, 0, 100);
        packet[4] = effect == KeyboardEffect.Static
            ? (byte)0
            : (byte)Math.Clamp(speed, MinSpeed, MaxSpeed);
        packet[5] = TakesDirection(effect) ? (byte)(leftwards ? 2 : 1) : (byte)0;
        packet[6] = color.R;
        packet[7] = color.G;
        packet[8] = color.B;
        packet[9] = (byte)(zoneMask & 0xFF);
        packet[10] = (byte)((zoneMask >> 8) & 0xFF);
        return packet;
    }

    internal static byte[] BuildBlinkPacket(
        KeyboardColor modeColor,
        int zoneCount = DefaultZoneCount,
        int reportLength = MinimumPacketLength)
    {
        var length = Math.Max(reportLength, MinimumPacketLength);
        var zoneMask = AllZonesMask(zoneCount);
        var packet = new byte[length];
        packet[0] = ReportIdSetMode;
        packet[1] = KeyboardDevice;
        packet[2] = (byte)KeyboardEffect.OperatingMode;
        packet[3] = 100; // 0x64 full brightness per AcerLightingService OPMODE protocol
        packet[4] = 0;   // speed = 0
        packet[5] = 0;   // direction = 0
        packet[6] = modeColor.R;
        packet[7] = modeColor.G;
        packet[8] = modeColor.B;
        packet[9] = (byte)(zoneMask & 0xFF);
        packet[10] = (byte)((zoneMask >> 8) & 0xFF);
        return packet;
    }

    /// <summary>
    /// Sets one colour per zone in Static mode.
    /// </summary>
    public static bool SetZoneColors(
        IReadOnlyList<KeyboardColor> colors,
        int brightness,
        int? interZoneDelayMs = null)
    {
        var zoneCount = ZoneCount;
        var levels = new int[zoneCount];
        for (var i = 0; i < levels.Length; i++) levels[i] = brightness;
        return SetZoneColors(colors, levels, interZoneDelayMs);
    }

    /// <summary>
    /// Sets one colour and one brightness per zone. Uses <c>direction = 0</c>, a 20 ms inter-zone
    /// delay in static mode (overridable to 0 ms for high-FPS lighting sync), and aggregates success
    /// with logical AND so partial failures return <see langword="false"/>.
    /// </summary>
    public static bool SetZoneColors(
        IReadOnlyList<KeyboardColor> colors,
        IReadOnlyList<int> brightness,
        int? interZoneDelayMs = null)
    {
        if (colors is null || colors.Count == 0)
            return false;

        var info = GetCachedOrProbe();
        if (info == null)
            return false;

        var zoneCount = Math.Clamp(info.ZoneCount, 0, MaxZoneCount);
        if (zoneCount <= 0)
            return false;

        var delayMs = interZoneDelayMs ?? StaticZoneDelayMs;
        var reportLength = Math.Max(info.ReportLength, MinimumPacketLength);

        if (SendFeatureOverrideForTest is { } testSender)
        {
            var allOk = true;
            for (var zone = 0; zone < zoneCount; zone++)
            {
                var color = zone < colors.Count ? colors[zone] : KeyboardColor.White;
                var level = zone < brightness.Count ? brightness[zone] : 0;
                var packet = BuildZoneColorPacket(zone, color, level, reportLength);
                allOk &= testSender(packet);
                if (delayMs > 0) Sleep(delayMs);
            }
            if (!allOk) InvalidateCache();
            return allOk;
        }

        if (_simulationBackend is { } simBackend)
        {
            var allOk = true;
            for (var zone = 0; zone < zoneCount; zone++)
            {
                var color = zone < colors.Count ? colors[zone] : KeyboardColor.White;
                var level = zone < brightness.Count ? brightness[zone] : 0;
                var packet = BuildZoneColorPacket(zone, color, level, reportLength);
                allOk &= simBackend.SendFeature(packet, $"SetZoneColors(zone={zone})");
            }
            if (!allOk) InvalidateCache();
            return allOk;
        }

        using var device = HidDevice.OpenPath(info.Path);
        if (device == null)
        {
            Logger.Warn($"Keyboard: could not reopen LightingHID path (Win32 error {Marshal.GetLastWin32Error()}); invalidating cache.");
            InvalidateCache();
            return false;
        }

        var ok = true;
        for (var zone = 0; zone < zoneCount; zone++)
        {
            var color = zone < colors.Count ? colors[zone] : KeyboardColor.White;
            var level = zone < brightness.Count ? brightness[zone] : 0;
            var packet = BuildZoneColorPacket(zone, color, level, reportLength);
            var written = delayMs > 0 ? TrySetFeatureWithRetry(device, packet) : device.SetFeature(packet);
            ok &= written;
            if (delayMs > 0) Sleep(delayMs);
        }

        if (!ok)
        {
            Logger.Warn($"Keyboard: LightingHID SetZoneColors failed (Win32 error {Marshal.GetLastWin32Error()}); invalidating cache.");
            InvalidateCache();
        }

        return ok;
    }

    /// <summary>
    /// Sets one effect across all zones. <paramref name="device"/> is <see cref="KeyboardDevice"/>
    /// for the keyboard or <see cref="LidDevice"/> for the cover logo.
    /// </summary>
    public static bool SetEffect(
        KeyboardEffect effect,
        int brightness,
        int speed,
        bool leftwards,
        KeyboardColor color,
        byte device = KeyboardDevice)
    {
        var info = GetCachedOrProbe();
        if (info == null)
            return false;
        if (device == LidDevice && !info.HasLidDevice)
            return false;

        var packet = BuildEffectPacket(
            effect, brightness, speed, leftwards, color, device,
            info.ZoneCount, info.ReportLength);

        return SendSingleFeature(packet, "SetEffect");
    }

    /// <summary>
    /// Maps a saved effect name onto the controller's mode byte. Preserves legacy names
    /// (<c>Shifting</c>, <c>Meteor</c>, <c>Twinkling</c>) alongside the real extended wire codes
    /// (<c>Combo=12</c>, <c>Ripple=13</c>, <c>Snake=14</c>, <c>Disco=15</c>).
    /// </summary>
    public static KeyboardEffect ParseEffect(string? name) => (name?.Trim().ToLowerInvariant()) switch
    {
        "direct" => KeyboardEffect.Direct,
        "static" => KeyboardEffect.Static,
        "breathing" => KeyboardEffect.Breathing,
        "neon" => KeyboardEffect.Neon,
        "wave" => KeyboardEffect.Wave,
        "shifting" => KeyboardEffect.Shifting,
        "zoom" => KeyboardEffect.Zoom,
        "meteor" => KeyboardEffect.Meteor,
        "twinkling" => KeyboardEffect.Twinkling,
        "combo" => KeyboardEffect.Combo,
        "ripple" => KeyboardEffect.Ripple,
        "snake" => KeyboardEffect.Snake,
        "disco" => KeyboardEffect.Disco,
        _ => KeyboardEffect.Static
    };

    /// <summary>
    /// The controller's own mode-change acknowledgement (<c>OPMODE</c>, mode <c>0x06</c>).
    /// </summary>
    public static bool Blink(KeyboardColor modeColor)
    {
        var info = GetCachedOrProbe();
        if (info == null)
            return false;

        var packet = BuildBlinkPacket(modeColor, info.ZoneCount, info.ReportLength);
        return SendSingleFeature(packet, "Blink");
    }

    private static bool SendSingleFeature(byte[] packet, string operation)
    {
        if (SendFeatureOverrideForTest is { } testSender)
        {
            var testOk = testSender(packet);
            if (!testOk) InvalidateCache();
            return testOk;
        }

        if (_simulationBackend is { } simBackend)
        {
            var simOk = simBackend.SendFeature(packet, operation);
            if (!simOk) InvalidateCache();
            return simOk;
        }

        var info = GetCachedOrProbe();
        if (info == null)
            return false;

        using var handle = HidDevice.OpenPath(info.Path);
        if (handle == null)
        {
            Logger.Warn($"Keyboard: LightingHID {operation} could not reopen device (Win32 error {Marshal.GetLastWin32Error()}); invalidating cache.");
            InvalidateCache();
            return false;
        }

        var ok = TrySetFeatureWithRetry(handle, packet);
        if (!ok)
        {
            Logger.Warn($"Keyboard: LightingHID {operation} failed (Win32 error {Marshal.GetLastWin32Error()}); invalidating cache.");
            InvalidateCache();
        }

        return ok;
    }

    private static void Sleep(int ms)
    {
        if (SleepOverride is { } custom)
        {
            custom(ms);
            return;
        }
        if (_simulationBackend != null)
            return;
        Thread.Sleep(ms);
    }

    internal static bool TryReadHidCaps<TCaps>(
        IntPtr preparsed,
        IDisposable handle,
        Func<IntPtr, (int Status, TCaps Caps)> getCaps,
        Action<IntPtr> freePreparsed,
        out TCaps caps)
        where TCaps : struct
    {
        caps = default;
        var succeeded = false;
        try
        {
            var result = getCaps(preparsed);
            if (result.Status >= 0)
            {
                caps = result.Caps;
                succeeded = true;
                return true;
            }
            return false;
        }
        catch (Exception ex)
        {
            Logger.Warn("Keyboard: HidP_GetCaps failed while inspecting HID interface.", ex);
            return false;
        }
        finally
        {
            if (!succeeded)
            {
                if (preparsed != IntPtr.Zero)
                {
                    try { freePreparsed(preparsed); } catch { }
                }
                try { handle.Dispose(); } catch { }
            }
        }
    }

    /// <summary>A matched HID interface opened for feature reports and preparsed usage queries.</summary>
    private sealed class HidDevice : IDisposable
    {
        private const int HidPFeature = 2;
        private const int HidPStatusSuccess = 0x00110000;

        private readonly SafeFileHandle _handle;
        private IntPtr _preparsedData;

        public ushort VendorId { get; }
        public ushort ProductId { get; }
        public ushort UsagePage { get; }
        public ushort Usage { get; }
        public ushort FeatureReportByteLength { get; }
        public ushort NumberFeatureValueCaps { get; }

        private HidDevice(
            SafeFileHandle handle,
            IntPtr preparsedData,
            ushort vendorId,
            ushort productId,
            HidCaps caps)
        {
            _handle = handle;
            _preparsedData = preparsedData;
            VendorId = vendorId;
            ProductId = productId;
            UsagePage = caps.UsagePage;
            Usage = caps.Usage;
            FeatureReportByteLength = caps.FeatureReportByteLength;
            NumberFeatureValueCaps = caps.NumberFeatureValueCaps;
        }

        public static HidDevice? OpenPath(string path)
        {
            var handle = CreateFileW(
                path, 0x80000000u | 0x40000000u, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);

            if (handle.IsInvalid)
            {
                handle.Dispose();
                return null;
            }

            var attributes = new HidAttributes { Size = Marshal.SizeOf<HidAttributes>() };
            IntPtr preparsed;
            try
            {
                if (!HidD_GetAttributes(handle, ref attributes) ||
                    !HidD_GetPreparsedData(handle, out preparsed))
                {
                    handle.Dispose();
                    return null;
                }
            }
            catch (Exception ex)
            {
                Logger.Warn("Keyboard: HID attribute/preparsed query failed.", ex);
                handle.Dispose();
                return null;
            }

            if (!TryReadHidCaps(
                    preparsed,
                    handle,
                    static p =>
                    {
                        var c = new HidCaps();
                        var status = HidP_GetCaps(p, ref c);
                        return (status, c);
                    },
                    static p => HidD_FreePreparsedData(p),
                    out var caps))
            {
                return null;
            }

            return new HidDevice(handle, preparsed, attributes.VendorId, attributes.ProductId, caps);
        }

        public bool SetFeature(byte[] packet) => HidD_SetFeature(_handle, packet, packet.Length);

        public bool GetFeature(byte[] packet) => HidD_GetFeature(_handle, packet, packet.Length);

        public uint? ReadFeatureUsageValue(byte reportId, ushort usage, byte[] report)
        {
            if (_preparsedData == IntPtr.Zero || NumberFeatureValueCaps == 0)
                return null;

            ushort capsLength = NumberFeatureValueCaps;
            var valueCaps = new HidPValueCaps[capsLength];
            if (HidP_GetValueCaps(HidPFeature, valueCaps, ref capsLength, _preparsedData) != HidPStatusSuccess)
                return null;

            for (var i = 0; i < capsLength; i++)
            {
                var cap = valueCaps[i];
                if (cap.ReportID != reportId) continue;

                var matches = cap.IsRange != 0
                    ? usage >= cap.UsageMin && usage <= cap.UsageMax
                    : cap.UsageMin == usage;
                if (!matches) continue;

                if (cap.ReportCount <= 1)
                {
                    if (HidP_GetUsageValue(
                            HidPFeature, cap.UsagePage, cap.LinkCollection, usage,
                            out var value, _preparsedData, report, (uint)report.Length) == HidPStatusSuccess)
                    {
                        return value;
                    }
                }
                else
                {
                    var byteLen = Math.Max(2, (cap.BitSize * cap.ReportCount + 7) / 8);
                    var raw = new byte[byteLen];
                    if (HidP_GetUsageValueArray(
                            HidPFeature, cap.UsagePage, cap.LinkCollection, usage,
                            raw, (ushort)raw.Length, _preparsedData, report, (uint)report.Length) == HidPStatusSuccess)
                    {
                        uint decoded = 0;
                        var bytesToRead = Math.Min(raw.Length, 4);
                        for (var b = 0; b < bytesToRead; b++)
                            decoded |= (uint)raw[b] << (b * 8);
                        return decoded;
                    }
                }
            }

            return null;
        }

        public void Dispose()
        {
            if (_preparsedData != IntPtr.Zero)
            {
                HidD_FreePreparsedData(_preparsedData);
                _preparsedData = IntPtr.Zero;
            }
            _handle.Dispose();
        }

        public static IReadOnlyList<string> Paths()
        {
            HidD_GetHidGuid(out var guid);

            if (CM_Get_Device_Interface_List_SizeW(out var length, ref guid, null, 0) != 0 || length <= 0)
                return Array.Empty<string>();

            var buffer = new char[length];
            if (CM_Get_Device_Interface_ListW(ref guid, null, buffer, length, 0) != 0)
                return Array.Empty<string>();

            return new string(buffer).Split('\0', StringSplitOptions.RemoveEmptyEntries);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HidAttributes
        {
            public int Size;
            public ushort VendorId;
            public ushort ProductId;
            public ushort VersionNumber;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HidCaps
        {
            public ushort Usage;
            public ushort UsagePage;
            public ushort InputReportByteLength;
            public ushort OutputReportByteLength;
            public ushort FeatureReportByteLength;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)] public ushort[] Reserved;
            public ushort NumberLinkCollectionNodes;
            public ushort NumberInputButtonCaps;
            public ushort NumberInputValueCaps;
            public ushort NumberInputDataIndices;
            public ushort NumberOutputButtonCaps;
            public ushort NumberOutputValueCaps;
            public ushort NumberOutputDataIndices;
            public ushort NumberFeatureButtonCaps;
            public ushort NumberFeatureValueCaps;
            public ushort NumberFeatureDataIndices;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HidPValueCaps
        {
            public ushort UsagePage;
            public byte ReportID;
            public byte IsAlias;
            public ushort BitField;
            public ushort LinkCollection;
            public ushort LinkUsage;
            public ushort LinkUsagePage;
            public byte IsRange;
            public byte IsStringRange;
            public byte IsDesignatorRange;
            public byte IsAbsolute;
            public byte HasNull;
            public byte Reserved;
            public ushort BitSize;
            public ushort ReportCount;
            public ushort Reserved2_0;
            public ushort Reserved2_1;
            public ushort Reserved2_2;
            public ushort Reserved2_3;
            public ushort Reserved2_4;
            public uint UnitsExp;
            public uint Units;
            public int LogicalMin;
            public int LogicalMax;
            public int PhysicalMin;
            public int PhysicalMax;
            public ushort UsageMin;
            public ushort UsageMax;
            public ushort StringMin;
            public ushort StringMax;
            public ushort DesignatorMin;
            public ushort DesignatorMax;
            public ushort DataIndexMin;
            public ushort DataIndexMax;
        }

        [DllImport("hid.dll")]
        private static extern void HidD_GetHidGuid(out Guid guid);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        private static extern int CM_Get_Device_Interface_List_SizeW(
            out int length, ref Guid guid, string? deviceId, int flags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        private static extern int CM_Get_Device_Interface_ListW(
            ref Guid guid, string? deviceId, char[] buffer, int length, int flags);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(
            string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

        [DllImport("hid.dll")]
        private static extern bool HidD_GetAttributes(SafeFileHandle handle, ref HidAttributes attributes);

        [DllImport("hid.dll")]
        private static extern bool HidD_GetPreparsedData(SafeFileHandle handle, out IntPtr data);

        [DllImport("hid.dll")]
        private static extern bool HidD_FreePreparsedData(IntPtr data);

        [DllImport("hid.dll")]
        private static extern int HidP_GetCaps(IntPtr data, ref HidCaps caps);

        [DllImport("hid.dll")]
        private static extern int HidP_GetValueCaps(
            int reportType, [Out] HidPValueCaps[] valueCaps, ref ushort valueCapsLength, IntPtr preparsedData);

        [DllImport("hid.dll")]
        private static extern int HidP_GetUsageValue(
            int reportType, ushort usagePage, ushort linkCollection, ushort usage,
            out uint usageValue, IntPtr preparsedData, byte[] report, uint reportLength);

        [DllImport("hid.dll")]
        private static extern int HidP_GetUsageValueArray(
            int reportType, ushort usagePage, ushort linkCollection, ushort usage,
            byte[] usageValue, ushort usageValueByteLength, IntPtr preparsedData, byte[] report, uint reportLength);

        [DllImport("hid.dll", SetLastError = true)]
        private static extern bool HidD_SetFeature(SafeFileHandle handle, byte[] buffer, int length);

        [DllImport("hid.dll", SetLastError = true)]
        private static extern bool HidD_GetFeature(SafeFileHandle handle, byte[] buffer, int length);
    }
}
