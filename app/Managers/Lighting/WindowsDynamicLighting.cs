using System;
using System.Threading;
using Microsoft.Win32;
using NHelper.Diagnostics;

namespace NHelper.Managers.Lighting;

/// <summary>
/// Checks whether Windows 11 Dynamic Lighting (Ambient Lighting) is enabled for the current user.
/// When active, automatic RGB preset restores on startup/resume should be skipped so N-Helper
/// does not fight Windows LampArray, while explicit manual user actions and OPMODE flashes still pass.
/// </summary>
internal static class WindowsDynamicLighting
{
    internal const string LightingRegPath = @"Software\Microsoft\Lighting";
    internal const string AmbientLightingEnabledValue = "AmbientLightingEnabled";

    private static readonly object OverrideGate = new();
    private static Func<bool>? _isEnabledOverride;

    public static bool IsEnabled()
    {
        Func<bool>? testOverride;
        lock (OverrideGate)
        {
            testOverride = _isEnabledOverride;
        }

        if (testOverride != null)
            return testOverride();

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(LightingRegPath, writable: false);
            var raw = key?.GetValue(AmbientLightingEnabledValue);
            return raw switch
            {
                int i => i == 1,
                long l => l == 1,
                uint u => u == 1,
                string s when int.TryParse(s, out var parsed) => parsed == 1,
                _ => false
            };
        }
        catch (Exception ex)
        {
            Logger.Warn("Lighting: could not read Windows 11 Dynamic Lighting state.", ex);
            return false;
        }
    }

    internal static IDisposable OverrideForTest(bool enabled) =>
        OverrideForTest(() => enabled);

    internal static IDisposable OverrideForTest(Func<bool> provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        Func<bool>? previous;
        lock (OverrideGate)
        {
            previous = _isEnabledOverride;
            _isEnabledOverride = provider;
        }

        return new OverrideScope(provider, previous);
    }

    private sealed class OverrideScope : IDisposable
    {
        private readonly Func<bool> _installed;
        private readonly Func<bool>? _previous;
        private int _disposed;

        public OverrideScope(Func<bool> installed, Func<bool>? previous)
        {
            _installed = installed;
            _previous = previous;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            lock (OverrideGate)
            {
                if (ReferenceEquals(_isEnabledOverride, _installed))
                    _isEnabledOverride = _previous;
            }
        }
    }
}
