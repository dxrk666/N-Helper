using System;
using System.Collections.Generic;
using System.Threading;
using NHelper.Diagnostics;
using NHelper.Managers;
using NHelper.Managers.Lighting;

namespace NHelper.Simulation;

/// <summary>
/// Scoped, reversible hardware emulation session.
/// Installs every transport seam and host isolation hook so N-Helper runs its real capability discovery,
/// power mode routing, fan/MUX/battery/keyboard/BootLogo/SMU paths completely in-memory against a
/// <see cref="SimulationProfile"/>, and cleanly restores all static state in reverse order on <see cref="Dispose"/>.
/// </summary>
internal sealed class SimulationSession : IDisposable
{
    private readonly (SimulationSession? Session, SimulatedHardwareBackend? Backend, SimulationProfile? Profile) _previousRuntime;
    private readonly IDisposable _settingsScope;
    private readonly IDisposable _wmiScope;
    private readonly IDisposable _ecHidScope;
    private readonly IDisposable _powerSchemeScope;
    private readonly IDisposable _lightingHidScope;
    private readonly IDisposable _dynamicLightingScope;

    private readonly bool _prevLoggerSuppress;
    private readonly string? _prevLoggerTag;
    private readonly Action<string>? _prevLoggerSink;
    private readonly Func<AcerSmbios>? _prevSmbiosOverride;
    private readonly Func<(string? Manufacturer, string? Model, string? SystemFamily, string? Bios)>? _prevIdentityOverride;
    private readonly Action<int>? _prevWmiKbSleepOverride;
    private readonly Func<bool>? _prevDdsAsleepOverride;
    private readonly Func<string?>? _prevDdsPathOverride;
    private readonly Func<string, bool, bool?>? _prevDdsProbeOverride;
    private readonly bool _prevPawnIoAntiCheatCached;

    private int _disposed;

    public SimulationProfile Profile { get; }
    public SimulatedHardwareBackend Backend { get; }
    public string Tag { get; }

