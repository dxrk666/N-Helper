using System;

namespace NHelper.Simulation;

/// <summary>
/// Process-wide ambient simulation state. Always <see langword="null"/> / inactive in normal production runs
/// so zero behavior changes when simulation is not engaged.
/// </summary>
internal static class SimulationRuntime
{
    private static readonly object Gate = new();
    private static volatile SimulationSession? _activeSession;
    private static volatile SimulatedHardwareBackend? _activeBackend;
    private static volatile SimulationProfile? _activeProfile;

    public static SimulationSession? ActiveSession => _activeSession;
    public static SimulatedHardwareBackend? ActiveBackend => _activeBackend;
    public static SimulationProfile? ActiveProfile => _activeProfile;
    public static bool IsActive => _activeBackend != null;

    public static string FormatTag(string? modelName)
    {
        var label = string.IsNullOrWhiteSpace(modelName) ? "Virtual Laptop" : modelName.Trim();
        return $"[SIMULATION: {label}]";
    }

    internal static (SimulationSession? Session, SimulatedHardwareBackend? Backend, SimulationProfile? Profile) Enter(
        SimulationSession session,
        SimulatedHardwareBackend backend,
        SimulationProfile profile)
    {
        lock (Gate)
        {
            var prev = (_activeSession, _activeBackend, _activeProfile);
            _activeSession = session;
            _activeBackend = backend;
            _activeProfile = profile;
            return prev;
        }
    }

    internal static void Exit(
        SimulationSession expected,
        (SimulationSession? Session, SimulatedHardwareBackend? Backend, SimulationProfile? Profile) previous)
    {
        lock (Gate)
        {
            if (!ReferenceEquals(_activeSession, expected))
                return;

            _activeSession = previous.Session;
            _activeBackend = previous.Backend;
            _activeProfile = previous.Profile;
        }
    }
}
