using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security;
using Microsoft.Win32;
using NHelper.Diagnostics;

namespace NHelper.Managers;

public static class SettingsManager
{
    private const string RegPath = AppIdentity.RegPath;
    private static readonly object TestStoreGate = new();
    private static Dictionary<string, object>? _testStore;

    internal static IDisposable UseInMemoryStoreForTest() => UseInMemoryStore(seedValues: null);

    internal static IDisposable UseInMemoryStore(IDictionary<string, object>? seedValues = null)
    {
        Dictionary<string, object>? previous;
        var store = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        if (seedValues != null)
        {
            foreach (var kv in seedValues)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value != null)
                    store[kv.Key] = kv.Value;
            }
        }
        lock (TestStoreGate)
        {
            previous = _testStore;
            _testStore = store;
        }

        return new TestStoreScope(store, previous);
    }

    private sealed class TestStoreScope : IDisposable
    {
        private readonly Dictionary<string, object> _store;
        private readonly Dictionary<string, object>? _previous;
        private bool _disposed;

        public TestStoreScope(Dictionary<string, object> store, Dictionary<string, object>? previous)
        {
            _store = store;
            _previous = previous;
        }

        public void Dispose()
        {
            lock (TestStoreGate)
            {
                if (_disposed) return;
                _disposed = true;
                if (ReferenceEquals(_testStore, _store))
                    _testStore = _previous;
            }
        }
    }

    public static bool TrySave(string key, object value)
    {
        try
        {
            lock (TestStoreGate)
            {
                if (_testStore != null)
                {
                    if (value is null) throw new ArgumentNullException(nameof(value));
                    _testStore[key] = value;
                    return true;
                }
            }

            using RegistryKey regKey = Registry.CurrentUser.CreateSubKey(RegPath);
            regKey.SetValue(key, value);
            return true;
        }
        catch (UnauthorizedAccessException ex) { Logger.Warn($"Settings: access denied saving '{key}'.", ex); }
        catch (SecurityException ex) { Logger.Warn($"Settings: security restriction saving '{key}'.", ex); }
        catch (Exception ex) { Logger.Warn($"Settings: failed to save '{key}'.", ex); }
        return false;
    }

    public static void Save(string key, object value) => TrySave(key, value);

    public static T Get<T>(string key, T defaultValue)
    {
        try
        {
            bool useTestStore = false;
            object? testVal = null;
            lock (TestStoreGate)
            {
                if (_testStore != null)
                {
                    useTestStore = true;
                    _testStore.TryGetValue(key, out testVal);
                }
            }

            if (useTestStore)
                return ConvertFromRegistryValue(testVal, defaultValue);

            using RegistryKey? regKey = Registry.CurrentUser.OpenSubKey(RegPath);
            object? val = regKey?.GetValue(key);
            return ConvertFromRegistryValue(val, defaultValue);
        }
        catch (UnauthorizedAccessException) { }
        catch (SecurityException) { }
        catch (Exception ex) { Logger.Warn($"Settings: failed to read '{key}'.", ex); }

        return defaultValue;
    }

    internal static T ConvertFromRegistryValue<T>(object? val, T defaultValue) =>
        val is null ? defaultValue : (T)Convert.ChangeType(val, typeof(T), CultureInfo.InvariantCulture)!;

    public static string[] GetValueNames()
    {
        try
        {
            lock (TestStoreGate)
            {
                if (_testStore != null)
                    return _testStore.Keys.ToArray();
            }

            using RegistryKey? regKey = Registry.CurrentUser.OpenSubKey(RegPath);
            return regKey?.GetValueNames() ?? Array.Empty<string>();
        }
        catch (Exception ex)
        {
            Logger.Warn("Settings: failed to enumerate values.", ex);
            return Array.Empty<string>();
        }
    }

    /// <summary>
    /// Returns only N-Helper' own registry values for the diagnostics export. This deliberately
    /// does not expose the rest of HKCU.
    /// </summary>
    public static Dictionary<string, object?> GetAllValues()
    {
        var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        try
        {
            lock (TestStoreGate)
            {
                if (_testStore != null)
                {
                    foreach (var kv in _testStore.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
                    {
                        if (kv.Value != null) values[kv.Key] = kv.Value;
                    }
                    return values;
                }
            }

            using RegistryKey? regKey = Registry.CurrentUser.OpenSubKey(RegPath);
            if (regKey == null) return values;

            foreach (var name in regKey.GetValueNames().OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
            {
                var value = regKey.GetValue(name);
                if (value != null) values[name] = value;
            }
        }
        catch (Exception ex)
        {
            Logger.Warn("Settings: failed to read values for diagnostics.", ex);
        }

        return values;
    }

    public static void Delete(string key)
    {
        try
        {
            lock (TestStoreGate)
            {
                if (_testStore != null)
                {
                    _testStore.Remove(key);
                    return;
                }
            }

            using RegistryKey? regKey = Registry.CurrentUser.OpenSubKey(RegPath, writable: true);
            regKey?.DeleteValue(key, throwOnMissingValue: false);
        }
        catch (Exception ex)
        {
            Logger.Warn($"Settings: failed to delete '{key}'.", ex);
        }
    }
}
