using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using NHelper.Diagnostics;

namespace NHelper.Managers;

/// <summary>
/// Fixed 28-byte header of Win32 <c>AUDIO_VOLUME_NOTIFICATION_DATA</c> delivered to
/// <see cref="IAudioEndpointVolumeCallback.OnNotify"/>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct AudioVolumeNotificationData
{
    public Guid EventContext;
    public int Muted;
    public float MasterVolume;
    public uint Channels;
}

/// <summary>
/// Push notifications for the input devices: a level or mute change on any active capture endpoint,
/// and a device added, removed or switched as the default. Core Audio raises these on its own
/// threads, so the handlers do nothing but raise <see cref="Changed"/> - the tray decides what to
/// write and from which thread.
///
/// This is what the level guard listens to instead of polling: a pinned level is put back as soon as
/// another program writes it, and a slow timer in the tray remains only as the fallback for a missed
/// notification (a device arriving while the machine was asleep, for example).
/// </summary>
internal sealed class MicrophoneWatcher : IDisposable
{
    private readonly object _gate = new();
    private readonly IMMDeviceEnumerator _enumerator;
    private readonly CallbackHub _hub;
    private readonly List<Subscription> _subscriptions = [];
    private volatile string? _defaultCaptureDeviceId;
    private int _syncGeneration;
    private int _pendingTopology;
    private int _pendingVolume;
    private volatile bool _disposed;

    public MicrophoneWatcher()
    {
        _enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorClass();
        _hub = new CallbackHub(this);

        var hr = _enumerator.RegisterEndpointNotificationCallback(_hub);
        if (hr != 0)
        {
            Marshal.ReleaseComObject(_enumerator);
            throw new InvalidOperationException($"Device notifications refused (0x{hr:X8}).");
        }
    }

    /// <summary>The registry changed or a device came/went; false when notifications are unavailable.</summary>
    public event Action? Changed;

    /// <summary>
    /// Raised when the tracked default capture device reports a volume/mute notification.
    /// Parameters: <c>(deviceId, muted, isSelfContext)</c>.
    /// </summary>
    public event Action<string, bool, bool>? MuteNotification;

    /// <summary>
    /// Raised on initial <see cref="Sync"/> and whenever the default capture device switches,
    /// disconnects, or reconnects so callers can reset baseline without firing a false OSD.
    /// Parameters: <c>(defaultDeviceId, currentMuted)</c>.
    /// </summary>
    public event Action<string?, bool?>? DefaultDeviceBaselineChanged;

    /// <summary>Currently tracked default capture endpoint ID, or null if none is active.</summary>
    internal string? DefaultCaptureDeviceId => _defaultCaptureDeviceId;

    /// <summary>True when at least one endpoint is reporting volume changes.</summary>
    public bool HasVolumeSubscriptions
    {
        get { lock (_gate) return _subscriptions.Count > 0; }
    }

