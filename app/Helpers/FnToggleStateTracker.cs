using System;

namespace NHelper.Helpers;

/// <summary>
/// Thread-safe, deterministic toggle state tracker for built-in Fn OSD notifications (Microphone &amp; Touchpad).
/// Suppresses startup reads, device switches/reconnects, redundant unchanged notifications, and rapid bounces.
/// </summary>
internal sealed class FnToggleStateTracker
{
    private readonly object _gate = new();
    private readonly long _debounceMs;
    private readonly Func<long> _clockMs;
    private string? _deviceKey;
    private bool? _currentState;
    private long _lastEmitMs = long.MinValue;

    public FnToggleStateTracker(long debounceMs = 180, Func<long>? clockMs = null)
    {
        if (debounceMs < 0)
            throw new ArgumentOutOfRangeException(nameof(debounceMs));

        _debounceMs = debounceMs;
        _clockMs = clockMs ?? (() => Environment.TickCount64);
    }

    internal string? CurrentDeviceKey
    {
        get { lock (_gate) return _deviceKey; }
    }

    internal bool? CurrentState
    {
        get { lock (_gate) return _currentState; }
    }

    /// <summary>
    /// Resets the tracked device and state baseline without emitting an OSD transition.
    /// Used at startup, on default device switches, on disconnect/reconnect, or when state disappears.
    /// </summary>
    public void ResetBaseline(string? deviceKey, bool? initialState)
    {
        lock (_gate)
        {
            _deviceKey = deviceKey;
            _currentState = initialState;
        }
    }

    /// <summary>
    /// Updates the tracked state (and optionally device key) without emitting or updating the debounce timestamp.
    /// Used when a self-initiated hotkey toggles state or when Fn OSD is disabled.
    /// </summary>
    public void SyncStateSilently(bool state, string? deviceKey = null)
    {
        lock (_gate)
        {
            if (deviceKey is not null)
                _deviceKey = deviceKey;
            _currentState = state;
        }
    }

    /// <summary>
    /// Evaluates a newly observed state for <paramref name="deviceKey"/> and returns <see langword="true"/>
    /// only when a genuine, non-debounced state transition should emit an OSD toast.
    /// Set <paramref name="emitIfUnseeded"/> to <see langword="true"/> only for explicit hardware interrupt
    /// events (such as Acer WMI <c>APGeEvent</c>) that never fire during startup baseline reads.
    /// </summary>
    public bool TryProcessTransition(bool newState, string? deviceKey = null, bool emitIfUnseeded = false)
    {
        lock (_gate)
        {
            bool deviceChanged = !string.Equals(deviceKey, _deviceKey, StringComparison.OrdinalIgnoreCase);
            if (deviceChanged || !_currentState.HasValue)
            {
                _deviceKey = deviceKey;
                _currentState = newState;
                if (!emitIfUnseeded)
                    return false;

                return TryAcquireDebounceLocked();
            }

            if (_currentState.Value == newState)
                return false;

            _currentState = newState;
            return TryAcquireDebounceLocked();
        }
    }

    private bool TryAcquireDebounceLocked()
    {
        long now = _clockMs();
        if (_lastEmitMs != long.MinValue && unchecked(now - _lastEmitMs) < _debounceMs)
            return false;

        _lastEmitMs = now;
        return true;
    }
}