    public SimulationSession(SimulationProfile profile)
    {
        Profile = profile ?? throw new ArgumentNullException(nameof(profile));
        Backend = new SimulatedHardwareBackend(profile);
        Tag = SimulationRuntime.FormatTag(profile.ModelName);

        // 1. Activate ambient SimulationRuntime first so host guards engage immediately.
        _previousRuntime = SimulationRuntime.Enter(this, Backend, Profile);

        // 2. Isolate HKCU\Software\NHelper in-memory with optional seeded settings.
        Dictionary<string, object>? seedCopy = null;
        if (profile.SeedSettings is { Count: > 0 })
            seedCopy = new Dictionary<string, object>(profile.SeedSettings, StringComparer.OrdinalIgnoreCase);
        _settingsScope = SettingsManager.UseInMemoryStore(seedCopy);

        // 3. Tag logs and suppress writes to host %LOCALAPPDATA%\NHelper\logs\nhelper.log.
        _prevLoggerSuppress = Logger.SuppressFileOutput;
        _prevLoggerTag = Logger.SimulationTag;
        _prevLoggerSink = Logger.SimulationLogSink;
        Logger.SuppressFileOutput = true;
        Logger.SimulationTag = Tag;
        Logger.SimulationLogSink = Backend.RecordDiagnosticLog;

        // 4. Reload PawnIO anti-cheat cache from the isolated in-memory settings store.
        _prevPawnIoAntiCheatCached = PawnIo.IsAntiCheatPaused;
        PawnIo.ReloadAntiCheatPausedCache();
        AmdRyzenSmuManager.ResetVerificationCache();
        AmdCpuTelemetry.ResetBaselines();
        CpuPowerCap.ResetCacheForSimulation();

        // 5. Install virtual SMBIOS, identity, WMI, EC HID, Windows Power Plans, LightingHID, DynamicLighting, and DDS.
        var simulatedSmbios = profile.BuildSmbios();
        _prevSmbiosOverride = AcerSmbios.ReadOverrideForSimulation;
        AcerSmbios.ReadOverrideForSimulation = () => simulatedSmbios;

        _prevIdentityOverride = AcerCapabilitiesProvider.IdentityReaderOverrideForSimulation;
        AcerCapabilitiesProvider.IdentityReaderOverrideForSimulation = () =>
            ("Acer", profile.ModelName, profile.SystemFamily, profile.BiosVersion);

        _wmiScope = AcerWmiManager.UseTransportForSimulation(Backend.WmiTransport);
        _ecHidScope = AcerEcHid.UseTransportForSimulation(Backend.EcHidTransport);
        _powerSchemeScope = CpuPowerManager.UsePowerSchemeBackendForSimulation(
            Backend.PowerSchemeBackend,
            activeAcOverlayReader: Backend.PowerSchemeBackend.GetActiveAcOverlayGuidString);

        _prevWmiKbSleepOverride = WmiKeyboard.SleepOverride;
        WmiKeyboard.SleepOverride = static _ => { };
        WmiKeyboard.ResetForSimulation();

        _lightingHidScope = AcerKeyboard.UseSimulationBackend(Backend.LightingHidBackend);
        _dynamicLightingScope = WindowsDynamicLighting.OverrideForTest(false);

        _prevDdsAsleepOverride = NvidiaDds.IsGpuAsleepOverrideForTest;
        _prevDdsPathOverride = NvidiaDds.ResolveNvCplPathOverrideForTest;
        _prevDdsProbeOverride = NvidiaDds.ProbeOverrideForTest;
        NvidiaDds.ResetForTest();
        NvidiaDds.IsGpuAsleepOverrideForTest = () => Backend.IsGpuSleepingD3;
        NvidiaDds.ResolveNvCplPathOverrideForTest = () => profile.HasDiscreteNvidiaGpu ? "SIM_nvcpl.dll" : null;
        NvidiaDds.ProbeOverrideForTest = (_, _) => profile.HasDiscreteNvidiaGpu ? profile.SupportsDds : null;

        // 6. Reset capability & BootLogo caches so real Probe() runs freshly against simulated hardware.
        AcerCapabilitiesProvider.InvalidateCacheForSimulation();
        BootLogo.ResetCacheForSimulation();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        // Restore in reverse order so no host hardware is ever probed during teardown.
        BootLogo.ResetCacheForSimulation();
        AcerCapabilitiesProvider.InvalidateCacheForSimulation();

        NvidiaDds.ProbeOverrideForTest = _prevDdsProbeOverride;
        NvidiaDds.ResolveNvCplPathOverrideForTest = _prevDdsPathOverride;
        NvidiaDds.IsGpuAsleepOverrideForTest = _prevDdsAsleepOverride;
        NvidiaDds.ResetForTest();

        _dynamicLightingScope.Dispose();
        _lightingHidScope.Dispose();
        AcerKeyboard.ResetForSimulation();

        WmiKeyboard.SleepOverride = _prevWmiKbSleepOverride;
        WmiKeyboard.ResetForSimulation();

        _powerSchemeScope.Dispose();
        _ecHidScope.Dispose();
        _wmiScope.Dispose();

        AcerCapabilitiesProvider.IdentityReaderOverrideForSimulation = _prevIdentityOverride;
        AcerSmbios.ReadOverrideForSimulation = _prevSmbiosOverride;

        AmdRyzenSmuManager.ResetVerificationCache();
        AmdCpuTelemetry.ResetBaselines();
        CpuPowerCap.ResetCacheForSimulation();

        Logger.SimulationLogSink = _prevLoggerSink;
        Logger.SimulationTag = _prevLoggerTag;
        Logger.SuppressFileOutput = _prevLoggerSuppress;

        _settingsScope.Dispose();
        PawnIo.SetAntiCheatPausedCache(_prevPawnIoAntiCheatCached);
        PawnIo.ReloadAntiCheatPausedCache();

        SimulationRuntime.Exit(this, _previousRuntime);

        // Final cache clear after leaving simulation so subsequent host/test runs start cleanly.
        AcerCapabilitiesProvider.InvalidateCacheForSimulation();
        BootLogo.ResetCacheForSimulation();
    }
}
