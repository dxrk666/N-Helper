using System;
using System.Threading;

namespace NHelper.Helpers;

/// <summary>
/// Thread-safe, lock-free monotonic debouncer based on millisecond timestamps.
/// Immune to wall-clock jumps and safe to call from low-level Win32 hook callbacks.
/// </summary>
internal sealed class KeyEventDebouncer
{
    private readonly long _windowMs;
    private readonly Func<long> _clockMs;
    private long _lastAcceptedMs = long.MinValue;

    public KeyEventDebouncer(long windowMs, Func<long>? clockMs = null)
    {
        if (windowMs < 0)
            throw new ArgumentOutOfRangeException(nameof(windowMs));

        _windowMs = windowMs;
        _clockMs = clockMs ?? (() => Environment.TickCount64);
    }

    public bool TryAcquire()
    {
        while (true)
        {
            long now = _clockMs();
            long last = Volatile.Read(ref _lastAcceptedMs);
            if (last != long.MinValue && unchecked(now - last) < _windowMs)
                return false;

            if (Interlocked.CompareExchange(ref _lastAcceptedMs, now, last) == last)
                return true;
        }
    }
}