    /// <summary>
    /// Rebuilds the per-endpoint volume subscriptions from the devices that exist now. A device that
    /// comes back gets a fresh interface rather than reusing one that belonged to the old instance.
    /// </summary>
    public void Sync()
    {
        lock (_gate)
        {
            if (_disposed) return;

            Interlocked.Increment(ref _syncGeneration);
            UnsubscribeAll();

            (string Id, bool Muted)? defaultState = null;
            try
            {
                defaultState = MicrophoneManager.ReadDefaultCaptureState();
            }
            catch (Exception ex)
            {
                Logger.Warn("Microphone: could not read default capture device during sync.", ex);
            }

            _defaultCaptureDeviceId = defaultState?.Id;
            RaiseDefaultDeviceBaselineChanged(defaultState?.Id, defaultState?.Muted);

            List<MicrophoneManager.State> devices;
            try
            {
                devices = MicrophoneManager.Enumerate();
            }
            catch (Exception ex)
            {
                Logger.Warn("Microphone: could not enumerate capture devices during sync.", ex);
                return;
            }

            foreach (var device in devices)
            {
                if (string.IsNullOrWhiteSpace(device.Id)) continue;

                var volume = MicrophoneManager.OpenVolume(device.Id);
                if (volume is null) continue;

                var client = new VolumeClient(this, device.Id);
                int hr = volume.RegisterControlChangeNotify(client);
                if (hr == 0)
                {
                    _subscriptions.Add(new Subscription(volume, client));
                    continue;
                }

                Logger.Warn($"Microphone: RegisterControlChangeNotify failed for '{device.Id}' (0x{hr:X8}).");
                Marshal.ReleaseComObject(volume);
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            Interlocked.Increment(ref _syncGeneration);
            _defaultCaptureDeviceId = null;
            UnsubscribeAll();

            try { _enumerator.UnregisterEndpointNotificationCallback(_hub); }
            catch (Exception ex) { Logger.Warn("Microphone: could not stop the device notifications.", ex); }

            Marshal.ReleaseComObject(_enumerator);
        }
    }

    private void UnsubscribeAll()
    {
        foreach (var subscription in _subscriptions)
        {
            try { subscription.Volume.UnregisterControlChangeNotify(subscription.Client); }
            catch (Exception) { /* the endpoint went away; nothing to unregister */ }

            Marshal.ReleaseComObject(subscription.Volume);
        }

        _subscriptions.Clear();
    }

    /// <summary>
    /// Called on a Core Audio thread when an endpoint's volume or mute changes. Coalesced without
    /// rebuilding COM subscriptions so adjusting a slider never tears down active listeners.
    /// </summary>
    private void OnVolumeEvent()
    {
        if (_disposed) return;
        if (System.Threading.Interlocked.Exchange(ref _pendingVolume, 1) != 0) return;

        _ = Task.Run(async () =>
        {
            await Task.Delay(50).ConfigureAwait(false);
            // Release coalescing flag before invoking listeners so events arriving mid-sync are not dropped.
            System.Threading.Volatile.Write(ref _pendingVolume, 0);

            try
            {
                if (!_disposed)
                    Changed?.Invoke();
            }
            catch (Exception ex)
            {
                Logger.Warn("Microphone: a volume notification could not be handled.", ex);
            }
        });
    }

    /// <summary>
    /// Called on a Core Audio thread when a capture device arrives, leaves, or changes default.
    /// Rebuilds the per-endpoint volume subscriptions and signals the tray to reconcile levels.
    /// </summary>
    private void OnTopologyEvent()
    {
        if (_disposed) return;
        if (System.Threading.Interlocked.Exchange(ref _pendingTopology, 1) != 0) return;

        _ = Task.Run(async () =>
        {
            // Let a device finish arriving before the enumerator is asked about it.
            await Task.Delay(150).ConfigureAwait(false);
            // Release coalescing flag before Sync() so concurrent topology changes schedule a follow-up pass.
            System.Threading.Volatile.Write(ref _pendingTopology, 0);

            try
            {
                if (_disposed) return;
                Sync();
                if (!_disposed)
                    Changed?.Invoke();
            }
            catch (Exception ex)
            {
                Logger.Warn("Microphone: a device notification could not be handled.", ex);
            }
        });
    }

    private void OnVolumeNotify(string deviceId, IntPtr notifyData)
    {
        if (_disposed || notifyData == IntPtr.Zero) return;

        var trackedDefault = _defaultCaptureDeviceId;
        if (string.IsNullOrWhiteSpace(trackedDefault) ||
            !string.Equals(deviceId, trackedDefault, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        AudioVolumeNotificationData data;
        try
        {
            data = Marshal.PtrToStructure<AudioVolumeNotificationData>(notifyData);
        }
        catch (Exception ex)
        {
            Logger.Warn("Microphone: could not decode AudioVolumeNotificationData.", ex);
            return;
        }

        bool muted = data.Muted != 0;
        bool isSelfContext = data.EventContext == MicrophoneManager.InternalMuteEventContext;
        int generation = Volatile.Read(ref _syncGeneration);

        ThreadPool.QueueUserWorkItem(_ =>
        {
            if (_disposed || Volatile.Read(ref _syncGeneration) != generation)
                return;

            try
            {
                MuteNotification?.Invoke(deviceId, muted, isSelfContext);
            }
            catch (Exception ex)
            {
                Logger.Warn("Microphone: a mute notification could not be handled.", ex);
            }
        });
    }

    private void OnDefaultDeviceChanged(int flow, int role, string? defaultDeviceId)
    {
        if (_disposed) return;

        if (flow == MicrophoneManager.DataFlowCapture &&
            (role == MicrophoneManager.RoleConsole ||
             role == MicrophoneManager.RoleMultimedia ||
             role == MicrophoneManager.RoleCommunications))
        {
            var previousId = _defaultCaptureDeviceId;
            if (role == MicrophoneManager.RoleConsole ||
                role == MicrophoneManager.RoleMultimedia ||
                previousId is null)
            {
                var normalizedId = string.IsNullOrWhiteSpace(defaultDeviceId) ? null : defaultDeviceId;
                if (!string.Equals(normalizedId, previousId, StringComparison.OrdinalIgnoreCase))
                {
                    _defaultCaptureDeviceId = normalizedId;
                    int generation = Interlocked.Increment(ref _syncGeneration);
                    QueueBaselineReset(normalizedId, null, generation);
                }
            }

            OnTopologyEvent();
        }
    }

    private void OnDeviceUnavailableIfDefault(string? deviceId)
    {
        if (_disposed || string.IsNullOrWhiteSpace(deviceId)) return;

        var trackedDefault = _defaultCaptureDeviceId;
        if (!string.IsNullOrWhiteSpace(trackedDefault) &&
            string.Equals(deviceId, trackedDefault, StringComparison.OrdinalIgnoreCase))
        {
            int generation = Interlocked.Increment(ref _syncGeneration);
            _defaultCaptureDeviceId = null;
            QueueBaselineReset(null, null, generation);
        }
    }

    private void QueueBaselineReset(string? deviceId, bool? muted, int generation)
    {
        ThreadPool.QueueUserWorkItem(_ =>
        {
            if (_disposed || Volatile.Read(ref _syncGeneration) != generation)
                return;

            RaiseDefaultDeviceBaselineChanged(deviceId, muted);
        });
    }

    private void RaiseDefaultDeviceBaselineChanged(string? deviceId, bool? muted)
    {
        if (_disposed) return;

        try
        {
            DefaultDeviceBaselineChanged?.Invoke(deviceId, muted);
        }
        catch (Exception ex)
        {
            Logger.Warn("Microphone: a default device baseline update could not be handled.", ex);
        }
    }

    private sealed record Subscription(IAudioEndpointVolume Volume, VolumeClient Client);

    [ComVisible(true)]
    private sealed class VolumeClient(MicrophoneWatcher owner, string deviceId) : IAudioEndpointVolumeCallback
    {
        private readonly string _deviceId = deviceId;

        public int OnNotify(IntPtr notifyData)
        {
            owner.OnVolumeEvent();
            owner.OnVolumeNotify(_deviceId, notifyData);
            return 0;
        }
    }

    [ComVisible(true)]
    private sealed class CallbackHub(MicrophoneWatcher owner) : IMMNotificationClient
    {
        public int OnDeviceStateChanged(string deviceId, int newState)
        {
            if (newState != MicrophoneManager.StateActive)
                owner.OnDeviceUnavailableIfDefault(deviceId);
            owner.OnTopologyEvent();
            return 0;
        }

        public int OnDeviceAdded(string deviceId)
        {
            owner.OnTopologyEvent();
            return 0;
        }

        public int OnDeviceRemoved(string deviceId)
        {
            owner.OnDeviceUnavailableIfDefault(deviceId);
            owner.OnTopologyEvent();
            return 0;
        }

        public int OnDefaultDeviceChanged(int flow, int role, string? defaultDeviceId)
        {
            owner.OnDefaultDeviceChanged(flow, role, defaultDeviceId);
            return 0;
        }

        public int OnPropertyValueChanged(string deviceId, PropertyKey key)
        {
            // Fires for every property write on every endpoint; the volume callback covers the level.
            return 0;
        }
    }
}
