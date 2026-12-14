using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using NHelper.Diagnostics;
using NHelper.Managers;

namespace NHelper.Managers.Lighting;

internal static class WasapiAudioCapture
{
    private static readonly HashSet<string> LoggedSourceFailures = new(StringComparer.Ordinal);

    /// <summary>
    /// Active render endpoints, the default first. A machine can make a virtual output the default
    /// (FxSound, a Bluetooth stack) and that device may refuse loopback capture, so the capture and
    /// the meter walk the list instead of giving up on the first refusal. The caller owns the
    /// returned device interfaces.
    /// </summary>
    internal static List<(IMMDevice Device, string Id)> RenderEndpoints()
    {
        var found = new List<(IMMDevice Device, string Id)>();
        IMMDeviceEnumerator? enumerator = null;
        try
        {
            enumerator = (WasapiAudioCapture.IMMDeviceEnumerator)new MMDeviceEnumeratorClass();
            if (enumerator.GetDefaultAudioEndpoint(0, 0, out var preferred) == 0 && preferred != null)
            {
                preferred.GetId(out var id);
                found.Add((preferred, id ?? "default output"));
            }

            if (enumerator.EnumAudioEndpoints(0, 1, out var devices) == 0 && devices != null)
            {
                try
                {
                    devices.GetCount(out var count);
                    for (var index = 0; index < count; index++)
                    {
                        if (devices.Item(index, out var device) != 0 || device == null) continue;
                        device.GetId(out var id);
                        var key = id ?? $"output #{index}";
                        if (found.Any(entry => string.Equals(entry.Id, key, StringComparison.OrdinalIgnoreCase)))
                        {
                            ReleaseCom(device);
                            continue;
                        }
                        found.Add((device, key));
                    }
                }
                finally
                {
                    ReleaseCom(devices);
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Warn("Sound sync: could not list the output devices.", ex);
        }
        finally
        {
            ReleaseCom(enumerator);
        }

        return found;
    }

    /// <summary>The current default output endpoint, or empty when Windows will not say.</summary>
    /// <remarks>
    /// Polled by the sound loop: a capture opened on the previous default keeps returning silence
    /// after the user switches outputs, which reads as a broken sync rather than the wrong device.
    /// </remarks>
    internal static string DefaultRenderEndpointId()
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        try
        {
            enumerator = (WasapiAudioCapture.IMMDeviceEnumerator)new MMDeviceEnumeratorClass();
            if (enumerator.GetDefaultAudioEndpoint(0, 0, out device) != 0 || device == null) return "";
            device.GetId(out var id);
            return id ?? "";
        }
        catch
        {
            return "";
        }
        finally
        {
            ReleaseCom(device);
            ReleaseCom(enumerator);
        }
    }

    /// <summary>Posts a device failure once per session; the tray retries a failed sync every 10 s.</summary>
    internal static void WarnOnce(string key, string message, Exception? exception = null)
    {
        lock (LoggedSourceFailures)
        {
            if (!LoggedSourceFailures.Add(key)) return;
        }

        Logger.Warn(message, exception);
    }

    internal static void ReleaseCom(object? instance)
    {
        if (instance != null && Marshal.IsComObject(instance))
        {
            try { Marshal.ReleaseComObject(instance); } catch { }
        }
    }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(
            int dataFlow, int stateMask,
            [MarshalAs(UnmanagedType.Interface)] out IMMDeviceCollection devices);
        [PreserveSig] int GetDefaultAudioEndpoint(
            int dataFlow, int role, [MarshalAs(UnmanagedType.Interface)] out IMMDevice endpoint);
        [PreserveSig] int GetDevice(
            [MarshalAs(UnmanagedType.LPWStr)] string id,
            [MarshalAs(UnmanagedType.Interface)] out IMMDevice device);
        [PreserveSig] int RegisterEndpointNotificationCallback(IntPtr client);
        [PreserveSig] int UnregisterEndpointNotificationCallback(IntPtr client);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int Item(int index, [MarshalAs(UnmanagedType.Interface)] out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMDevice
    {
        [PreserveSig] int Activate(
            ref Guid iid, int clsCtx, IntPtr activationParams,
            [MarshalAs(UnmanagedType.IUnknown)] out object instance);
        [PreserveSig] int OpenPropertyStore(int access, out IntPtr properties);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetState(out int state);
    }

    [ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioMeterInformation
    {
        [PreserveSig] int GetPeakValue(out float peak);
        [PreserveSig] int GetMeteringChannelCount(out int channelCount);
        [PreserveSig] int GetChannelsPeakValues(int channelCount, [Out] float[] peakValues);
        [PreserveSig] int QueryHardwareSupport(out int hardwareSupportMask);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioClient
    {
        [PreserveSig] int Initialize(
            int shareMode, uint streamFlags, long bufferDuration, long periodicity,
            IntPtr format, IntPtr sessionGuid);
        [PreserveSig] int GetBufferSize(out uint bufferFrames);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out uint padding);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closest);
        [PreserveSig] int GetMixFormat(out IntPtr format);
        [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr handle);
        [PreserveSig] int GetService(
            ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IAudioCaptureClient service);
    }

    [ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(
            out IntPtr data, out uint frameCount, out uint flags,
            out ulong devicePosition, out ulong qpcPosition);
        [PreserveSig] int ReleaseBuffer(uint frameCount);
        [PreserveSig] int GetNextPacketSize(out uint frameCount);
    }
}

/// <summary>
/// The default render endpoint's peak meter (system audio, not the microphone). The peak is
/// square-rooted so quiet passages still move, and clamped after a modest gain.
/// </summary>
internal sealed class AudioMeter : IDisposable
{
    private WasapiAudioCapture.IMMDevice? _device;
    private WasapiAudioCapture.IAudioMeterInformation? _meter;

    /// <summary>The endpoint this meter is holding, so a default-device change can be noticed.</summary>
    public string EndpointId { get; private set; } = "";

    public static AudioMeter? TryCreate()
    {
        var endpoints = WasapiAudioCapture.RenderEndpoints();
        for (var index = 0; index < endpoints.Count; index++)
        {
            var (device, id) = endpoints[index];
            var meter = new AudioMeter { _device = device, EndpointId = id };
            var iid = typeof(WasapiAudioCapture.IAudioMeterInformation).GUID;
            if (device.Activate(ref iid, 23, IntPtr.Zero, out var instance) == 0 &&
                instance is WasapiAudioCapture.IAudioMeterInformation audio)
            {
                meter._meter = audio;
                for (var rest = index + 1; rest < endpoints.Count; rest++)
                    WasapiAudioCapture.ReleaseCom(endpoints[rest].Device);
                return meter;
            }

            WasapiAudioCapture.WarnOnce("meter:" + id, $"Sound sync: {id} has no peak meter.");
            meter.Dispose();
        }

        return null;
    }

    public float Peak()
    {
        if (_meter == null || _meter.GetPeakValue(out var peak) != 0) return 0;
        return Math.Clamp(peak, 0f, 1f);
    }

    public void Dispose()
    {
        Release(_meter);
        Release(_device);
        _meter = null;
        _device = null;
    }

    private static void Release(object? instance)
    {
        if (instance != null && Marshal.IsComObject(instance))
        {
            try { Marshal.ReleaseComObject(instance); } catch { }
        }
    }
}

/// <summary>
/// WASAPI loopback on the default render endpoint, downmixed to mono and kept in a short ring
/// so the FFT always has the latest 2048 samples.
/// </summary>
internal sealed class SpectrumSource : IDisposable
{
    private const int Shared = 0;
    private const uint Loopback = 0x00020000;
    private const uint Silent = 0x0002;
    private const int RingLength = SpectrumAnalyzer.Size * 2;

    private WasapiAudioCapture.IMMDevice? _device;
    private WasapiAudioCapture.IAudioClient? _client;
    private WasapiAudioCapture.IAudioCaptureClient? _capture;
    private IntPtr _format;
    private int _channels;
    private int _bits;
    private readonly float[] _ring = new float[RingLength];
    private int _write;
    private int _count;
    private float[] _packet = new float[4096];
    private short[] _packet16 = new short[4096];
    private byte[] _packet24 = new byte[12288];

    public int SampleRate { get; private set; }

    /// <summary>The endpoint the capture opened, for the diagnostics bundle.</summary>
    public string EndpointId { get; private set; } = "";

    /// <summary>True when the last <see cref="Read"/> met an error rather than silence.</summary>
    public bool ReadFailed { get; private set; }

    public static SpectrumSource? TryCreate()
    {
        var endpoints = WasapiAudioCapture.RenderEndpoints();
        for (var index = 0; index < endpoints.Count; index++)
        {
            var source = TryOpen(endpoints[index].Device, endpoints[index].Id);
            if (source == null) continue;

            for (var rest = index + 1; rest < endpoints.Count; rest++)
                WasapiAudioCapture.ReleaseCom(endpoints[rest].Device);
            return source;
        }

        return null;
    }

    /// <summary>Opens loopback capture on one endpoint; a successful source owns the device.</summary>
    private static SpectrumSource? TryOpen(WasapiAudioCapture.IMMDevice device, string id)
    {
        var source = new SpectrumSource { _device = device, EndpointId = id };
        try
        {
            var iid = typeof(WasapiAudioCapture.IAudioClient).GUID;
            if (device.Activate(ref iid, 23, IntPtr.Zero, out var instance) != 0 ||
                instance is not WasapiAudioCapture.IAudioClient client)
                throw new InvalidOperationException("No audio client.");

            source._client = client;
            if (client.GetMixFormat(out var format) != 0 || format == IntPtr.Zero)
                throw new InvalidOperationException("No mix format.");

            source._format = format;
            var wave = Marshal.PtrToStructure<WaveFormatEx>(format);
            source._channels = Math.Max(1, (int)wave.Channels);
            source.SampleRate = (int)wave.SamplesPerSec;
            source._bits = wave.BitsPerSample;
            if (source._bits is not (16 or 24 or 32) || source.SampleRate <= 0)
                throw new InvalidOperationException($"Unsupported sample format ({source._bits}-bit).");

            if (client.Initialize(Shared, Loopback, 1_000_000, 0, format, IntPtr.Zero) != 0)
                throw new InvalidOperationException("Loopback initialise failed.");

            var captureIid = typeof(WasapiAudioCapture.IAudioCaptureClient).GUID;
            if (client.GetService(ref captureIid, out var capture) != 0 || capture == null)
                throw new InvalidOperationException("No capture client.");

            source._capture = capture;

            if (client.Start() != 0)
                throw new InvalidOperationException("Loopback start failed.");

            return source;
        }
        catch (Exception ex)
        {
            // Keep the full exception once: the type alone does not say which call failed.
            WasapiAudioCapture.WarnOnce(
                "loopback:" + id + ":" + ex.Message,
                $"Spectrum sync: {id} refused loopback capture ({ex.GetType().Name}: {ex.Message}).",
                ex);
            source.Dispose();
            return null;
        }
    }

    /// <summary>Drains the loopback packets and fills <paramref name="destination"/> with the latest mono samples.</summary>
    public bool Read(float[] destination)
    {
        if (_capture == null) return false;

        ReadFailed = false;
        var appended = false;
        while (true)
        {
            if (_capture.GetNextPacketSize(out var frameCount) != 0)
            {
                // A disconnected endpoint invalidates the client; the HRESULT stays until it is
                // reopened, so the caller needs to know rather than read silence for ever.
                ReadFailed = true;
                break;
            }

            if (frameCount == 0) break;

            if (_capture.GetBuffer(out var data, out var count, out var flags, out _, out _) != 0)
            {
                ReadFailed = true;
                break;
            }

            try
            {
                if ((flags & Silent) != 0 || data == IntPtr.Zero)
                    AppendSilence(count);
                else
                    Append(data, count);
                appended = true;
            }
            finally
            {
                _capture.ReleaseBuffer(count);
            }
        }

        var start = (_write - destination.Length + RingLength) % RingLength;
        for (var i = 0; i < destination.Length; i++)
            destination[i] = _count >= destination.Length ? _ring[(start + i) % RingLength] : 0f;

        return appended;
    }

    private void Append(IntPtr data, uint frameCount)
    {
        var samples = (int)frameCount * _channels;
        if (samples <= 0) return;

        if (_packet.Length < samples) _packet = new float[samples];
        if (_packet16.Length < samples) _packet16 = new short[samples];

        if (_bits == 32) Marshal.Copy(data, _packet, 0, samples);
        else if (_bits == 16)
        {
            Marshal.Copy(data, _packet16, 0, samples);
            for (var i = 0; i < samples; i++) _packet[i] = _packet16[i] / 32768f;
        }
        else
        {
            // 24-bit packed: the same sign-extended conversion pr4u's capture uses.
            var bytes = samples * 3;
            if (_packet24.Length < bytes) _packet24 = new byte[bytes];
            Marshal.Copy(data, _packet24, 0, bytes);
            for (var i = 0; i < samples; i++)
            {
                var o = i * 3;
                var value = (_packet24[o] << 8) | (_packet24[o + 1] << 16) | (_packet24[o + 2] << 24);
                _packet[i] = value / 2147483648f;
            }
        }

        var frames = (int)frameCount;
        for (var frame = 0; frame < frames; frame++)
        {
            var sum = 0f;
            var offset = frame * _channels;
            for (var channel = 0; channel < _channels; channel++)
                sum += _packet[offset + channel];
            AppendSample(sum / _channels);
        }
    }

    private void AppendSilence(uint frameCount)
    {
        for (var i = 0; i < frameCount; i++) AppendSample(0f);
    }

    private void AppendSample(float sample)
    {
        _ring[_write] = sample;
        _write = (_write + 1) % RingLength;
        if (_count < RingLength) _count++;
    }

    public void Dispose()
    {
        try { _client?.Stop(); } catch { }
        Release(_capture);
        Release(_client);
        Release(_device);
        _capture = null;
        _client = null;
        _device = null;

        if (_format != IntPtr.Zero)
        {
            Marshal.FreeCoTaskMem(_format);
            _format = IntPtr.Zero;
        }
    }

    private static void Release(object? instance)
    {
        if (instance != null && Marshal.IsComObject(instance))
        {
            try { Marshal.ReleaseComObject(instance); } catch { }
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct WaveFormatEx
    {
        public ushort FormatTag;
        public ushort Channels;
        public uint SamplesPerSec;
        public uint AvgBytesPerSec;
        public ushort BlockAlign;
        public ushort BitsPerSample;
        public ushort ExtraSize;
    }
}
