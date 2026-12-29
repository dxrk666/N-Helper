using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using NHelper.Diagnostics;
using NHelper.Enums;
using NHelper.Helpers;
using NHelper.Localization;
using NHelper.Managers;
using NHelper.Managers.Acer;
using NHelper.Managers.Lighting;
using NHelper.Simulation;
using NHelper.Ui;

namespace NHelper.Engine;

/// <summary>
/// Unified single-process engine coordinating Acer WMI/EC HID, AMD Ryzen SMU &amp; Intel MSR/MCHBAR
/// via PawnIO, NVIDIA dGPU (with strict D3 sleep respect), Display/MUX/Advanced Optimus,
/// 4-Zone RGB &amp; Single-Color Keyboard, CoolBoost, DTS TrueHarmony, Hotkeys, Nitro Key,
/// Per-App Profiles, Scenes, Auto Anti-Cheat, and CrashGuard across Acer Nitro &amp; Predator laptops.
/// Lock ordering invariant: always acquire _appProfileGate BEFORE _powerGate.
/// </summary>
public sealed class NHelperEngine : IAppProfileHost, ITelemetryHost, IInputEventsHost, IDisposable
{
    public const string NitroKeyActionKey = "NitroKeyAction"; // "open" | "cycle" | "off"
    public const string OsdToastsEnabledKey = "OsdToastsEnabled";
    public const string FnOsdEnabledKey = "FnOsdEnabled";
    public const string FanModeKey = "FanProfileMode";
    public const string WhisperModeKey = "GpuWhisperMode";
    public const string BatteryLimit80Key = "BatteryLimit80";
    public const string KeyboardBrightnessKey = "KeyboardBrightnessPct";
    public const string KeyboardAutoOffKey = "KeyboardAutoOff";
    public const string KeyboardTimeoutRefusedKey = "KbTimeoutRefused";
    public const string RgbEffectKey = "KeyboardRgbEffect";
    public const string RgbColorKey = "KeyboardRgbColor";
    public const string RgbBrightnessKey = "KeyboardRgbBrightness";
    public const string RgbPerZoneKey = "KeyboardRgbPerZone";
    public static string RgbZoneKey(int zone) => $"KeyboardRgbZone{Math.Clamp(zone, 1, AcerKeyboard.DefaultZoneCount)}";
    public const string CoolBoostKey = "CoolBoostEnabled";
    public const string AntiThrottleEnabledKey = "AntiThrottleEnabled";
    public const string AntiThrottleTempKey = "AntiThrottleTempC";
    public const string FanRampPresetKey = "FanRampPreset";
    public const string KeepAwakeKey = "KeepAwakeEnabled";
    internal const int PowerModeFanSettleMs = AcerFanTelemetryService.PowerModeFanSettleMs;
    internal const int PowerModeSmuSettleMs = 800;
    internal const int PowerModeSmuPollingSuppressMs = 1500;
    internal const int AntiThrottleModeSwitchGraceMs = 8000;
    internal const int MaxAutoFanReassertRetries = 5;
    internal const int DefaultDynamicPowerLimitCoalesceMs = 80;
    internal const int DefaultBacklightSyncCoalesceMs = 120;
    internal const long BacklightHotkeyDoubleStepGuardMs = 150;
    internal const long WindowsPowerPlanSelfTriggerGuardMs = 600;

    public const int HotkeyIdDashboard = 1;
    public const int HotkeyIdOverlay = 2;
    public const int HotkeyIdMuteMic = 3;
    public const int HotkeyIdWinLock = 4;
    public const int HotkeyIdCycleMode = 5;
    public const int HotkeyIdNvidiaApp = 6;

    private readonly bool _previewMode;
    private readonly PreviewHardwareProfile _previewProfile;
    private readonly SemaphoreSlim _powerGate = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private readonly CancellationToken _stopToken;
    private readonly AntiThrottleController _antiThrottle;
    private readonly FanRampState _cpuRamp = new();
    private readonly FanRampState _gpuRamp = new();
    private readonly object _curveCacheGate = new();
    private readonly object _lightingReapplyGate = new();
    private readonly object _smuReapplyGate = new();
    private readonly object _fanLogGate = new();
    private readonly object _calibrationTelemetryGate = new();
    private readonly object _winLockGate = new();
    private readonly object _winLockIoGate = new();
    private readonly Dictionary<PowerProfile, List<FanPoint>> _cpuCurveCache = new();
    private readonly Dictionary<PowerProfile, List<FanPoint>> _gpuCurveCache = new();
    private string _fanRampPreset = FanRamp.Balanced;
    private DateTime _lastCurveApplyUtc = DateTime.MinValue;
    private volatile bool _antiThrottleEnabled;
    private volatile bool _antiThrottleOverridingAuto;
    private volatile bool _pendingAutoFanReassert;
    private (int CpuPct, int GpuPct)? _lastAppliedAntiThrottleSpeeds;
    private bool _softwareWinKeyLocked;
    private bool _hardwareWinKeyLocked;
    private bool? _hardwareWinLockSupported;
    private string _pendingTogglePopupSource = "toggle";
    private int _hardwareWinLockSyncRunning;
    private volatile string? _pendingHardwareWinLockSyncSource;
    private int _popupUiSyncRunning;
    private int _autoFanReassertFailures;
    private int _customMissingCpuTicks;
    private bool _customSensorFaultAutoOverride;
    private bool _hasSavedPowerProfile;
    private bool _hasSavedCoolBoost;
    private bool _hasSavedBatteryLimit80;
    private bool _hasSavedKeyboardAutoOff;
    private int _resumeResetPending;
    private int _dynamicPowerLimitRunning;
    private volatile string? _pendingDynamicPowerLimitSource;
    private int _backlightSyncRunning;
    private volatile string? _pendingBacklightSyncSource;
    private int _externalPowerSchemeSyncRunning;
    private volatile string? _pendingExternalPowerSchemeSource;
    private int _powerSourceTransitionDepth;
    private (AppFanMode EffectiveMode, bool AntiThrottleActive, bool FansLocked)? _lastLoggedFanState;
    private bool _fanWriteFailureLogged;
    private CancellationTokenSource? _lightingReapplyCts;
    private long _lightingReapplyGeneration;
    private CancellationTokenSource? _smuReapplyCts;
    private Task _pendingSmuApplyTask = Task.CompletedTask;
    private long _smuApplyGeneration;
    private long _calibrationStateVersion;
    private long _lastEcModeSwitchTickMs = long.MinValue;
    private long _lastFanAutoGraceTickMs = long.MinValue;
    private long _lastBacklightHotkeyTickMs = long.MinValue;
    private volatile bool _startupPowerApplyCompleted;
    private PowerProfile? _lastBlinkedMode;

    private readonly TelemetryPoller _telemetryPoller;
    private Task _startupPipelineTask = Task.CompletedTask;
    private int _disposed;
    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    private readonly InputEventsCoordinator _inputEvents;
    private readonly AppProfileCoordinator _appProfiles;
    private readonly AntiCheatCoordinator _antiCheat;
    private NvidiaGpuManager? _gpuManager;

    public NHelperEngine(
        bool previewMode = false,
        PreviewHardwareProfile previewProfile = PreviewHardwareProfile.AmdNitroOrange,
        bool previewAcerServices = false)
        : this(previewMode, previewProfile, previewAcerServices ? PreviewAcerServicesMode.Running : PreviewAcerServicesMode.None)
    {
    }

    public NHelperEngine(
        bool previewMode,
        PreviewHardwareProfile previewProfile,
        PreviewAcerServicesMode previewAcerServicesMode)
    {
        _stopToken = _cts.Token;
        _antiThrottle = new AntiThrottleController(CurrentMonotonicMs);
        _previewMode = previewMode;
        _previewProfile = previewProfile;
        _inputEvents = new InputEventsCoordinator(this, _stopToken);
        _appProfiles = new AppProfileCoordinator(this, _stopToken);
        _antiCheat = new AntiCheatCoordinator(_stopToken, () => StateChanged?.Invoke());
        _telemetryPoller = new TelemetryPoller(this, _stopToken);
        AppEvents.SettingsImported += OnSettingsImported;

        if (previewMode)
        {
            ApplyPreviewState(PreviewStateFactory.Create(previewProfile, previewAcerServicesMode));
        }
        else
        {
            IsSimulationMode = SimulationRuntime.IsActive;
            ModelName = SafeGetModelName();
            SimulationTag = IsSimulationMode ? SimulationRuntime.FormatTag(ModelName) : null;
            SupportedRefreshRates = LoadSupportedRefreshRates();
            var hw = SystemInfoManager.GetHardwareNames();
            CpuName = hw.CpuShort;
            GpuName = hw.DiscreteGpuShort ?? "GPU";
            IgpuName = hw.IntegratedGpuShort ?? "iGPU";
            HasNvidiaGpu = hw.HasNvidiaGpu;
            IsAmdCpu = PawnIo.HasAmdCpu;
            IsIntelCpu = PawnIo.HasIntelCpu;
            IsPredator = AcerCapabilitiesProvider.Current.IsPredator;
            KeyboardBrightnessSteps = AcerWmiManager.LoadKeyboardBrightnessLevels();
            IsRgbKeyboard = KeyboardLighting.IsAvailable();
            IsWmiRgbKeyboard = IsRgbKeyboard && !AcerKeyboard.IsAvailable() && WmiKeyboard.IsAvailable();
            RgbEffectsWritable = KeyboardLighting.EffectsWritable;
            RgbZoneCount = IsRgbKeyboard ? Math.Max(1, KeyboardLighting.ZoneCount) : 1;
            RefreshCoolBoostSupported();
        }
    }

    private NHelperEngine(bool hasNvidiaGpu)
    {
        _stopToken = _cts.Token;
        _antiThrottle = new AntiThrottleController(CurrentMonotonicMs);
        _previewMode = true;
        _previewProfile = PreviewHardwareProfile.AmdNitroOrange;
        _inputEvents = new InputEventsCoordinator(this, _stopToken);
        _appProfiles = new AppProfileCoordinator(this, _stopToken);
        _antiCheat = new AntiCheatCoordinator(_stopToken, () => StateChanged?.Invoke());
        _telemetryPoller = new TelemetryPoller(this, _stopToken);
        AppEvents.SettingsImported += OnSettingsImported;
        HasNvidiaGpu = hasNvidiaGpu;
        SkipHostSideEffectsForTest = true;
    }

    internal static NHelperEngine CreateUninitializedForTest(bool hasNvidiaGpu = true) =>
        new(hasNvidiaGpu);

    public bool IsPreviewMode => _previewMode;
    public bool IsSimulationMode { get; }
    public string? SimulationTag { get; }
    public IReadOnlyList<AcerServiceManager.AcerServiceInfo> PreviewAcerServices { get; private set; } = Array.Empty<AcerServiceManager.AcerServiceInfo>();
    public string ModelName { get; private set; } = "Acer Nitro";
    public string CpuName { get; private set; } = "CPU";
    public string GpuName { get; private set; } = "GPU";
    public string IgpuName { get; private set; } = "iGPU";
    public bool HasNvidiaGpu { get; private set; } = true;
    public bool IsAdvancedOptimus { get; private set; }
    public bool IsAmdCpu { get; private set; }
    public bool IsIntelCpu { get; private set; }
    public bool IsPredator { get; private set; }
    public IReadOnlyList<int> SupportedRefreshRates { get; private set; } = new[] { 60, 165 };
    public IReadOnlyList<int> KeyboardBrightnessSteps { get; private set; } = new[] { 0, 25, 50, 75, 100 };
    public bool IsRgbKeyboard { get; private set; }
    public bool IsWmiRgbKeyboard { get; private set; }
    public bool RgbEffectsWritable { get; private set; }
    public int RgbZoneCount { get; private set; } = AcerKeyboard.DefaultZoneCount;
    public bool RgbPerZoneMode { get; private set; }
    public KeyboardEffect CurrentRgbEffect { get; private set; } = KeyboardEffect.Static;
    public Color CurrentRgbColor { get; private set; } = NTheme.NitroOrangeAccent;
    public Color[] CurrentRgbZoneColors { get; private set; } = CreateUniformZoneColors(NTheme.NitroOrangeAccent);
    public int RgbBrightness { get; private set; } = 100;
    public bool CoolBoostSupported { get; private set; }
    public bool CoolBoostEnabled { get; private set; }
    public bool CalibrationSupported { get; private set; }

    public IReadOnlyList<PowerProfile> GetAllowedModes(bool isAc) =>
        _previewMode
            ? PreviewStateFactory.GetAllowedModes(_previewProfile, isAc)
            : AcerWmiManager.AllowedProfileChoices(isAc);

    public PowerProfile CurrentProfile { get; private set; } = PowerProfile.Balanced;
    public AppFanMode CurrentFanMode { get; private set; } = AppFanMode.Auto;
    public bool IsFanModeLocked => AcerWmiManager.FansLockedForMode(CurrentProfile);
    public AppFanMode EffectiveFanMode => ResolveEffectiveFanMode(CurrentProfile, CurrentFanMode);
    public bool IsAcPower { get; private set; } = true;
    public bool GpuMuxSupported { get; private set; }
    public GpuMuxMode CurrentMuxMode { get; private set; } = GpuMuxMode.Hybrid;
    public bool WhisperModeEnabled { get; private set; }
    public RefreshMode CurrentRefreshMode { get; private set; } = RefreshMode.Auto;
    public int CurrentRefreshHz { get; private set; } = 165;
    public bool LcdOverdriveSupported { get; private set; }
    public bool LcdOverdriveEnabled { get; private set; }
    public int KeyboardBrightness { get; private set; } = 50;
    public bool KeyboardAutoOff { get; private set; } = true;
    public bool KeyboardAutoOffSupported { get; private set; } = true;
    public bool KeyboardAutoOffRefused { get; private set; }
    public bool IsKeyboardAutoOffAvailable => KeyboardAutoOffSupported && !KeyboardAutoOffRefused;
    public string CurrentDtsPreset { get; private set; } = "APO4-Automatic";
    public bool DtsAvailable { get; private set; }
    public bool BatteryLimit80Supported { get; private set; }
    public bool BatteryLimit80Enabled { get; private set; }
    public SystemInfoManager.BatteryHealthInfo? BatteryHealth { get; private set; }
    public bool UsbChargingSupported { get; private set; }
    public bool UsbChargingEnabled { get; private set; }
    public int UsbChargingFloor { get; private set; } = 20;
    public bool KeepAwakeEnabled { get; private set; }
    public bool WinKeyLocked { get; private set; }
    internal bool HardwareWinKeyLocked
    {
        get { lock (_winLockGate) return _hardwareWinKeyLocked; }
    }
    internal bool SoftwareWinKeyLocked
    {
        get { lock (_winLockGate) return _softwareWinKeyLocked; }
    }
    internal bool? HardwareWinLockSupportedForTest
    {
        get { lock (_winLockGate) return _hardwareWinLockSupported; }
    }
    public bool OverlayEnabled { get; private set; }
    public bool OsdToastsEnabled { get; private set; } = true;
    public bool FnOsdEnabled { get; private set; } = true;
    public bool AntiThrottleEnabled
    {
        get => _antiThrottleEnabled;
        private set => _antiThrottleEnabled = value;
    }
    public int AntiThrottleThresholdC { get; private set; } = AntiThrottleController.CpuLimitForCurrentHardware;
    public string FanRampPreset
    {
        get { lock (_curveCacheGate) return _fanRampPreset; }
    }
    public string? ActiveSceneId { get; private set; }
    public TuningDomains RecoveredCrashDomains { get; private set; } = TuningDomains.None;

    internal bool IsAntiThrottleOverridingAuto => _antiThrottleOverridingAuto;
    internal bool IsPendingAutoFanReassert => _pendingAutoFanReassert;
    internal bool IsCustomSensorFaultAutoOverride => _customSensorFaultAutoOverride;
    internal int CustomMissingCpuTicksForTest => _customMissingCpuTicks;
    internal void SetAntiThrottleOverrideForTest(bool active) => _antiThrottleOverridingAuto = active;
    internal Func<PowerProfile, Task>? SetPowerModeOverrideForTest { get; set; }
    internal Func<FanProfile, Task<bool>>? SetFansOverrideForTest { get; set; }
    internal Func<FanProfile, int, CancellationToken, Task<bool>>? SetFansWithSettleOverrideForTest { get; set; }
    internal Func<int, int, Task<bool>>? SetCustomFansOverrideForTest { get; set; }
    internal Func<int, int, int, CancellationToken, Task<bool>>? SetCustomFansWithSettleOverrideForTest { get; set; }
    internal Func<PowerProfile?>? GetEcPowerModeOverrideForTest { get; set; }
    internal Func<PowerProfile?>? GetWindowsPowerPlanModeOverrideForTest { get; set; }
    internal Func<bool>? IsLegacyWriteOnlyRgbOverrideForTest { get; set; }
    internal Func<int?>? GetWmiRgbBrightnessOverrideForTest { get; set; }
    internal Func<int, KeyboardEffect, IReadOnlyList<KeyboardColor>, KeyboardColor, bool>? SetWmiRgbBrightnessOverrideForTest { get; set; }
    internal Func<bool?>? GetHardwareWinLockOverrideForTest { get; set; }
    internal Func<bool, bool>? SetHardwareWinLockOverrideForTest { get; set; }
    internal Task? PendingHardwareWinLockSyncTaskForTest { get; private set; }
    internal Task? PendingPopupUiSyncTaskForTest { get; private set; }
    internal int ExternalPowerSchemeSyncCoalesceMsForTest { get; set; } = DefaultDynamicPowerLimitCoalesceMs;
    internal Func<bool?>? GetCoolBoostOverrideForTest { get; set; }
    internal Func<bool, bool>? SetCoolBoostOverrideForTest { get; set; }
    internal Func<bool>? CoolBoostSupportedOverrideForTest { get; set; }
    internal Func<(bool Supported, bool On)?>? GetLcdOverdriveOverrideForTest { get; set; }
    internal Func<bool, bool>? SetLcdOverdriveOverrideForTest { get; set; }
    internal void SetLcdOverdriveStateForTest(bool supported, bool enabled)
    {
        LcdOverdriveSupported = supported;
        LcdOverdriveEnabled = supported && enabled;
    }
    internal Func<bool, Task<bool>>? SetChargeLimitOverrideForTest { get; set; }
    internal Func<bool>? IsCalibrationActiveOverrideForTest { get; set; }
    internal Func<PowerProfile, bool, PowerProfile>? ClampModeOverrideForTest { get; set; }
    internal Func<DynamicPowerLimitsRefreshResult>? RefreshDynamicPowerLimitsOverrideForTest { get; set; }
    internal Func<PowerProfile, Task<GpuClockEnsureResult>>? EnsureGpuClocksOverrideForTest { get; set; }
    internal Func<bool>? ResumeGpuAsleepOverrideForTest { get; set; }
    internal Func<bool>? ResumeNvidiaDdsHasDefinitiveResultOverrideForTest { get; set; }
    internal Func<bool?>? ResumeNvidiaDdsIsSupportedOverrideForTest { get; set; }
    internal int DynamicPowerLimitCoalesceMsForTest { get; set; } = DefaultDynamicPowerLimitCoalesceMs;
    internal int BacklightSyncCoalesceMsForTest { get; set; } = DefaultBacklightSyncCoalesceMs;
    internal int PostModeLightingDelayMsForTest { get; set; } = 2000;
    internal Action<bool>? ReapplySavedPresetOverrideForTest { get; set; }
    internal Action<PowerProfile>? FlashForModeOverrideForTest { get; set; }
    internal Func<(int Brightness, int TimeoutSeconds)?>? GetKeyboardBacklightStateOverrideForTest { get; set; }
    internal Func<bool?>? GetKeyboardAutoOffOverrideForTest { get; set; }
    internal Action<bool>? RestoreLightingOnResumeOverrideForTest { get; set; }
    internal Task? PendingPostModeLightingTaskForTest { get; private set; }
    internal PowerProfile? LastBlinkedModeForTest => _lastBlinkedMode;
    internal void SchedulePostModeLightingForTest(PowerProfile profile) => SchedulePostModeLighting(profile);
    internal bool HasSavedPowerProfileForTest
    {
        get => _hasSavedPowerProfile;
        set => _hasSavedPowerProfile = value;
    }
    internal bool HasSavedCoolBoostForTest
    {
        get => _hasSavedCoolBoost;
        set => _hasSavedCoolBoost = value;
    }
    internal bool HasSavedBatteryLimit80ForTest
    {
        get => _hasSavedBatteryLimit80;
        set => _hasSavedBatteryLimit80 = value;
    }
    internal void SetBatteryLimit80StateForTest(bool supported, bool enabled, bool? hasSaved = null)
    {
        BatteryLimit80Supported = supported;
        BatteryLimit80Enabled = enabled;
        if (hasSaved.HasValue)
            _hasSavedBatteryLimit80 = hasSaved.Value;
    }
    internal void SetCoolBoostStateForTest(bool supported, bool enabled, bool hasSaved)
    {
        CoolBoostSupported = supported;
        CoolBoostEnabled = enabled;
        _hasSavedCoolBoost = hasSaved;
    }
    internal void SetCalibrationTelemetryForTest(bool running, string? statusText = null) =>
        SetCalibrationTelemetryState(running, statusText, notifyKeepAwake: false);

    internal long CalibrationStateVersionForTest => Volatile.Read(ref _calibrationStateVersion);
    internal void LoadSavedPreferencesForTest() => LoadSavedPreferences();
    internal Task RunStartupPipelineForTestAsync() => RunStartupPipelineAsync();
    internal Task WaitForStartupPipelineForTestAsync() => _startupPipelineTask;
    internal Task PollTelemetryOnceForTestAsync() => _telemetryPoller.PollHardwareOnceAsync();
    internal Task ApplyStartupHardwareForTestAsync() => ApplyStartupHardwareAsync();
    internal Task HandleResumeForTestAsync(CancellationToken token = default) => HandleResumeAsync(token, resumeDelayMs: 0);
    internal Func<IReadOnlyList<KeyboardColor>, int, bool>? SetRgbZoneColorsOverrideForTest { get; set; }
    internal Func<KeyboardEffect, int, int, bool, KeyboardColor, bool>? SetRgbEffectOverrideForTest { get; set; }
    internal Func<bool, int?, KeyboardAutoOffWriteStatus>? SetKeyboardAutoOffOverrideForTest { get; set; }
    internal Action<string, object>? SaveSettingOverrideForTest { get; set; }
    internal bool SkipHostSideEffectsForTest { get; set; }
    internal int PowerModeSmuSettleMsForTest { get; set; } = PowerModeSmuSettleMs;
    internal int PowerModeSmuPollingSuppressMsForTest { get; set; } = PowerModeSmuPollingSuppressMs;
    internal Func<PowerProfile, bool, string, CancellationToken, Task<AmdSmuApplyResult>>? ReapplyAmdSmuOverrideForTest { get; set; }
    internal Func<PowerProfile, bool, AmdSmuLimits, string, CancellationToken, Task<AmdSmuApplyResult>>? ApplyAmdSmuOverrideForTest { get; set; }
    internal bool HonorAmdSmuSettingsInTests { get; set; }
    internal bool PersistSceneStateInTests { get; set; }
    internal Func<long>? TickCountMsProviderForTest { get; set; }
    internal Task? PendingAntiThrottleRestoreTaskForTest { get; private set; }
    internal SemaphoreSlim PowerGateForTest => _powerGate;

    internal async Task WaitPendingAmdSmuForTestAsync()
    {
        while (true)
        {
            Task pending;
            lock (_smuReapplyGate)
            {
                pending = _pendingSmuApplyTask;
            }

            try
            {
                await pending.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }

            lock (_smuReapplyGate)
            {
                if (ReferenceEquals(_pendingSmuApplyTask, pending))
                    return;
            }
        }
    }

    internal void SetKeyboardAutoOffStateForTest(bool supported, bool refused, bool enabled)
    {
        KeyboardAutoOffSupported = supported;
        KeyboardAutoOffRefused = refused;
        KeyboardAutoOff = enabled;
        StateChanged?.Invoke();
    }
    internal Task HandleTelemetrySnapshotForTestAsync(
        NTelemetrySnapshot snapshot,
        CancellationToken ct = default,
        bool calibrationPolled = true,
        long? observedCalibrationVersion = null) =>
        HandleTelemetrySnapshotAsync(snapshot, ct, calibrationPolled, observedCalibrationVersion);

    internal async Task ApplyEffectiveFanModeForTestAsync(PowerProfile profile, string trigger = "test", int settleDelayMs = 0)
    {
        await _powerGate.WaitAsync(_stopToken).ConfigureAwait(false);
        try
        {
            await ApplyEffectiveFanModeLockedAsync(profile, trigger, settleDelayMs).ConfigureAwait(false);
        }
        finally
        {
            _powerGate.Release();
        }
    }

    internal static AppFanMode ResolveEffectiveFanMode(PowerProfile profile, AppFanMode preferredFanMode) =>
        AcerWmiManager.FansLockedForMode(profile) ? AppFanMode.Auto : preferredFanMode;

    internal static bool ShouldEnableWhisperMode(PowerProfile profile, bool hasNvidiaGpu) =>
        hasNvidiaGpu && (profile is PowerProfile.Quiet or PowerProfile.Eco);

    internal static TimeSpan ClampCurveElapsed(DateTime nowUtc, DateTime lastUtc)
    {
        if (lastUtc == DateTime.MinValue)
            return TimeSpan.FromMilliseconds(1500);

        var elapsed = nowUtc - lastUtc;
        if (elapsed < TimeSpan.FromMilliseconds(100))
            return TimeSpan.FromMilliseconds(100);
        if (elapsed > TimeSpan.FromSeconds(5))
            return TimeSpan.FromSeconds(5);
        return elapsed;
    }

    internal void InvalidateCurveCache()
    {
        lock (_curveCacheGate)
        {
            _cpuCurveCache.Clear();
            _gpuCurveCache.Clear();
        }
    }

    internal bool TryAcquireAndReleaseGatesAfterDispose()
    {
        bool cancelled = _cts.Token.IsCancellationRequested;
        _appProfiles.Gate.Wait();
        try
        {
            _powerGate.Wait();
            _powerGate.Release();
        }
        finally
        {
            _appProfiles.Gate.Release();
        }
        return cancelled;
    }

    public NvidiaGpuManager? GpuManager => _gpuManager;

    public NTelemetrySnapshot Telemetry { get; private set; } = new(
        CpuTempC: 0, CpuWatts: null, CpuClockMhz: null, CpuRpm: 0,
        GpuTempC: 0, GpuRpm: 0, GpuSleepingD3: true, GpuWatts: null, GpuLoadPct: null, GpuClockMhz: null,
        IgpuLoadPct: null, BatteryPct: 100, IsAcPower: true, IsCharging: false, BatteryRateW: null,
        PawnState: PawnIoDriverState.NotInstalled, ActiveAppProfileName: null,
        CalibrationRunning: false, CalibrationStatusText: null);

    public event Action<NTelemetrySnapshot>? TelemetryUpdated;
    public event Action? StateChanged;
    public event Action<PowerProfile, string?>? ModeOsdRequested;
    public event Action<string, string?>? StatusOsdRequested;
    public event Action<string, string?, OsdBadgeKind>? RichStatusOsdRequested;
    public event Action? ToggleMainPopupRequested;
    public event Action<bool>? ToggleOverlayRequested;
    public event Action? RefreshOverlayRequested;
    public event Action<bool, bool>? KeepAwakeRequested;

    public void Start()
    {
        if (_previewMode) return;

        Logger.Info($"Engine: starting {AppIdentity.ProductName} on {ModelName}{(IsSimulationMode ? " [SIMULATION]" : "")}.");
        HotkeyDefaults.EnsureSeeded();

        if (!IsSimulationMode)
        {
            try
            {
                RecoveredCrashDomains = CrashGuard.CheckAndRecoverOnBoot();
                if (RecoveredCrashDomains != TuningDomains.None)
                    Logger.Warn($"CrashGuard: recovered dirty tuning domains after unexpected reboot ({RecoveredCrashDomains}).");
            }
            catch (Exception ex)
            {
                Logger.Warn("CrashGuard: boot check failed.", ex);
            }
        }

        if (HasNvidiaGpu)
            _gpuManager = new NvidiaGpuManager();
        LoadSavedPreferences();
        ReadInitialDisplayState();

        if (!IsSimulationMode)
        {
            // Start hardware/firmware input hooks, global hotkeys, system power watcher, and mic pin guard
            _inputEvents.Start(IsAcPower, WinKeyLocked);

            // Start per-app process watcher and push-based Auto Anti-Cheat coordinator
            _appProfiles.Start();
            _antiCheat.Start();

            // Apply Keep Awake state on UI thread
            KeepAwakeRequested?.Invoke(KeepAwakeEnabled, false);
        }

        // Run ordered startup pipeline: EC initial state (only when unsaved) -> apply startup
        // tuning under _powerGate -> secondary hardware probes outside _powerGate.
        _startupPipelineTask = Task.Run(RunStartupPipelineAsync);

        // Start 1.5s telemetry + fan curve loop
        _telemetryPoller.Start();
        SafeInvokeStateChanged();
    }

    private void ApplyPreviewState(PreviewHardwareState state)
    {
        ModelName = state.ModelName;
        CpuName = state.CpuName;
        GpuName = state.GpuName;
        IgpuName = state.IgpuName;
        HasNvidiaGpu = state.HasNvidiaGpu;
        IsAdvancedOptimus = state.IsAdvancedOptimus;
        IsAmdCpu = state.IsAmdCpu;
        IsIntelCpu = state.IsIntelCpu;
        IsPredator = state.IsPredator;
        SupportedRefreshRates = state.SupportedRefreshRates;
        KeyboardBrightnessSteps = state.KeyboardBrightnessSteps;
        IsRgbKeyboard = state.IsRgbKeyboard;
        IsWmiRgbKeyboard = state.IsRgbKeyboard && state.IsWmiRgbKeyboard;
        RgbEffectsWritable = state.RgbEffectsWritable;
        RgbZoneCount = state.IsRgbKeyboard ? Math.Clamp(state.RgbZoneCount, 1, AcerKeyboard.DefaultZoneCount) : 1;
        RgbPerZoneMode = state.RgbPerZoneMode;
        CurrentRgbEffect = state.CurrentRgbEffect;
        CurrentRgbColor = state.CurrentRgbColor;
        CurrentRgbZoneColors = NormalizeZoneColors(state.CurrentRgbZoneColors, state.CurrentRgbColor);
        RgbBrightness = state.RgbBrightness;
        CoolBoostSupported = state.CoolBoostSupported;
        CoolBoostEnabled = state.CoolBoostEnabled;
        CalibrationSupported = state.CalibrationSupported;
        CurrentProfile = state.CurrentProfile;
        CurrentFanMode = state.CurrentFanMode;
        IsAcPower = state.IsAcPower;
        GpuMuxSupported = state.GpuMuxSupported;
        CurrentMuxMode = state.CurrentMuxMode;
        WhisperModeEnabled = state.WhisperModeEnabled;
        CurrentRefreshMode = state.CurrentRefreshMode;
        CurrentRefreshHz = state.CurrentRefreshHz;
        LcdOverdriveSupported = state.LcdOverdriveSupported;
        LcdOverdriveEnabled = state.LcdOverdriveEnabled;
        KeyboardBrightness = state.KeyboardBrightness;
        KeyboardAutoOff = state.KeyboardAutoOff;
        KeyboardAutoOffSupported = state.KeyboardAutoOffSupported;
        KeyboardAutoOffRefused = state.KeyboardAutoOffRefused;
        CurrentDtsPreset = state.CurrentDtsPreset;
        DtsAvailable = state.DtsAvailable;
        BatteryLimit80Supported = state.BatteryLimit80Supported;
        BatteryLimit80Enabled = state.BatteryLimit80Enabled;
        BatteryHealth = state.BatteryHealth;
        UsbChargingSupported = state.UsbChargingSupported;
        UsbChargingEnabled = state.UsbChargingEnabled;
        UsbChargingFloor = state.UsbChargingFloor;
        KeepAwakeEnabled = state.KeepAwakeEnabled;
        lock (_winLockGate)
        {
            _softwareWinKeyLocked = state.WinKeyLocked;
            _hardwareWinKeyLocked = false;
            _hardwareWinLockSupported = null;
            WinKeyLocked = state.WinKeyLocked;
        }
        OverlayEnabled = state.OverlayEnabled;
        OsdToastsEnabled = state.OsdToastsEnabled;
        PreviewAcerServices = state.PreviewAcerServices;
        Telemetry = state.Telemetry;
    }

    private void LoadSavedPreferences()
    {
        IsAcPower = SimulationRuntime.ActiveBackend?.IsAcOnline
            ?? (SystemInformation.PowerStatus.PowerLineStatus == PowerLineStatus.Online);
        _inputEvents.SyncAcOnline(IsAcPower);

        int rawSavedMode = SettingsManager.Get("LastPowerProfile", -1);
        _hasSavedPowerProfile = rawSavedMode >= 0 && Enum.IsDefined(typeof(PowerProfile), (ulong)rawSavedMode);
        var savedMode = _hasSavedPowerProfile
            ? (PowerProfile)(ulong)rawSavedMode
            : PowerProfile.Balanced;
        CurrentProfile = ClampModeForCurrentSource(savedMode, IsAcPower);

        CurrentFanMode = (AppFanMode)SettingsManager.Get(FanModeKey, (int)AppFanMode.Auto);
        WhisperModeEnabled = HasNvidiaGpu && SettingsManager.Get(WhisperModeKey, 0) == 1;
        int rawBat80 = SettingsManager.Get(BatteryLimit80Key, -1);
        _hasSavedBatteryLimit80 = rawBat80 is 0 or 1;
        BatteryLimit80Enabled = rawBat80 == 1;
        KeepAwakeEnabled = SettingsManager.Get(KeepAwakeKey, 0) == 1;
        KeyboardBrightness = AcerWmiManager.NearestKeyboardBrightness(SettingsManager.Get(KeyboardBrightnessKey, 50));
        int rawAutoOff = SettingsManager.Get(KeyboardAutoOffKey, -1);
        _hasSavedKeyboardAutoOff = rawAutoOff is 0 or 1;
        KeyboardAutoOff = rawAutoOff != 0;
        KeyboardAutoOffRefused = SettingsManager.Get(KeyboardTimeoutRefusedKey, 0) == 1;
        var savedLastBlinked = SettingsManager.Get("LastBlinkedMode", "");
        _lastBlinkedMode = Enum.TryParse<PowerProfile>(savedLastBlinked, ignoreCase: true, out var parsedBlinked) &&
            Enum.IsDefined(typeof(PowerProfile), parsedBlinked)
            ? parsedBlinked
            : null;
        CurrentRgbEffect = AcerKeyboard.ParseEffect(SettingsManager.Get(RgbEffectKey, "Static"));
        var rgbHex = KeyboardColor.FromHex(SettingsManager.Get(RgbColorKey, "#FF6B00"));
        CurrentRgbColor = Color.FromArgb(rgbHex.R, rgbHex.G, rgbHex.B);
        RgbPerZoneMode = SettingsManager.Get(RgbPerZoneKey, 0) == 1;
        var defaultZoneHex = rgbHex.ToHex();
        var loadedZones = new Color[AcerKeyboard.DefaultZoneCount];
        for (int i = 0; i < loadedZones.Length; i++)
        {
            var raw = SettingsManager.Get(RgbZoneKey(i + 1), defaultZoneHex);
            var kc = string.IsNullOrWhiteSpace(raw) ? rgbHex : KeyboardColor.FromHex(raw);
            loadedZones[i] = Color.FromArgb(kc.R, kc.G, kc.B);
        }
        CurrentRgbZoneColors = loadedZones;
        RgbBrightness = Math.Clamp(SettingsManager.Get(RgbBrightnessKey, 100), 0, 100);
        int rawCoolBoost = SettingsManager.Get(CoolBoostKey, -1);
        _hasSavedCoolBoost = rawCoolBoost is 0 or 1;
        CoolBoostEnabled = rawCoolBoost == 1;
        OverlayEnabled = SettingsManager.Get(TelemetryOverlayForm.VisibleSettingKey, 0) == 1;
        OsdToastsEnabled = SettingsManager.Get(OsdToastsEnabledKey, 1) == 1;
        FnOsdEnabled = SettingsManager.Get(FnOsdEnabledKey, 1) == 1;
        LoadAntiThrottlePreferences();
        var rampPreset = NormalizeFanRampPreset(SettingsManager.Get(FanRampPresetKey, FanRamp.Balanced));
        lock (_curveCacheGate)
        {
            _fanRampPreset = rampPreset;
        }
        var savedScene = SettingsManager.Get(SceneStore.ActiveKey, "");
        ActiveSceneId = string.IsNullOrWhiteSpace(savedScene) ? null : savedScene;
    }

    internal void LoadAntiThrottlePreferences()
    {
        AntiThrottleEnabled = SettingsManager.Get(AntiThrottleEnabledKey, 0) == 1;
        int defaultLimit = AntiThrottleController.CpuLimitForCurrentHardware;
        AntiThrottleThresholdC = Math.Clamp(SettingsManager.Get(AntiThrottleTempKey, defaultLimit), 75, 100);
    }

    private PowerProfile ClampModeForCurrentSource(PowerProfile profile, bool isAc) =>
        ClampModeOverrideForTest != null
            ? ClampModeOverrideForTest(profile, isAc)
            : SkipHostSideEffectsForTest
                ? profile
                : AcerWmiManager.ClampModeForSource(profile, isAc);

    private void SafeInvokeStateChanged()
    {
        try
        {
            StateChanged?.Invoke();
        }
        catch (Exception ex)
        {
            Logger.Warn("Engine: StateChanged subscriber failed.", ex);
        }
    }

    private void ReadInitialDisplayState()
    {
        try
        {
            CurrentRefreshMode = DisplayManager.GetMode();
            CurrentRefreshHz = DisplayManager.GetCurrentRefreshRate();
        }
        catch (Exception ex)
        {
            Logger.Warn("Engine: initial display refresh probe failed.", ex);
        }
    }

    private async Task RunStartupPipelineAsync()
    {
        if (IsDisposed || _stopToken.IsCancellationRequested) return;

        ResolveInitialEcStateBeforeStartupApply();
        await ApplyStartupHardwareAsync().ConfigureAwait(false);

        if (IsDisposed || _stopToken.IsCancellationRequested) return;

        if (!SkipHostSideEffectsForTest)
            await ProbeSecondaryInitialHardwareStateAsync().ConfigureAwait(false);

        if (!IsDisposed && !_stopToken.IsCancellationRequested)
            SafeInvokeStateChanged();
    }

    private void ResolveInitialEcStateBeforeStartupApply()
    {
        RefreshCoolBoostSupported();

        if (!_hasSavedPowerProfile)
        {
            try
            {
                var ecMode = GetEcPowerModeOverrideForTest != null
                    ? GetEcPowerModeOverrideForTest()
                    : AcerWmiManager.GetEcPowerMode();
                if (ecMode.HasValue && !_hasSavedPowerProfile)
                {
                    CurrentProfile = ClampModeForCurrentSource(ecMode.Value, IsAcPower);
                }
                else
                {
                    var winPlanMode = GetWindowsPowerPlanModeOverrideForTest != null
                        ? GetWindowsPowerPlanModeOverrideForTest()
                        : (!SkipHostSideEffectsForTest ? AcerWmiManager.GetWindowsPowerPlanMode() : null);
                    if (winPlanMode.HasValue && !_hasSavedPowerProfile)
                        CurrentProfile = ClampModeForCurrentSource(winPlanMode.Value, IsAcPower);
                }
            }
            catch (Exception ex)
            {
                Logger.Warn("Engine: initial power mode probe failed.", ex);
            }
        }

        if (!_hasSavedCoolBoost)
        {
            try
            {
                var cb = GetCoolBoostOverrideForTest != null
                    ? GetCoolBoostOverrideForTest()
                    : AcerWmiManager.GetCoolBoost();
                if (cb.HasValue && !_hasSavedCoolBoost)
                    CoolBoostEnabled = cb.Value;
            }
            catch (Exception ex)
            {
                Logger.Warn("Engine: initial CoolBoost probe failed.", ex);
            }
        }
    }

    internal sealed record SecondaryHardwareProbeDeps(
        Func<(bool Supported, bool On)?>? GetLcdOverdrive = null,
        Func<(int Brightness, int TimeoutSeconds)?>? GetKeyboardBacklightState = null,
        Func<bool?>? GetKeyboardAutoOff = null,
        Func<BatteryHealthStatus?>? GetBatteryHealthControlStatus = null,
        Func<bool?>? IsNvidiaDdsSupported = null,
        Func<Task<GpuMuxState?>>? ReadGpuMuxAsync = null,
        Func<string?>? ReadDtsCurrentPreset = null,
        Func<SystemInfoManager.BatteryHealthInfo?>? GetBatteryHealth = null,
        Func<UsbChargingState?>? GetUsbCharging = null,
        Func<bool?>? GetHardwareWinLock = null,
        Func<int?>? GetWmiRgbBrightness = null);

    internal Task ProbeSecondaryInitialHardwareStateForTestAsync(SecondaryHardwareProbeDeps deps) =>
        ProbeSecondaryInitialHardwareStateAsync(deps ?? throw new ArgumentNullException(nameof(deps)));

    private async Task ProbeSecondaryInitialHardwareStateAsync(SecondaryHardwareProbeDeps? testDeps = null)
    {
        if (IsDisposed || _stopToken.IsCancellationRequested) return;

        bool useHostDefaults = testDeps is null;
        if (useHostDefaults)
            RefreshCoolBoostSupported();

        try
        {
            var od = testDeps?.GetLcdOverdrive != null
                ? testDeps.GetLcdOverdrive()
                : useHostDefaults
                    ? AcerWmiManager.GetLcdOverdrive()
                    : null;
            if (od.HasValue)
            {
                LcdOverdriveSupported = od.Value.Supported;
                LcdOverdriveEnabled = od.Value.Supported && od.Value.On;
            }
            else
            {
                LcdOverdriveSupported = false;
                LcdOverdriveEnabled = false;
            }
        }
        catch (Exception ex)
        {
            LcdOverdriveSupported = false;
            LcdOverdriveEnabled = false;
            Logger.Warn("Engine: initial LCD Overdrive probe failed.", ex);
        }

        try
        {
            var kbd = testDeps?.GetKeyboardBacklightState != null
                ? testDeps.GetKeyboardBacklightState()
                : useHostDefaults
                    ? AcerWmiManager.GetKeyboardBacklightState()
                    : null;
            if (kbd.HasValue)
            {
                KeyboardBrightness = AcerWmiManager.NearestKeyboardBrightness(kbd.Value.Brightness);
                KeyboardAutoOff = kbd.Value.TimeoutSeconds > 0;
                KeyboardAutoOffSupported = true;
            }
            else
            {
                var autoOff = testDeps?.GetKeyboardAutoOff != null
                    ? testDeps.GetKeyboardAutoOff()
                    : useHostDefaults
                        ? AcerWmiManager.GetKeyboardAutoOff()
                        : null;
                if (autoOff.HasValue)
                {
                    KeyboardAutoOff = autoOff.Value;
                    KeyboardAutoOffSupported = true;
                }
                else
                {
                    KeyboardAutoOffSupported = false;
                }
            }

            if (IsRgbKeyboard)
            {
                var wmiRgbReader = testDeps?.GetWmiRgbBrightness ?? GetWmiRgbBrightnessOverrideForTest;
                if (wmiRgbReader != null ||
                    (useHostDefaults && !AcerKeyboard.IsAvailable() && WmiKeyboard.IsAvailable() && !WmiKeyboard.IsLegacyWriteOnly))
                {
                    var wmiRgbPct = wmiRgbReader != null ? wmiRgbReader() : WmiKeyboard.ReadBrightness();
                    if (wmiRgbPct.HasValue)
                    {
                        int clamped = Math.Clamp(wmiRgbPct.Value, 0, 100);
                        RgbBrightness = clamped;
                        KeyboardBrightness = AcerWmiManager.NearestKeyboardBrightness(clamped);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            KeyboardAutoOffSupported = false;
            Logger.Warn("Engine: initial keyboard backlight probe failed.", ex);
        }

        var winLockReader = testDeps?.GetHardwareWinLock ?? GetHardwareWinLockOverrideForTest;
        if (winLockReader != null || useHostDefaults)
            RefreshHardwareWinLockReadOnly("startup", winLockReader);

        BatteryHealthStatus? batStatus = null;
        try
        {
            batStatus = testDeps?.GetBatteryHealthControlStatus != null
                ? testDeps.GetBatteryHealthControlStatus()
                : useHostDefaults
                    ? AcerWmiManager.GetBatteryHealthControlStatus()
                    : null;
            if (batStatus is { ProbeSucceeded: true } status)
            {
                BatteryLimit80Supported = status.Limit80Supported;
                CalibrationSupported = status.CalibrationSupported;
                if (status.Limit80Supported && !_hasSavedBatteryLimit80)
                    BatteryLimit80Enabled = status.Limit80Active;
            }
            else
            {
                BatteryLimit80Supported = false;
                CalibrationSupported = false;
            }
        }
        catch (Exception ex)
        {
            BatteryLimit80Supported = false;
            CalibrationSupported = false;
            Logger.Warn("Engine: initial battery health control probe failed.", ex);
        }

        if (!SkipHostSideEffectsForTest && useHostDefaults)
        {
            try
            {
                var recovered = await BatteryCalibrationManager
                    .RecoverPowerSchemeIfIdleAsync(batStatus)
                    .ConfigureAwait(false);
                if (recovered.Restored80Limit)
                {
                    BatteryLimit80Enabled = true;
                    _hasSavedBatteryLimit80 = true;
                }

                if (batStatus is { ProbeSucceeded: true, Limit80Supported: true, Limit80Active: false, CalibrationRunning: false } &&
                    BatteryLimit80Enabled &&
                    !recovered.Restored80Limit &&
                    !IsCalibrationActiveForBatteryLimitGuard())
                {
                    await SetChargeLimitHardwareAsync(true).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                Logger.Warn("Engine: initial battery calibration recovery / charge-limit check failed.", ex);
            }
        }

        if (HasNvidiaGpu)
        {
            try
            {
                var ddsSupported = testDeps?.IsNvidiaDdsSupported != null
                    ? testDeps.IsNvidiaDdsSupported()
                    : useHostDefaults
                        ? NvidiaDds.IsSupported()
                        : null;
                if (ddsSupported == true)
                {
                    IsAdvancedOptimus = true;
                    GpuMuxSupported = false;
                }
                else
                {
                    var mux = testDeps?.ReadGpuMuxAsync != null
                        ? await testDeps.ReadGpuMuxAsync().ConfigureAwait(false)
                        : useHostDefaults
                            ? await GpuMux.ReadAsync().ConfigureAwait(false)
                            : null;
                    if (mux.HasValue)
                    {
                        bool hasValidMode = mux.Value.Mode is 1 or 2 or 3;
                        bool wmiDdsFallback = ddsSupported is null && mux.Value.HasAutomaticDds && hasValidMode;
                        IsAdvancedOptimus = wmiDdsFallback;
                        GpuMuxSupported = mux.Value.Supported && !mux.Value.HasAutomaticDds;
                        if (hasValidMode)
                            CurrentMuxMode = mux.Value.Current;
                    }
                    else
                    {
                        IsAdvancedOptimus = false;
                        GpuMuxSupported = false;
                    }
                }
            }
            catch (Exception ex)
            {
                IsAdvancedOptimus = false;
                GpuMuxSupported = false;
                Logger.Warn("Engine: initial GPU MUX / Optimus probe failed.", ex);
            }
        }
        else
        {
            IsAdvancedOptimus = false;
            GpuMuxSupported = false;
        }

        try
        {
            var usb = testDeps?.GetUsbCharging != null
                ? testDeps.GetUsbCharging()
                : useHostDefaults
                    ? AcerWmiManager.GetUsbCharging()
                    : null;
            if (usb.HasValue)
            {
                UsbChargingSupported = true;
                UsbChargingEnabled = usb.Value.On;
                if (usb.Value.Floor is > 0) UsbChargingFloor = usb.Value.Floor.Value;
            }
            else
            {
                UsbChargingSupported = false;
            }
        }
        catch (Exception ex)
        {
            Logger.Warn("Engine: initial USB charging probe failed.", ex);
        }

        if (useHostDefaults && !IsDisposed && !_stopToken.IsCancellationRequested)
            SafeInvokeStateChanged();

        if (IsDisposed || _stopToken.IsCancellationRequested) return;

        try
        {
            var dtsPreset = testDeps?.ReadDtsCurrentPreset != null
                ? testDeps.ReadDtsCurrentPreset()
                : useHostDefaults
                    ? DtsTrueHarmony.Read()?.CurrentBase
                    : null;
            if (dtsPreset != null)
            {
                DtsAvailable = true;
                CurrentDtsPreset = dtsPreset;
            }
            else
            {
                DtsAvailable = false;
            }
        }
        catch (Exception ex)
        {
            DtsAvailable = false;
            Logger.Warn("Engine: initial DTS TrueHarmony probe failed.", ex);
        }

        try
        {
            BatteryHealth = testDeps?.GetBatteryHealth != null
                ? testDeps.GetBatteryHealth()
                : useHostDefaults
                    ? SystemInfoManager.GetBatteryHealth()
                    : null;
        }
        catch (Exception ex)
        {
            Logger.Warn("Engine: initial battery health probe failed.", ex);
        }
    }

    private async Task ApplyStartupHardwareAsync()
    {
        try
        {
            await _powerGate.WaitAsync(_stopToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        PowerProfile appliedProfile = CurrentProfile;
        bool onBattery = !IsAcPower;
        bool startupApplied = false;
        bool canceled = false;
        try
        {
            if (IsDisposed || _stopToken.IsCancellationRequested) return;

            appliedProfile = CurrentProfile;
            onBattery = !IsAcPower;

            SuppressSmuPollingBeforeEcSwitch();
            await SetPowerModeHardwareAsync(appliedProfile).ConfigureAwait(false);
            Interlocked.Exchange(ref _lastEcModeSwitchTickMs, CurrentMonotonicMs());
            startupApplied = true;

            RefreshCoolBoostSupported();
            if ((!SkipHostSideEffectsForTest || SetCoolBoostOverrideForTest != null) &&
                CoolBoostSupported &&
                (_hasSavedCoolBoost || CoolBoostEnabled))
            {
                ApplyCoolBoostHardware(CoolBoostEnabled);
            }

            if ((!SkipHostSideEffectsForTest || SetChargeLimitOverrideForTest != null) &&
                BatteryLimit80Supported &&
                BatteryLimit80Enabled &&
                !IsCalibrationActiveForBatteryLimitGuard())
            {
                await SetChargeLimitHardwareAsync(true).ConfigureAwait(false);
            }

            await ApplyEffectiveFanModeLockedAsync(
                appliedProfile,
                trigger: "startup",
                settleDelayMs: (SkipHostSideEffectsForTest || IsSimulationMode) ? 0 : PowerModeFanSettleMs).ConfigureAwait(false);

            if (!SkipHostSideEffectsForTest)
            {
                await CpuPowerManager.ApplyProfileLimitsAsync(appliedProfile, IsAcPower).ConfigureAwait(false);

                if (IsIntelCpu)
                {
                    CpuPowerCap.MigrateLegacyCap(appliedProfile);
                    CpuPowerCap.Reassert(appliedProfile, CpuPowerCap.TuningProfile(), modeChanged: false);
                }

                if (_gpuManager != null)
                {
                    await _gpuManager.ApplyOnBootAsync(appliedProfile).ConfigureAwait(false);
                    await _gpuManager.ReassertThermalAndCapOnBootAsync(appliedProfile).ConfigureAwait(false);
                }

                if (HasNvidiaGpu)
                {
                    try { WhisperMode.Apply(WhisperModeEnabled); }
                    catch (Exception ex) { Logger.Warn("Engine: WhisperMode startup apply failed.", ex); }
                }

                DisplayManager.Apply(IsAcPower);
            }
        }
        catch (OperationCanceledException)
        {
            canceled = true;
            return;
        }
        catch (Exception ex)
        {
            Logger.Warn("Engine: startup hardware apply encountered an error.", ex);
        }
        finally
        {
            try
            {
                if (startupApplied)
                    Interlocked.Exchange(ref _lastEcModeSwitchTickMs, CurrentMonotonicMs());
                if (startupApplied && !canceled && !IsDisposed && !_stopToken.IsCancellationRequested && ShouldScheduleAmdSmu())
                    ScheduleDeferredAmdSmuReapply(appliedProfile, onBattery, "startup", delayMs: PowerModeSmuSettleMsForTest);
            }
            finally
            {
                _startupPowerApplyCompleted = true;
                _powerGate.Release();
            }
        }

        if (startupApplied && !canceled && !IsDisposed && !_stopToken.IsCancellationRequested &&
            !SkipHostSideEffectsForTest && IsRgbKeyboard && !LightingSync.IsRunning)
        {
            var syncVal = SettingsManager.Get("KbSyncEnabled", -1);
            var syncOn = syncVal >= 0 ? syncVal == 1 : SettingsManager.Get("KbScreenSync", 0) == 1;
            if (!syncOn)
                LightingPresetRestorer.RestoreSavedPreset(forceNudge: false, respectDynamicLighting: true);
        }
    }

    public Task SetPowerModeAsync(PowerProfile requested, bool showOsd = true, string trigger = "user") =>
        SetPowerModeCoreAsync(requested, showOsd, trigger, notifyStateChanged: true, targetFanMode: null);

    internal Task SetPowerModeAsync(PowerProfile requested, bool showOsd, string trigger, bool suppressAmdSmuReapply) =>
        SetPowerModeCoreAsync(requested, showOsd, trigger, notifyStateChanged: true, targetFanMode: null, deferAmdSmuReapply: suppressAmdSmuReapply);

    public Task SetPowerAndFanModeAsync(PowerProfile requested, AppFanMode fanMode, bool showOsd = true, string trigger = "user") =>
        SetPowerModeCoreAsync(requested, showOsd, trigger, notifyStateChanged: true, targetFanMode: fanMode);

    internal Task SetPowerAndFanModeAsync(PowerProfile requested, AppFanMode fanMode, bool showOsd, string trigger, bool suppressAmdSmuReapply) =>
        SetPowerModeCoreAsync(requested, showOsd, trigger, notifyStateChanged: true, targetFanMode: fanMode, deferAmdSmuReapply: suppressAmdSmuReapply);

    private bool ShouldScheduleAmdSmu()
    {
        if (ReapplyAmdSmuOverrideForTest != null)
            return true;

        if (!IsAmdCpu || SkipHostSideEffectsForTest)
            return false;

        if (PawnIo.IsAntiCheatPaused || !PawnIo.IsInstalled || !PawnIo.AnswersRyzenSmu)
            return false;

        return AmdRyzenSmuManager.IsManaged
            || AmdRyzenSmuManager.HasAppliedCustomLimits
            || AmdRyzenSmuManager.LoadCoOffset() < 0;
    }

    private void CancelPendingDeferredAmdSmu()
    {
        CancellationTokenSource? previousCts;
        lock (_smuReapplyGate)
        {
            Interlocked.Increment(ref _smuApplyGeneration);
            previousCts = _smuReapplyCts;
            _smuReapplyCts = null;
        }

        if (previousCts != null)
        {
            try { previousCts.Cancel(); }
            catch (ObjectDisposedException) { }
            catch { }
        }
    }

    private void SuppressSmuPollingBeforeEcSwitch()
    {
        if (!IsAmdCpu && ReapplyAmdSmuOverrideForTest == null && ApplyAmdSmuOverrideForTest == null)
            return;

        if (PowerModeSmuPollingSuppressMsForTest > 0)
            PawnIo.SuppressSmuPollingFor(TimeSpan.FromMilliseconds(PowerModeSmuPollingSuppressMsForTest));

        CancelPendingDeferredAmdSmu();
    }

    private long CurrentMonotonicMs() => (TickCountMsProviderForTest ?? PawnIo.CurrentMonotonicMs)();

    internal bool IsInAntiThrottleGraceWindow()
    {
        var nowMs = CurrentMonotonicMs();
        return IsWithinAntiThrottleGrace(Interlocked.Read(ref _lastEcModeSwitchTickMs), nowMs)
            || IsWithinAntiThrottleGrace(Interlocked.Read(ref _lastFanAutoGraceTickMs), nowMs);
    }

    private static bool IsWithinAntiThrottleGrace(long lastTickMs, long nowMs)
    {
        if (lastTickMs == long.MinValue) return false;

        var elapsedMs = nowMs - lastTickMs;
        return elapsedMs < AntiThrottleModeSwitchGraceMs;
    }

    internal int ComputeRemainingEcSettleMs()
    {
        var settleMs = Math.Max(0, PowerModeSmuSettleMsForTest);
        if (settleMs == 0) return 0;

        var lastTickMs = Interlocked.Read(ref _lastEcModeSwitchTickMs);
        if (lastTickMs == long.MinValue) return 0;

        var elapsedMs = CurrentMonotonicMs() - lastTickMs;
        if (elapsedMs < 0) return settleMs;
        if (elapsedMs >= settleMs) return 0;
        return (int)(settleMs - elapsedMs);
    }

    private void ScheduleDeferredAmdSmu(string trigger, int delayMs, Func<CancellationToken, Task> executeAsync)
    {
        CancellationToken token;
        CancellationTokenSource? previousCts;
        var effectiveDelayMs = Math.Max(0, delayMs);

        lock (_smuReapplyGate)
        {
            if (IsDisposed || _stopToken.IsCancellationRequested)
                return;

            var suppressMs = Math.Max(PowerModeSmuPollingSuppressMsForTest, effectiveDelayMs + 700);
            if (suppressMs > 0)
                PawnIo.SuppressSmuPollingFor(TimeSpan.FromMilliseconds(suppressMs));

            var gen = Interlocked.Increment(ref _smuApplyGeneration);
            previousCts = _smuReapplyCts;
            var nextCts = CancellationTokenSource.CreateLinkedTokenSource(_stopToken);
            _smuReapplyCts = nextCts;
            token = nextCts.Token;

            _pendingSmuApplyTask = Task.Run(async () =>
            {
                try
                {
                    if (token.IsCancellationRequested || IsDisposed || Interlocked.Read(ref _smuApplyGeneration) != gen)
                        return;

                    if (effectiveDelayMs > 0)
                        await Task.Delay(effectiveDelayMs, token).ConfigureAwait(false);

                    if (token.IsCancellationRequested || IsDisposed || Interlocked.Read(ref _smuApplyGeneration) != gen)
                        return;

                    TimeSpan? minExtension = PowerModeSmuPollingSuppressMsForTest > 0
                        ? TimeSpan.FromMilliseconds(PowerModeSmuPollingSuppressMsForTest)
                        : null;
                    using var _ = PawnIo.BeginSmuPollingSuppressionScope(minExtension);

                    await executeAsync(token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
                {
                }
                catch (Exception ex)
                {
                    Logger.Warn($"Engine: deferred AMD SMU apply failed (trigger={trigger}).", ex);
                }
                finally
                {
                    lock (_smuReapplyGate)
                    {
                        if (ReferenceEquals(_smuReapplyCts, nextCts))
                            _smuReapplyCts = null;
                    }
                    nextCts.Dispose();
                }
            });
        }

        if (previousCts != null)
        {
            try { previousCts.Cancel(); }
            catch (ObjectDisposedException) { }
            catch { }
        }
    }

    private void ScheduleDeferredAmdSmuReapply(PowerProfile profile, bool onBattery, string trigger, int delayMs)
    {
        ScheduleDeferredAmdSmu(trigger, delayMs, async token =>
        {
            if (ReapplyAmdSmuOverrideForTest != null)
            {
                await ReapplyAmdSmuOverrideForTest(profile, onBattery, trigger, token).ConfigureAwait(false);
                return;
            }

            await AmdRyzenSmuManager.ReapplyIfManagedAsync(profile, onBattery, trigger, token).ConfigureAwait(false);
        });
    }

    private void ApplyTargetFanModeState(AppFanMode mode, bool persistToSettings, bool resetHardwareOverrideState = false)
    {
        CurrentFanMode = mode;
        _customMissingCpuTicks = 0;
        _customSensorFaultAutoOverride = false;
        _antiThrottle.Reset();
        _lastAppliedAntiThrottleSpeeds = null;
        _autoFanReassertFailures = 0;
        if (resetHardwareOverrideState)
        {
            _antiThrottleOverridingAuto = false;
            _pendingAutoFanReassert = false;
        }
        if (mode != AppFanMode.Auto)
            Interlocked.Exchange(ref _lastFanAutoGraceTickMs, long.MinValue);
        if (persistToSettings)
            SettingsManager.Save(FanModeKey, (int)mode);

        if (mode != AppFanMode.Custom)
        {
            _cpuRamp.Reset();
            _gpuRamp.Reset();
            _lastCurveApplyUtc = DateTime.MinValue;
        }
    }

    private void ConsumeResumeResetLocked()
    {
        if (Interlocked.Exchange(ref _resumeResetPending, 0) == 0)
            return;

        _cpuRamp.Reset();
        _gpuRamp.Reset();
        _antiThrottle.Reset();
        _lastAppliedAntiThrottleSpeeds = null;
        _antiThrottleOverridingAuto = false;
        _pendingAutoFanReassert = false;
        _autoFanReassertFailures = 0;
        Interlocked.Exchange(ref _lastFanAutoGraceTickMs, long.MinValue);
        _customMissingCpuTicks = 0;
        _customSensorFaultAutoOverride = false;
        _lastCurveApplyUtc = DateTime.MinValue;
    }

    private async Task ApplyPowerModeAuxiliaryHardwareLockedAsync(PowerProfile clamped, string trigger)
    {
        if (HasNvidiaGpu)
        {
            WhisperModeEnabled = ShouldEnableWhisperMode(clamped, HasNvidiaGpu);
            SettingsManager.Save(WhisperModeKey, WhisperModeEnabled ? 1 : 0);
            try { WhisperMode.Apply(WhisperModeEnabled); }
            catch (Exception ex) { Logger.Warn("Engine: WhisperMode apply failed.", ex); }
        }
        else
        {
            WhisperModeEnabled = false;
        }

        await CpuPowerManager.ApplyProfileLimitsAsync(clamped, IsAcPower).ConfigureAwait(false);
        if (IsIntelCpu)
            CpuPowerCap.Reassert(clamped, CpuPowerCap.TuningProfile(), modeChanged: true);

        if (_gpuManager != null)
        {
            await _gpuManager.ApplyPowerProfileOcAsync(
                clamped,
                allowStockReset: _gpuManager.HasOwnedOffsets(),
                source: trigger).ConfigureAwait(false);
            GpuThermalTarget.Reassert(clamped);
            GpuClockLimit.Reassert(clamped);
        }
    }

    private async Task<bool> SetPowerModeCoreAsync(
        PowerProfile requested,
        bool showOsd,
        string trigger,
        bool notifyStateChanged,
        AppFanMode? targetFanMode = null,
        bool deferAmdSmuReapply = false,
        PowerProfile? expectedCurrentProfile = null,
        bool? expectedAcPower = null,
        bool abortIfPowerSourceTransitioning = false)
    {
        if (_previewMode && !SkipHostSideEffectsForTest)
        {
            if (IsDisposed || _stopToken.IsCancellationRequested) return false;
            if (abortIfPowerSourceTransitioning && Volatile.Read(ref _powerSourceTransitionDepth) > 0) return false;
            if (expectedAcPower is { } previewExpectedAc && IsAcPower != previewExpectedAc) return false;
            if (expectedCurrentProfile is { } previewExpectedProfile && CurrentProfile != previewExpectedProfile) return false;

            var previewAllowed = GetAllowedModes(IsAcPower);
            var previewClamped = previewAllowed.Contains(requested)
                ? requested
                : (previewAllowed.Contains(PowerProfile.Balanced) ? PowerProfile.Balanced : PowerProfile.Quiet);
            CurrentProfile = previewClamped;
            if (targetFanMode is { } previewFan && previewFan != AppFanMode.Leave)
                ApplyTargetFanModeState(previewFan, persistToSettings: false, resetHardwareOverrideState: true);
            if (!HasNvidiaGpu) WhisperModeEnabled = false;
            if (notifyStateChanged) StateChanged?.Invoke();
            if (showOsd) ModeOsdRequested?.Invoke(previewClamped, null);
            return true;
        }

        var clamped = SkipHostSideEffectsForTest
            ? requested
            : AcerWmiManager.ClampModeForSource(requested, IsAcPower);

        try
        {
            await _powerGate.WaitAsync(_stopToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }

        bool modeApplied = false;
        bool canceled = false;
        bool onBattery = !IsAcPower;
        try
        {
            if (IsDisposed || _stopToken.IsCancellationRequested) return false;
            if (abortIfPowerSourceTransitioning && Volatile.Read(ref _powerSourceTransitionDepth) > 0) return false;
            if (expectedAcPower is { } expectedAc && IsAcPower != expectedAc) return false;
            if (expectedCurrentProfile is { } expectedProfile && CurrentProfile != expectedProfile) return false;

            onBattery = !IsAcPower;
            PowerProfile previousProfile = CurrentProfile;

            // Always release any active Anti-Throttle fan override back to Auto cleanly BEFORE
            // switching EC power mode so firmware never inherits a latched custom fan override.
            if (_antiThrottleOverridingAuto || _pendingAutoFanReassert)
            {
                _antiThrottle.Reset();
                _lastAppliedAntiThrottleSpeeds = null;
                _autoFanReassertFailures = 0;
                bool released = await SetFansHardwareAsync(FanProfile.Auto, settleDelayMs: 0, _stopToken).ConfigureAwait(false);
                LogFanStateTransition(
                    AppFanMode.Auto,
                    antiThrottleActive: false,
                    fansLocked: AcerWmiManager.FansLockedForMode(previousProfile),
                    previousProfile,
                    trigger: $"anti-throttle:pre-mode-release:{trigger}",
                    writeSucceeded: released,
                    isTick: false);
                if (released)
                {
                    _antiThrottleOverridingAuto = false;
                    _pendingAutoFanReassert = false;
                }
                else
                {
                    _pendingAutoFanReassert = true;
                }
            }

            CurrentProfile = clamped;
            _hasSavedPowerProfile = true;
            if (!SkipHostSideEffectsForTest)
                SettingsManager.Save("LastPowerProfile", (int)clamped);

            if (targetFanMode is { } resolvedFan && resolvedFan != AppFanMode.Leave)
                ApplyTargetFanModeState(resolvedFan, persistToSettings: !SkipHostSideEffectsForTest, resetHardwareOverrideState: false);

            SuppressSmuPollingBeforeEcSwitch();
            await SetPowerModeHardwareAsync(clamped).ConfigureAwait(false);
            Interlocked.Exchange(ref _lastEcModeSwitchTickMs, CurrentMonotonicMs());
            modeApplied = true;

            await ApplyEffectiveFanModeLockedAsync(
                clamped,
                trigger,
                settleDelayMs: IsSimulationMode ? 0 : PowerModeFanSettleMs).ConfigureAwait(false);

            if (!SkipHostSideEffectsForTest)
                await ApplyPowerModeAuxiliaryHardwareLockedAsync(clamped, trigger).ConfigureAwait(false);

            Logger.Info($"Engine: mode switched to {clamped} (trigger={trigger}, ac={IsAcPower}).");
        }
        catch (OperationCanceledException)
        {
            canceled = true;
            return false;
        }
        catch (Exception ex)
        {
            Logger.Warn($"Engine: failed to set power mode {clamped}.", ex);
        }
        finally
        {
            try
            {
                if (modeApplied)
                    Interlocked.Exchange(ref _lastEcModeSwitchTickMs, CurrentMonotonicMs());
                if (modeApplied && !canceled && !deferAmdSmuReapply && !IsDisposed && !_stopToken.IsCancellationRequested && ShouldScheduleAmdSmu())
                    ScheduleDeferredAmdSmuReapply(clamped, onBattery, trigger, delayMs: PowerModeSmuSettleMsForTest);
            }
            finally
            {
                _powerGate.Release();
            }
        }

        if (!SkipHostSideEffectsForTest)
            SchedulePostModeLighting(clamped);
        if (notifyStateChanged) StateChanged?.Invoke();
        if (showOsd && OsdToastsEnabled)
            ModeOsdRequested?.Invoke(clamped, null);
        return true;
    }

    public async Task CyclePowerModeAsync()
    {
        var choices = _previewMode ? GetAllowedModes(IsAcPower) : AcerWmiManager.AllowedProfileChoices(IsAcPower);
        if (choices.Count == 0) return;

        int idx = -1;
        for (int i = 0; i < choices.Count; i++)
        {
            if (choices[i] == CurrentProfile) { idx = i; break; }
        }
        var next = choices[(idx + 1) % choices.Count];
        await SetPowerModeAsync(next, showOsd: true, trigger: "cycle").ConfigureAwait(false);
    }

    public Task SetFanModeAsync(AppFanMode mode) =>
        SetFanModeCoreAsync(mode, notifyStateChanged: true, trigger: "user");

    private async Task SetFanModeCoreAsync(AppFanMode mode, bool notifyStateChanged, string trigger = "user")
    {
        if (_previewMode && !SkipHostSideEffectsForTest)
        {
            if (IsDisposed || _stopToken.IsCancellationRequested) return;
            ApplyTargetFanModeState(mode, persistToSettings: true, resetHardwareOverrideState: true);
            if (mode == AppFanMode.Auto)
                Interlocked.Exchange(ref _lastFanAutoGraceTickMs, CurrentMonotonicMs());
            if (notifyStateChanged) StateChanged?.Invoke();
            return;
        }

        try
        {
            await _powerGate.WaitAsync(_stopToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            if (IsDisposed || _stopToken.IsCancellationRequested) return;
            ApplyTargetFanModeState(mode, persistToSettings: !SkipHostSideEffectsForTest, resetHardwareOverrideState: false);
            if (mode == AppFanMode.Auto)
                Interlocked.Exchange(ref _lastFanAutoGraceTickMs, CurrentMonotonicMs());
            await ApplyEffectiveFanModeLockedAsync(CurrentProfile, trigger, settleDelayMs: 0).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            Logger.Warn($"Engine: SetFanModeAsync({mode}) failed.", ex);
        }
        finally
        {
            _powerGate.Release();
        }

        if (notifyStateChanged) StateChanged?.Invoke();
    }

    public void SetFanRampPreset(string preset)
    {
        var normalized = NormalizeFanRampPreset(preset);
        lock (_curveCacheGate)
        {
            _fanRampPreset = normalized;
        }
        SettingsManager.Save(FanRampPresetKey, normalized);
        StateChanged?.Invoke();
    }

    private static string NormalizeFanRampPreset(string? preset)
    {
        if (string.IsNullOrWhiteSpace(preset)) return FanRamp.Balanced;
        foreach (var option in FanRamp.Options)
        {
            if (string.Equals(option, preset.Trim(), StringComparison.OrdinalIgnoreCase))
                return option;
        }
        return FanRamp.Balanced;
    }

    public List<FanPoint> GetCpuCurve(PowerProfile profile)
    {
        lock (_curveCacheGate)
        {
            if (!_cpuCurveCache.TryGetValue(profile, out var cached))
            {
                cached = FanCurveHelper.LoadCurveFromRegistry($"CpuCurve_{profile}", FanCurveHelper.GetDefaultCpuCurve(profile));
                _cpuCurveCache[profile] = cached;
            }
            return new List<FanPoint>(cached);
        }
    }

    public List<FanPoint> GetGpuCurve(PowerProfile profile)
    {
        lock (_curveCacheGate)
        {
            if (!_gpuCurveCache.TryGetValue(profile, out var cached))
            {
                cached = FanCurveHelper.LoadCurveFromRegistry($"GpuCurve_{profile}", FanCurveHelper.GetDefaultGpuCurve(profile));
                _gpuCurveCache[profile] = cached;
            }
            return new List<FanPoint>(cached);
        }
    }

    public async Task SaveAndApplyCurvesAsync(PowerProfile profile, IReadOnlyList<FanPoint> cpu, IReadOnlyList<FanPoint> gpu, bool activateCustom)
    {
        FanCurveHelper.SaveCurveToRegistry($"CpuCurve_{profile}", cpu);
        FanCurveHelper.SaveCurveToRegistry($"GpuCurve_{profile}", gpu);
        var normalizedCpu = FanCurveHelper.ParseCurve(FanCurveHelper.SerializeCurve(cpu), FanCurveHelper.GetDefaultCpuCurve(profile));
        var normalizedGpu = FanCurveHelper.ParseCurve(FanCurveHelper.SerializeCurve(gpu), FanCurveHelper.GetDefaultGpuCurve(profile));
        lock (_curveCacheGate)
        {
            _cpuCurveCache[profile] = normalizedCpu;
            _gpuCurveCache[profile] = normalizedGpu;
        }

        if (activateCustom)
        {
            await SetFanModeCoreAsync(AppFanMode.Custom, notifyStateChanged: true, trigger: "curve:apply").ConfigureAwait(false);
            return;
        }
        else if (CurrentFanMode == AppFanMode.Custom && profile == CurrentProfile && (!_previewMode || SkipHostSideEffectsForTest))
        {
            try
            {
                await _powerGate.WaitAsync(_stopToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            try
            {
                if (IsDisposed ||
                    _stopToken.IsCancellationRequested ||
                    CurrentFanMode != AppFanMode.Custom ||
                    profile != CurrentProfile ||
                    AcerWmiManager.FansLockedForMode(profile))
                {
                    return;
                }
                await ApplyCustomCurveForCurrentTempsAsync(profile, trigger: "curve:save", settleDelayMs: 0, isTick: false, ct: _stopToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return; }
            finally { _powerGate.Release(); }
        }
        StateChanged?.Invoke();
    }

    private Task SetPowerModeHardwareAsync(PowerProfile profile) =>
        SetPowerModeOverrideForTest != null
            ? SetPowerModeOverrideForTest(profile)
            : AcerWmiManager.SetPowerModeAsync(profile);

    private Task<bool> SetFansHardwareAsync(FanProfile profile, int settleDelayMs = 0, CancellationToken ct = default) =>
        SetFansWithSettleOverrideForTest != null
            ? SetFansWithSettleOverrideForTest(profile, settleDelayMs, ct)
            : SetFansOverrideForTest != null
                ? SetFansOverrideForTest(profile)
                : AcerWmiManager.SetFansAsync(profile, settleDelayMs, ct);

    private Task<bool> SetCustomFansHardwareAsync(int cpuPct, int gpuPct, int settleDelayMs = 0, CancellationToken ct = default) =>
        SetCustomFansWithSettleOverrideForTest != null
            ? SetCustomFansWithSettleOverrideForTest(cpuPct, gpuPct, settleDelayMs, ct)
            : SetCustomFansOverrideForTest != null
                ? SetCustomFansOverrideForTest(cpuPct, gpuPct)
                : AcerWmiManager.SetCustomFansAsync(cpuPct, gpuPct, settleDelayMs, ct);

    private void LogFanStateTransition(
        AppFanMode effectiveMode,
        bool antiThrottleActive,
        bool fansLocked,
        PowerProfile profile,
        string trigger,
        bool writeSucceeded,
        bool isTick)
    {
        string? warnMsg = null;
        string? infoMsg = null;

        lock (_fanLogGate)
        {
            if (!writeSucceeded)
            {
                if (!isTick || !_fanWriteFailureLogged)
                {
                    if (isTick)
                        _fanWriteFailureLogged = true;
                    warnMsg =
                        $"Engine: fan write failed (effective={effectiveMode}, profile={profile}, " +
                        $"locked={fansLocked}, antiThrottle={antiThrottleActive}, trigger={trigger}).";
                }
            }
            else
            {
                _fanWriteFailureLogged = false;
                var nextState = (effectiveMode, antiThrottleActive, fansLocked);
                if (_lastLoggedFanState != nextState)
                {
                    _lastLoggedFanState = nextState;
                    infoMsg =
                        $"Engine: fan state -> {effectiveMode} (profile={profile}, " +
                        $"locked={fansLocked}, antiThrottle={antiThrottleActive}, trigger={trigger}).";
                }
            }
        }

        if (warnMsg != null)
            Logger.Warn(warnMsg);
        else if (infoMsg != null)
            Logger.Info(infoMsg);
    }

    private async Task ApplyEffectiveFanModeLockedAsync(PowerProfile profile, string trigger = "user", int settleDelayMs = 0)
    {
        ConsumeResumeResetLocked();
        _autoFanReassertFailures = 0;
        _lastAppliedAntiThrottleSpeeds = null;
        if (AcerWmiManager.FansLockedForMode(profile))
        {
            _cpuRamp.Reset();
            _gpuRamp.Reset();
            _lastCurveApplyUtc = DateTime.MinValue;
            _customMissingCpuTicks = 0;
            _customSensorFaultAutoOverride = false;
            _antiThrottle.Reset();
            _pendingAutoFanReassert = true;
            bool ok = await SetFansHardwareAsync(FanProfile.Auto, settleDelayMs, _stopToken).ConfigureAwait(false);
            if (ok)
            {
                _antiThrottleOverridingAuto = false;
                _pendingAutoFanReassert = false;
            }
            LogFanStateTransition(AppFanMode.Auto, antiThrottleActive: false, fansLocked: true, profile, trigger, ok, isTick: false);
            return;
        }

        switch (CurrentFanMode)
        {
            case AppFanMode.Auto:
            {
                _customMissingCpuTicks = 0;
                _customSensorFaultAutoOverride = false;
                _antiThrottle.Reset();
                _pendingAutoFanReassert = true;
                bool ok = await SetFansHardwareAsync(FanProfile.Auto, settleDelayMs, _stopToken).ConfigureAwait(false);
                if (ok)
                {
                    _antiThrottleOverridingAuto = false;
                    _pendingAutoFanReassert = false;
                }
                LogFanStateTransition(AppFanMode.Auto, antiThrottleActive: false, fansLocked: false, profile, trigger, ok, isTick: false);
                break;
            }
            case AppFanMode.Max:
            {
                _customMissingCpuTicks = 0;
                _customSensorFaultAutoOverride = false;
                _antiThrottle.Reset();
                _antiThrottleOverridingAuto = false;
                _pendingAutoFanReassert = false;
                bool ok = await SetFansHardwareAsync(FanProfile.Max, settleDelayMs, _stopToken).ConfigureAwait(false);
                LogFanStateTransition(AppFanMode.Max, antiThrottleActive: false, fansLocked: false, profile, trigger, ok, isTick: false);
                break;
            }
            case AppFanMode.Custom:
                _antiThrottleOverridingAuto = false;
                _pendingAutoFanReassert = false;
                await ApplyCustomCurveForCurrentTempsAsync(profile, trigger, settleDelayMs, isTick: false, ct: _stopToken).ConfigureAwait(false);
                break;
        }
    }

    private async Task ApplyCustomCurveForCurrentTempsAsync(
        PowerProfile? profileOverride = null,
        string trigger = "tick",
        int settleDelayMs = 0,
        bool isTick = true,
        CancellationToken ct = default)
    {
        var effectiveCt = ct.CanBeCanceled ? ct : _stopToken;
        if (IsDisposed || effectiveCt.IsCancellationRequested) return;
        ConsumeResumeResetLocked();
        var profile = profileOverride ?? CurrentProfile;
        if (AcerWmiManager.FansLockedForMode(profile)) return;

        int rawCpuTemp = Telemetry.CpuTempC;
        if (rawCpuTemp is <= 0 or > 150)
        {
            _customMissingCpuTicks++;
            if (AntiThrottleEnabled)
            {
                double gpuForAt = Telemetry.GpuSleepingD3 ? 0 : Telemetry.GpuTempC;
                var at = _antiThrottle.Evaluate(rawCpuTemp, gpuForAt, AntiThrottleThresholdC);
                if (at.HoldPrevious && _customMissingCpuTicks < AntiThrottleController.MaxMissingSensorTicks)
                    return;
            }

            if (_customMissingCpuTicks < AntiThrottleController.MaxMissingSensorTicks)
            {
                // Hold previous fan speeds across transient 1-2 tick CPU sensor dropouts.
                return;
            }

            bool wasOverridden = _customSensorFaultAutoOverride;
            _customSensorFaultAutoOverride = true;
            _cpuRamp.Reset();
            _gpuRamp.Reset();
            _lastCurveApplyUtc = DateTime.MinValue;
            _antiThrottle.Reset();
            _lastAppliedAntiThrottleSpeeds = null;
            _antiThrottleOverridingAuto = false;

            if (!wasOverridden)
            {
                Logger.Warn(
                    $"Engine: Custom fan mode CPU sensor fault (cpuTemp={rawCpuTemp}C for {_customMissingCpuTicks} ticks); " +
                    "switching hardware fans to Auto failsafe while preserving Custom mode setting.");
                _autoFanReassertFailures = 0;
                _pendingAutoFanReassert = true;
                bool autoOk = await SetFansHardwareAsync(FanProfile.Auto, settleDelayMs, effectiveCt).ConfigureAwait(false);
                if (autoOk)
                    _pendingAutoFanReassert = false;
                LogFanStateTransition(AppFanMode.Auto, antiThrottleActive: false, fansLocked: false, profile, trigger: "sensor-fault", autoOk, isTick);
            }
            return;
        }

        _customMissingCpuTicks = 0;
        _customSensorFaultAutoOverride = false;
        _pendingAutoFanReassert = false;
        _autoFanReassertFailures = 0;

        var cpuCurve = GetCpuCurve(profile);
        var gpuCurve = GetGpuCurve(profile);

        int cpuTarget = FanCurveHelper.InterpolateSpeed(cpuCurve, rawCpuTemp);

        int gpuTemp;
        int gpuTarget;
        double gpuForAntiThrottle;
        if (Telemetry.GpuTempC is > 0 and <= 150)
        {
            gpuTemp = Telemetry.GpuTempC;
            gpuTarget = FanCurveHelper.InterpolateSpeed(gpuCurve, gpuTemp);
            gpuForAntiThrottle = Telemetry.GpuSleepingD3 ? 0 : gpuTemp;
        }
        else if (Telemetry.GpuSleepingD3)
        {
            // Sleeping dGPU in D3 reports 0 C; use calm curve baseline and never treat as sensor fault.
            gpuTemp = 45;
            gpuTarget = FanCurveHelper.InterpolateSpeed(gpuCurve, gpuTemp);
            gpuForAntiThrottle = 0;
        }
        else
        {
            // Awake dGPU with transient invalid reading: hold previous GPU speed if established.
            gpuTemp = 45;
            gpuTarget = _gpuRamp.Applied > 0
                ? _gpuRamp.Applied
                : FanCurveHelper.InterpolateSpeed(gpuCurve, gpuTemp);
            gpuForAntiThrottle = 0;
        }

        bool antiThrottleBoosting = false;
        if (AntiThrottleEnabled)
        {
            if (IsInAntiThrottleGraceWindow())
            {
                _antiThrottle.Reset();
            }
            else
            {
                var at = _antiThrottle.Evaluate(rawCpuTemp, gpuForAntiThrottle, AntiThrottleThresholdC);
                if (at.ShouldOverrideAuto)
                {
                    antiThrottleBoosting = true;
                    cpuTarget = Math.Max(cpuTarget, at.CpuBoostPercent);
                    gpuTarget = Math.Max(gpuTarget, at.GpuBoostPercent);
                }
            }
        }

        int rate = FanRamp.PerSecondFor(FanRampPreset);
        var now = DateTime.UtcNow;
        var elapsed = ClampCurveElapsed(now, _lastCurveApplyUtc);
        _lastCurveApplyUtc = now;
        cpuTarget = _cpuRamp.Next(cpuTarget, rawCpuTemp, rate, elapsed, FanRamp.Hold, now);
        gpuTarget = _gpuRamp.Next(gpuTarget, gpuTemp, rate, elapsed, FanRamp.Hold, now);

        cpuTarget = FanSafety.ApplyThermalFloor(cpuTarget, rawCpuTemp);
        gpuTarget = FanSafety.Clamp(gpuTarget);

        bool ok = await SetCustomFansHardwareAsync(
            cpuTarget,
            gpuTarget,
            settleDelayMs,
            effectiveCt).ConfigureAwait(false);
        LogFanStateTransition(AppFanMode.Custom, antiThrottleActive: antiThrottleBoosting, fansLocked: false, profile, trigger, ok, isTick);
    }

    public async Task<GpuMuxResult> SetGpuMuxAsync(GpuMuxMode mode)
    {
        if (_previewMode)
        {
            CurrentMuxMode = mode;
            StateChanged?.Invoke();
            return new GpuMuxResult(true, Loc.Get("NH_MuxRebootPrompt"), mode);
        }

        var result = await GpuMux.ApplyAsync(mode).ConfigureAwait(false);
        if (result.Ok && result.Stored.HasValue)
        {
            CurrentMuxMode = result.Stored.Value;
            StateChanged?.Invoke();
        }
        return result;
    }

    public void SetWhisperMode(bool enable)
    {
        if (!HasNvidiaGpu)
        {
            WhisperModeEnabled = false;
            StateChanged?.Invoke();
            return;
        }

        WhisperModeEnabled = enable;
        SettingsManager.Save(WhisperModeKey, enable ? 1 : 0);
        if (!_previewMode)
        {
            try { WhisperMode.Apply(enable); }
            catch (Exception ex) { Logger.Warn("Engine: WhisperMode apply failed.", ex); }
        }
        StateChanged?.Invoke();
    }

    public void SetRefreshAuto()
    {
        CurrentRefreshMode = RefreshMode.Auto;
        if (!_previewMode)
        {
            DisplayManager.SetAuto();
            DisplayManager.Apply(IsAcPower);
            CurrentRefreshHz = DisplayManager.GetCurrentRefreshRate();
        }
        else
        {
            CurrentRefreshHz = IsAcPower ? 165 : 60;
        }
        StateChanged?.Invoke();
    }

    public void SetRefreshFixed(int hz)
    {
        CurrentRefreshMode = RefreshMode.Fixed;
        CurrentRefreshHz = hz;
        if (!_previewMode)
        {
            DisplayManager.SetFixedRate(hz);
            DisplayManager.Apply(IsAcPower);
            CurrentRefreshHz = DisplayManager.GetCurrentRefreshRate();
        }
        StateChanged?.Invoke();
    }

    public void SetLcdOverdrive(bool enable)
    {
        if (!LcdOverdriveSupported)
            return;

        bool ok = SetLcdOverdriveOverrideForTest != null
            ? SetLcdOverdriveOverrideForTest(enable)
            : _previewMode || AcerWmiManager.SetLcdOverdrive(enable);

        if (!ok)
        {
            Logger.Warn($"Engine: SetLcdOverdrive({enable}) failed or was refused by firmware; keeping LcdOverdriveEnabled={LcdOverdriveEnabled}.");
            return;
        }

        LcdOverdriveEnabled = enable;
        StateChanged?.Invoke();
    }

    public void SetKeyboardBrightness(int pct)
    {
        bool routeToWmiRgb = SetWmiRgbBrightnessOverrideForTest != null ||
            (!_previewMode && IsRgbKeyboard && (IsWmiRgbKeyboard || (!AcerKeyboard.IsAvailable() && WmiKeyboard.IsAvailable())));
        if (routeToWmiRgb)
        {
            SetRgbBrightness(pct);
            return;
        }

        CancelPendingPostModeLighting();
        int snapped = AcerWmiManager.NearestKeyboardBrightness(pct);
        KeyboardBrightness = snapped;
        SaveSetting(KeyboardBrightnessKey, snapped);
        if (!_previewMode)
            AcerWmiManager.SetKeyboardBrightness(snapped, verify: false);
        StateChanged?.Invoke();
    }

    public void SetRgbBrightness(int pct)
    {
        CancelPendingPostModeLighting();

        bool previousWasZero = RgbBrightness == 0;
        int clamped = Math.Clamp(pct, 0, 100);
        RgbBrightness = clamped;
        KeyboardBrightness = AcerWmiManager.NearestKeyboardBrightness(clamped);
        SaveSetting(RgbBrightnessKey, clamped);
        SaveSetting(KeyboardBrightnessKey, KeyboardBrightness);

        var effectColor = new KeyboardColor(CurrentRgbColor.R, CurrentRgbColor.G, CurrentRgbColor.B);
        var zoneColors = RgbPerZoneMode
            ? ToKeyboardColors(CurrentRgbZoneColors)
            : new[] { effectColor, effectColor, effectColor, effectColor };

        if (SetWmiRgbBrightnessOverrideForTest != null)
        {
            SetWmiRgbBrightnessOverrideForTest(clamped, CurrentRgbEffect, zoneColors, effectColor);
        }
        else if (!_previewMode && IsRgbKeyboard)
        {
            if (IsWmiRgbKeyboard || (!AcerKeyboard.IsAvailable() && WmiKeyboard.IsAvailable()))
            {
                WmiKeyboard.SetBrightness(
                    clamped,
                    CurrentRgbEffect,
                    zoneColors,
                    effectColor,
                    previousWasZero: previousWasZero);
            }
            else if (CurrentRgbEffect == KeyboardEffect.Static || !RgbEffectsWritable)
            {
                ApplyRgbZoneColorsHardware(zoneColors, clamped);
            }
            else
            {
                ApplyRgbEffectHardware(CurrentRgbEffect, clamped, speed: 5, leftwards: false, effectColor);
            }
        }
        else if (SetRgbZoneColorsOverrideForTest != null || SetRgbEffectOverrideForTest != null)
        {
            if (CurrentRgbEffect == KeyboardEffect.Static || !RgbEffectsWritable)
                ApplyRgbZoneColorsHardware(zoneColors, clamped);
            else
                ApplyRgbEffectHardware(CurrentRgbEffect, clamped, speed: 5, leftwards: false, effectColor);
        }

        StateChanged?.Invoke();
    }

    public bool SetKeyboardAutoOff(bool enable)
    {
        if (!IsKeyboardAutoOffAvailable)
            return false;

        bool previous = KeyboardAutoOff;
        if (_previewMode && SetKeyboardAutoOffOverrideForTest == null)
        {
            KeyboardAutoOff = enable;
            _hasSavedKeyboardAutoOff = true;
            SaveSetting(KeyboardAutoOffKey, enable ? 1 : 0);
            StateChanged?.Invoke();
            return true;
        }

        int? liveBrightness = null;
        KeyboardAutoOffWriteStatus status;
        if (SetKeyboardAutoOffOverrideForTest != null)
        {
            status = SetKeyboardAutoOffOverrideForTest(enable, null);
            if (status == KeyboardAutoOffWriteStatus.Applied && GetKeyboardBacklightStateOverrideForTest != null)
            {
                var live = GetKeyboardBacklightStateOverrideForTest();
                if (live.HasValue)
                    liveBrightness = live.Value.Brightness;
            }
        }
        else
        {
            status = AcerWmiManager.SetKeyboardAutoOffDetailed(enable, brightness: null, out liveBrightness);
        }

        if (status == KeyboardAutoOffWriteStatus.Applied)
        {
            KeyboardAutoOff = enable;
            _hasSavedKeyboardAutoOff = true;
            if (liveBrightness.HasValue)
                KeyboardBrightness = AcerWmiManager.NearestKeyboardBrightness(liveBrightness.Value);
            SaveSetting(KeyboardAutoOffKey, enable ? 1 : 0);
            StateChanged?.Invoke();
            return true;
        }

        if (status == KeyboardAutoOffWriteStatus.FirmwareRefused)
        {
            KeyboardAutoOff = previous;
            KeyboardAutoOffRefused = true;
            SaveSetting(KeyboardTimeoutRefusedKey, 1);
            Logger.Warn($"Keyboard: 30s backlight auto-off refused by firmware (requested={enable}); latching KbTimeoutRefused=1.");
            StateChanged?.Invoke();
            return false;
        }

        KeyboardAutoOff = previous;
        Logger.Warn($"Keyboard: 30s backlight auto-off transport unavailable (requested={enable}).");
        StateChanged?.Invoke();
        return false;
    }

    public bool SetRgbKeyboard(KeyboardEffect effect, Color color, int brightness, bool preservePerZone = false)
    {
        CancelPendingPostModeLighting();
        int clamped = Math.Clamp(brightness, 0, 100);
        CurrentRgbEffect = effect;
        CurrentRgbColor = color;
        RgbBrightness = clamped;

        var kc = new KeyboardColor(color.R, color.G, color.B);
        if (!preservePerZone && (effect == KeyboardEffect.Static || !RgbEffectsWritable) && RgbPerZoneMode)
        {
            RgbPerZoneMode = false;
            SaveSetting(RgbPerZoneKey, 0);
        }

        SaveSetting(RgbEffectKey, effect.ToString());
        SaveSetting(RgbColorKey, kc.ToHex());
        SaveSetting(RgbBrightnessKey, clamped);

        bool ok;
        if (effect == KeyboardEffect.Static || !RgbEffectsWritable)
        {
            var zoneColors = preservePerZone && RgbPerZoneMode
                ? ToKeyboardColors(CurrentRgbZoneColors)
                : new[] { kc, kc, kc, kc };
            ok = ApplyRgbZoneColorsHardware(zoneColors, clamped);
        }
        else
        {
            ok = ApplyRgbEffectHardware(effect, clamped, speed: 5, leftwards: false, kc);
        }

        StateChanged?.Invoke();
        return ok;
    }

    public bool SetRgbPerZoneMode(bool perZone)
    {
        CancelPendingPostModeLighting();
        RgbPerZoneMode = perZone;
        SaveSetting(RgbPerZoneKey, perZone ? 1 : 0);

        if (perZone && CurrentRgbEffect != KeyboardEffect.Static)
        {
            CurrentRgbEffect = KeyboardEffect.Static;
            SaveSetting(RgbEffectKey, KeyboardEffect.Static.ToString());
        }

        bool ok;
        if (perZone)
        {
            ok = ApplyRgbZoneColorsHardware(ToKeyboardColors(CurrentRgbZoneColors), RgbBrightness);
        }
        else if (CurrentRgbEffect == KeyboardEffect.Static || !RgbEffectsWritable)
        {
            var kc = new KeyboardColor(CurrentRgbColor.R, CurrentRgbColor.G, CurrentRgbColor.B);
            ok = ApplyRgbZoneColorsHardware(new[] { kc, kc, kc, kc }, RgbBrightness);
        }
        else
        {
            var kc = new KeyboardColor(CurrentRgbColor.R, CurrentRgbColor.G, CurrentRgbColor.B);
            ok = ApplyRgbEffectHardware(CurrentRgbEffect, RgbBrightness, speed: 5, leftwards: false, kc);
        }

        StateChanged?.Invoke();
        return ok;
    }

    public bool SetRgbZoneColor(int zoneIndex, Color color, int? brightness = null)
    {
        if (zoneIndex < 0 || zoneIndex >= AcerKeyboard.DefaultZoneCount)
            return false;

        CancelPendingPostModeLighting();

        if (CurrentRgbZoneColors.Length != AcerKeyboard.DefaultZoneCount)
            CurrentRgbZoneColors = NormalizeZoneColors(CurrentRgbZoneColors, CurrentRgbColor);

        CurrentRgbZoneColors[zoneIndex] = color;
        RgbPerZoneMode = true;
        CurrentRgbEffect = KeyboardEffect.Static;
        RgbBrightness = Math.Clamp(brightness ?? RgbBrightness, 0, 100);

        var kc = new KeyboardColor(color.R, color.G, color.B);
        SaveSetting(RgbZoneKey(zoneIndex + 1), kc.ToHex());
        SaveSetting(RgbPerZoneKey, 1);
        SaveSetting(RgbEffectKey, KeyboardEffect.Static.ToString());
        SaveSetting(RgbBrightnessKey, RgbBrightness);

        bool ok = ApplyRgbZoneColorsHardware(ToKeyboardColors(CurrentRgbZoneColors), RgbBrightness);
        StateChanged?.Invoke();
        return ok;
    }

    private void SaveSetting(string key, object value)
    {
        if (SaveSettingOverrideForTest != null)
        {
            SaveSettingOverrideForTest(key, value);
            return;
        }

        if (!SkipHostSideEffectsForTest)
            SettingsManager.TrySave(key, value);
    }

    private bool ApplyRgbZoneColorsHardware(IReadOnlyList<KeyboardColor> colors, int brightness)
    {
        if (SetRgbZoneColorsOverrideForTest != null)
            return SetRgbZoneColorsOverrideForTest(colors, brightness);

        if (_previewMode || !IsRgbKeyboard)
            return true;

        return KeyboardLighting.SetZoneColors(colors, brightness);
    }

    private bool ApplyRgbEffectHardware(KeyboardEffect effect, int brightness, int speed, bool leftwards, KeyboardColor color)
    {
        if (SetRgbEffectOverrideForTest != null)
            return SetRgbEffectOverrideForTest(effect, brightness, speed, leftwards, color);

        if (_previewMode || !IsRgbKeyboard)
            return true;

        return KeyboardLighting.SetEffect(effect, brightness, speed, leftwards, color);
    }

    private static Color[] CreateUniformZoneColors(Color color)
    {
        var zones = new Color[AcerKeyboard.DefaultZoneCount];
        Array.Fill(zones, color);
        return zones;
    }

    private static Color[] NormalizeZoneColors(Color[]? source, Color fallback)
    {
        var zones = new Color[AcerKeyboard.DefaultZoneCount];
        for (int i = 0; i < zones.Length; i++)
            zones[i] = source is not null && i < source.Length ? source[i] : fallback;
        return zones;
    }

    private static KeyboardColor[] ToKeyboardColors(IReadOnlyList<Color> colors)
    {
        var result = new KeyboardColor[AcerKeyboard.DefaultZoneCount];
        for (int i = 0; i < result.Length; i++)
        {
            var c = i < colors.Count ? colors[i] : (colors.Count > 0 ? colors[^1] : NTheme.NitroOrangeAccent);
            result[i] = new KeyboardColor(c.R, c.G, c.B);
        }
        return result;
    }

    public async Task<bool> SetCoolBoostAsync(bool enable)
    {
        if (!CoolBoostSupported) return false;
        CoolBoostEnabled = enable;
        _hasSavedCoolBoost = true;
        SettingsManager.Save(CoolBoostKey, enable ? 1 : 0);

        bool ok = true;
        if (!_previewMode)
            ok = await Task.Run(() => AcerWmiManager.SetCoolBoost(enable)).ConfigureAwait(false);

        if (!ok)
        {
            CoolBoostEnabled = !enable;
            SettingsManager.Save(CoolBoostKey, CoolBoostEnabled ? 1 : 0);
        }

        StateChanged?.Invoke();
        return ok;
    }

    internal Task<CpuPowerCap.Result> ApplyIntelPowerCapAsync(PowerProfile profile, int pl1, int pl2)
    {
        SettingsManager.Save("CpuTuningProfile", (int)profile);
        CpuPowerCap.SaveFor(profile, pl1, pl2);

        if (_previewMode)
            return Task.FromResult(new CpuPowerCap.Result(true, $"Intel Preview: PL1 {pl1}W / PL2 {pl2}W"));

        return Task.Run(() => CpuPowerCap.Apply(profile, pl1, pl2));
    }

    internal Task<CpuPowerCap.Result> ResetIntelPowerCapAsync(PowerProfile profile)
    {
        SettingsManager.Save("CpuTuningProfile", (int)profile);
        CpuPowerCap.SaveFor(profile, 0, 0);

        if (_previewMode)
            return Task.FromResult(new CpuPowerCap.Result(true, "Intel Preview: reset to stock."));

        return Task.Run(() => CpuPowerCap.Reset(profile));
    }

    public Task SetDtsPresetAsync(string presetKey) =>
        SetDtsPresetCoreAsync(presetKey, notifyStateChanged: true);

    private async Task SetDtsPresetCoreAsync(string presetKey, bool notifyStateChanged)
    {
        CurrentDtsPreset = presetKey;
        if (_previewMode)
        {
            if (notifyStateChanged) StateChanged?.Invoke();
            return;
        }

        await Task.Run(() =>
        {
            var (applied, msg) = DtsTrueHarmony.Set(presetKey);
            if (applied != null) CurrentDtsPreset = applied.CurrentBase;
            else Logger.Warn($"Engine: DTS preset '{presetKey}' failed: {msg}");
        }).ConfigureAwait(false);

        if (notifyStateChanged) StateChanged?.Invoke();
    }

    private void RefreshCoolBoostSupported()
    {
        if (CoolBoostSupportedOverrideForTest != null)
        {
            CoolBoostSupported = CoolBoostSupportedOverrideForTest();
            return;
        }

        if (!_previewMode)
            CoolBoostSupported = AcerWmiManager.CoolBoostSupported;
    }

    private bool ApplyCoolBoostHardware(bool enable) =>
        SetCoolBoostOverrideForTest != null
            ? SetCoolBoostOverrideForTest(enable)
            : SkipHostSideEffectsForTest
                ? true
                : AcerWmiManager.SetCoolBoost(enable);

    private Task<bool> SetChargeLimitHardwareAsync(bool enable) =>
        SetChargeLimitOverrideForTest != null
            ? SetChargeLimitOverrideForTest(enable)
            : SkipHostSideEffectsForTest
                ? Task.FromResult(true)
                : AcerWmiManager.SetChargeLimitAsync(enable);

    internal bool IsCalibrationActiveForBatteryLimitGuard() =>
        IsCalibrationActiveOverrideForTest != null
            ? IsCalibrationActiveOverrideForTest()
            : BatteryCalibrationManager.IsSessionTracked || Telemetry.CalibrationRunning;

    public async Task<bool> SetBatteryLimit80Async(bool enable)
    {
        if (!BatteryLimit80Supported && (!_previewMode || SetChargeLimitOverrideForTest != null))
            return false;

        bool previous = BatteryLimit80Enabled;
        if (_previewMode && SetChargeLimitOverrideForTest == null)
        {
            BatteryLimit80Enabled = enable;
            _hasSavedBatteryLimit80 = true;
            if (SaveSettingOverrideForTest != null)
                SaveSettingOverrideForTest(BatteryLimit80Key, enable ? 1 : 0);
            else
                SettingsManager.Save(BatteryLimit80Key, enable ? 1 : 0);
            StateChanged?.Invoke();
            return true;
        }

        bool ok;
        try
        {
            ok = await SetChargeLimitHardwareAsync(enable).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.Warn($"Engine: SetBatteryLimit80Async({enable}) failed.", ex);
            ok = false;
        }

        if (ok)
        {
            BatteryLimit80Enabled = enable;
            _hasSavedBatteryLimit80 = true;
            if (SaveSettingOverrideForTest != null)
                SaveSettingOverrideForTest(BatteryLimit80Key, enable ? 1 : 0);
            else
                SettingsManager.Save(BatteryLimit80Key, enable ? 1 : 0);
        }
        else
        {
            BatteryLimit80Enabled = previous;
        }

        StateChanged?.Invoke();
        return ok;
    }

    internal void SetCalibrationTelemetryState(bool running, string? statusText, bool notifyKeepAwake = true)
    {
        lock (_calibrationTelemetryGate)
        {
            Volatile.Write(ref _calibrationStateVersion, _calibrationStateVersion + 1);
            Telemetry = Telemetry with
            {
                CalibrationRunning = running,
                CalibrationStatusText = statusText
            };
        }

        if (notifyKeepAwake)
            KeepAwakeRequested?.Invoke(KeepAwakeEnabled, running);
    }

    public async Task<(bool Ok, string Message)> ToggleBatteryCalibrationAsync()
    {
        if (_previewMode && !BatteryCalibrationManager.HasTestOverrides)
            return (true, "Preview calibration toggled");

        if (Telemetry.CalibrationRunning)
        {
            var res = await BatteryCalibrationManager.StopDetailedAsync().ConfigureAwait(false);
            if (res.ConfirmedStopped)
            {
                SetCalibrationTelemetryState(running: false, statusText: null, notifyKeepAwake: true);
                if (res.Restored80Limit)
                {
                    BatteryLimit80Enabled = true;
                    _hasSavedBatteryLimit80 = true;
                }
                StateChanged?.Invoke();
                return (true, res.Message);
            }

            StateChanged?.Invoke();
            return (false, res.Message);
        }
        else
        {
            var res = await BatteryCalibrationManager.StartAsync().ConfigureAwait(false);
            if (res.Ok)
            {
                SetCalibrationTelemetryState(
                    running: true,
                    statusText: BatteryCalibrationManager.GetLiveProgressText(true),
                    notifyKeepAwake: true);
            }
            StateChanged?.Invoke();
            return res;
        }
    }

    private bool? TryReadHardwareWinLock(Func<bool?>? readerOverride, string source = "winlock")
    {
        try
        {
            if (readerOverride != null)
                return readerOverride();
            if (GetHardwareWinLockOverrideForTest != null)
                return GetHardwareWinLockOverrideForTest();
            if (!SkipHostSideEffectsForTest && !_previewMode)
                return AcerWmiManager.GetHardwareWinLock();
            return null;
        }
        catch (Exception ex)
        {
            Logger.Warn($"Engine: hardware WinLock read failed (source={source}).", ex);
            return null;
        }
    }

    private bool TryWriteHardwareWinLock(bool locked)
    {
        try
        {
            return SetHardwareWinLockOverrideForTest != null
                ? SetHardwareWinLockOverrideForTest(locked)
                : (!_previewMode && !SkipHostSideEffectsForTest && AcerWmiManager.SetHardwareWinLock(locked));
        }
        catch (Exception ex)
        {
            Logger.Warn($"Engine: SetHardwareWinLock({locked}) failed with an exception.", ex);
            return false;
        }
    }

    public void SetWinKeyLock(bool locked, bool showOsd = true)
    {
        string? osdSubtitle;

        lock (_winLockIoGate)
        {
            if (_previewMode && GetHardwareWinLockOverrideForTest == null && SetHardwareWinLockOverrideForTest == null)
            {
                lock (_winLockGate)
                {
                    _softwareWinKeyLocked = locked;
                    _hardwareWinKeyLocked = false;
                    WinKeyLocked = locked;
                }

                _inputEvents.SetWinKeyLocked(locked);
                Logger.Info($"WinLock: software -> {(locked ? "locked" : "unlocked")}");
                osdSubtitle = locked ? Loc.Get("NH_OsdWinLockOn") : Loc.Get("NH_OsdWinLockOff");
            }
            else
            {
                bool? hwSupported;
                bool wasHardwareLocked;
                lock (_winLockGate)
                {
                    hwSupported = _hardwareWinLockSupported;
                    wasHardwareLocked = _hardwareWinKeyLocked;
                }

                if (hwSupported == null && SetHardwareWinLockOverrideForTest == null)
                {
                    var probed = TryReadHardwareWinLock(null, "winlock-probe");
                    lock (_winLockGate)
                    {
                        _hardwareWinLockSupported = probed.HasValue;
                        if (probed.HasValue)
                        {
                            _hardwareWinKeyLocked = probed.Value;
                            wasHardwareLocked = probed.Value;
                        }
                        hwSupported = _hardwareWinLockSupported;
                    }
                }

                bool useHardwarePath = SetHardwareWinLockOverrideForTest != null
                    || hwSupported == true
                    || wasHardwareLocked;

                bool handledByHardware = false;
                osdSubtitle = null;

                if (useHardwarePath)
                {
                    bool hwOk = TryWriteHardwareWinLock(locked);
                    if (hwOk)
                    {
                        bool verified = locked;
                        if (SetHardwareWinLockOverrideForTest == null)
                        {
                            var readback = TryReadHardwareWinLock(null, "winlock-verify");
                            if (readback.HasValue)
                            {
                                if (readback.Value != locked)
                                {
                                    Logger.Warn(
                                        $"WinLock: hardware write({locked}) succeeded but readback returned {readback.Value}.");
                                }
                                verified = readback.Value;
                            }
                        }

                        lock (_winLockGate)
                        {
                            _hardwareWinLockSupported = true;
                            _hardwareWinKeyLocked = verified;
                            _softwareWinKeyLocked = false;
                            WinKeyLocked = verified;
                        }

                        _inputEvents.SetWinKeyLocked(false);
                        Logger.Info($"WinLock: hardware -> {(verified ? "locked" : "unlocked")}");
                        osdSubtitle = verified ? Loc.Get("NH_OsdWinLockOn") : Loc.Get("NH_OsdWinLockOff");
                        handledByHardware = true;
                    }
                    else if (!locked && wasHardwareLocked)
                    {
                        lock (_winLockGate)
                        {
                            _softwareWinKeyLocked = false;
                            WinKeyLocked = true;
                        }

                        _inputEvents.SetWinKeyLocked(false);
                        Logger.Warn("WinLock: hardware -> unlock refused by firmware; keeping WinKeyLocked=True.");
                        osdSubtitle = Loc.Get("NH_OsdWinLockHardwareLocked");
                        handledByHardware = true;
                    }
                }

                if (!handledByHardware)
                {
                    bool nextEffective;
                    bool swLocked;
                    lock (_winLockGate)
                    {
                        _softwareWinKeyLocked = locked;
                        swLocked = _softwareWinKeyLocked;
                        nextEffective = swLocked || _hardwareWinKeyLocked;
                        WinKeyLocked = nextEffective;
                    }

                    _inputEvents.SetWinKeyLocked(swLocked);
                    Logger.Info($"WinLock: software -> {(nextEffective ? "locked" : "unlocked")}");
                    osdSubtitle = nextEffective ? Loc.Get("NH_OsdWinLockOn") : Loc.Get("NH_OsdWinLockOff");
                }
            }
        }

        SafeInvokeStateChanged();
        if (showOsd && OsdToastsEnabled && osdSubtitle != null)
        {
            EmitStatusOsd(Loc.Get("NH_OsdWinLockTitle"), osdSubtitle);
        }
    }

    internal bool RefreshHardwareWinLockReadOnly(string source) =>
        RefreshHardwareWinLockReadOnly(source, readerOverride: null);

    private bool RefreshHardwareWinLockReadOnly(string source, Func<bool?>? readerOverride)
    {
        if (IsDisposed || _stopToken.IsCancellationRequested)
            return false;

        bool changed = false;
        lock (_winLockIoGate)
        {
            if (IsDisposed || _stopToken.IsCancellationRequested)
                return false;

            var hwLocked = TryReadHardwareWinLock(readerOverride, source);
            if (!hwLocked.HasValue)
            {
                if (readerOverride == null && GetHardwareWinLockOverrideForTest == null)
                {
                    lock (_winLockGate)
                    {
                        _hardwareWinLockSupported = false;
                    }
                }
                return false;
            }

            bool effective;
            bool swHookNeeded;
            lock (_winLockGate)
            {
                _hardwareWinLockSupported = true;
                _hardwareWinKeyLocked = hwLocked.Value;
                effective = _softwareWinKeyLocked || _hardwareWinKeyLocked;
                changed = WinKeyLocked != effective;
                if (changed)
                    WinKeyLocked = effective;
                swHookNeeded = _softwareWinKeyLocked;
            }

            _inputEvents.SetWinKeyLocked(swHookNeeded);
            if (changed)
            {
                Logger.Info($"WinLock: hardware -> {(effective ? "locked" : "unlocked")} (synced, source={source}).");
            }
        }

        if (!changed)
            return false;

        SafeInvokeStateChanged();
        return true;
    }

    internal void HandleHardwareWinLockSyncRequested(string source)
    {
        if (IsDisposed || _stopToken.IsCancellationRequested)
            return;

        if (GetHardwareWinLockOverrideForTest == null && (_previewMode || SkipHostSideEffectsForTest))
            return;

        _pendingHardwareWinLockSyncSource = source;
        if (Interlocked.Exchange(ref _hardwareWinLockSyncRunning, 1) != 0)
            return;

        var token = _stopToken;
        PendingHardwareWinLockSyncTaskForTest = Task.Run(() =>
        {
            try
            {
                while (!IsDisposed && !token.IsCancellationRequested)
                {
                    var nextSource = Interlocked.Exchange(ref _pendingHardwareWinLockSyncSource, null);
                    if (nextSource is null)
                        break;

                    RefreshHardwareWinLockReadOnly(nextSource);
                }
            }
            catch (OperationCanceledException) { }
            finally
            {
                Interlocked.Exchange(ref _hardwareWinLockSyncRunning, 0);
                var trailing = Interlocked.Exchange(ref _pendingHardwareWinLockSyncSource, null);
                if (trailing != null && !IsDisposed && !token.IsCancellationRequested)
                    HandleHardwareWinLockSyncRequested(trailing);
            }
        });
    }

    public void RefreshHardwareUiStateOnPopupOpen()
    {
        bool hasTestOverride =
            GetHardwareWinLockOverrideForTest != null ||
            GetWmiRgbBrightnessOverrideForTest != null ||
            GetKeyboardBacklightStateOverrideForTest != null ||
            GetKeyboardAutoOffOverrideForTest != null;

        if (IsDisposed || _stopToken.IsCancellationRequested || (_previewMode && !hasTestOverride))
            return;

        if (Interlocked.Exchange(ref _popupUiSyncRunning, 1) != 0)
            return;

        var token = _stopToken;
        PendingPopupUiSyncTaskForTest = Task.Run(() =>
        {
            try
            {
                if (IsDisposed || token.IsCancellationRequested)
                    return;

                RefreshHardwareWinLockReadOnly("popup-open");

                if (IsDisposed || token.IsCancellationRequested)
                    return;

                RefreshBacklightStateReadOnly("popup-open");
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Logger.Warn("Engine: popup-open hardware UI sync failed.", ex);
            }
            finally
            {
                Interlocked.Exchange(ref _popupUiSyncRunning, 0);
            }
        });
    }

    public void SetOsdToastsEnabled(bool enabled)
    {
        OsdToastsEnabled = enabled;
        SettingsManager.Save(OsdToastsEnabledKey, enabled ? 1 : 0);
        StateChanged?.Invoke();
    }

    public void SetFnOsdEnabled(bool enabled)
    {
        FnOsdEnabled = enabled;
        SettingsManager.Save(FnOsdEnabledKey, enabled ? 1 : 0);
        StateChanged?.Invoke();
    }

    private void EmitStatusOsd(string title, string? subtitle, OsdBadgeKind badge = OsdBadgeKind.Default)
    {
        StatusOsdRequested?.Invoke(title, subtitle);
        RichStatusOsdRequested?.Invoke(title, subtitle, badge);
    }

    public void SetOverlayEnabled(bool enabled)
    {
        OverlayEnabled = enabled;
        SettingsManager.Save(TelemetryOverlayForm.VisibleSettingKey, enabled ? 1 : 0);
        ToggleOverlayRequested?.Invoke(enabled);
        StateChanged?.Invoke();
    }

    public void RefreshOverlay()
    {
        if (!OverlayEnabled) return;
        RefreshOverlayRequested?.Invoke();
    }

    public void SetKeepAwake(bool enabled)
    {
        KeepAwakeEnabled = enabled;
        SettingsManager.Save(KeepAwakeKey, enabled ? 1 : 0);
        KeepAwakeRequested?.Invoke(enabled, Telemetry.CalibrationRunning);
        StateChanged?.Invoke();
    }

    internal static int NormalizeUsbChargingFloor(int floorPct)
    {
        int nearest = AcerWmiProtocol.UsbChargingFloors[0];
        int bestDist = Math.Abs(floorPct - nearest);
        for (int i = 1; i < AcerWmiProtocol.UsbChargingFloors.Length; i++)
        {
            int candidate = AcerWmiProtocol.UsbChargingFloors[i];
            int dist = Math.Abs(floorPct - candidate);
            if (dist < bestDist)
            {
                bestDist = dist;
                nearest = candidate;
            }
        }
        return nearest;
    }

    public bool SetUsbCharging(bool enabled, int floorPct)
    {
        int normalizedFloor = NormalizeUsbChargingFloor(floorPct);
        bool prevEnabled = UsbChargingEnabled;
        int prevFloor = UsbChargingFloor;

        if (_previewMode)
        {
            UsbChargingEnabled = enabled;
            UsbChargingFloor = normalizedFloor;
            if (prevEnabled != enabled || prevFloor != normalizedFloor)
                StateChanged?.Invoke();
            return true;
        }

        bool ok = AcerWmiManager.SetUsbCharging(enabled, normalizedFloor);
        if (!ok)
        {
            UsbChargingEnabled = prevEnabled;
            UsbChargingFloor = prevFloor;
            return false;
        }

        UsbChargingEnabled = enabled;
        UsbChargingFloor = normalizedFloor;
        if (prevEnabled != enabled || prevFloor != normalizedFloor)
            StateChanged?.Invoke();
        return true;
    }

    public void EnforceMicPins()
    {
        if (IsSimulationMode) return;
        _inputEvents.EnforceMicPins();
    }

    public void RefreshMicWatcher()
    {
        if (IsSimulationMode) return;
        _inputEvents.RefreshMicWatcher();
    }

    public void SetAntiThrottle(bool enabled, int thresholdC)
    {
        AntiThrottleEnabled = enabled;
        AntiThrottleThresholdC = Math.Clamp(thresholdC, 75, 100);
        if (!SkipHostSideEffectsForTest)
        {
            SettingsManager.Save(AntiThrottleEnabledKey, enabled ? 1 : 0);
            SettingsManager.Save(AntiThrottleTempKey, AntiThrottleThresholdC);
        }

        if (!enabled)
        {
            if (_powerGate.Wait(0))
            {
                bool shouldRestore = false;
                try
                {
                    bool needsRestore = _antiThrottleOverridingAuto || _pendingAutoFanReassert;
                    _antiThrottle.Reset();
                    _lastAppliedAntiThrottleSpeeds = null;
                    _autoFanReassertFailures = 0;

                    if (needsRestore
                        && (!_previewMode || SkipHostSideEffectsForTest)
                        && !IsDisposed
                        && (CurrentFanMode == AppFanMode.Auto || AcerWmiManager.FansLockedForMode(CurrentProfile)))
                    {
                        _pendingAutoFanReassert = true;
                        shouldRestore = true;
                    }
                    else
                    {
                        _antiThrottleOverridingAuto = false;
                        if (_previewMode && !SkipHostSideEffectsForTest)
                            _pendingAutoFanReassert = false;
                    }
                }
                finally
                {
                    _powerGate.Release();
                }

                if (shouldRestore)
                    QueueRestoreAutoFansAfterAntiThrottleOff();
            }
            else if (!IsDisposed && !_stopToken.IsCancellationRequested)
            {
                QueueRestoreAutoFansAfterAntiThrottleOff();
            }
        }

        StateChanged?.Invoke();
    }

    private void QueueRestoreAutoFansAfterAntiThrottleOff()
    {
        if (IsDisposed || _stopToken.IsCancellationRequested)
            return;

        bool canWriteHardware = !_previewMode || SkipHostSideEffectsForTest;
        var token = _stopToken;
        PendingAntiThrottleRestoreTaskForTest = Task.Run(async () =>
        {
            try
            {
                await _powerGate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    if (IsDisposed || token.IsCancellationRequested || AntiThrottleEnabled)
                        return;

                    bool needsRestore = _antiThrottleOverridingAuto || _pendingAutoFanReassert;
                    _antiThrottle.Reset();
                    _lastAppliedAntiThrottleSpeeds = null;
                    _autoFanReassertFailures = 0;

                    bool fansLocked = AcerWmiManager.FansLockedForMode(CurrentProfile);
                    if (needsRestore && canWriteHardware && (CurrentFanMode == AppFanMode.Auto || fansLocked))
                    {
                        _pendingAutoFanReassert = true;
                        bool ok = await SetFansHardwareAsync(FanProfile.Auto, settleDelayMs: 0, token).ConfigureAwait(false);
                        if (ok)
                        {
                            _antiThrottleOverridingAuto = false;
                            _pendingAutoFanReassert = false;
                        }
                        LogFanStateTransition(
                            AppFanMode.Auto,
                            antiThrottleActive: false,
                            fansLocked: fansLocked,
                            CurrentProfile,
                            trigger: "anti-throttle:off",
                            writeSucceeded: ok,
                            isTick: false);
                    }
                    else if (!canWriteHardware)
                    {
                        _antiThrottleOverridingAuto = false;
                        _pendingAutoFanReassert = false;
                    }
                    else if (!fansLocked && CurrentFanMode != AppFanMode.Auto)
                    {
                        _antiThrottleOverridingAuto = false;
                    }
                }
                finally
                {
                    _powerGate.Release();
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Logger.Warn("Engine: failed to restore Auto fans after disabling AntiThrottle.", ex);
            }
        }, token);
    }

    public Task ApplySceneAsync(Scene scene) =>
        ApplySceneCoreAsync(scene, suppressAmdSmuReapply: false);

    internal Task ApplySceneAsync(Scene scene, bool suppressAmdSmuReapply) =>
        ApplySceneCoreAsync(scene, suppressAmdSmuReapply);

    private async Task ApplySceneCoreAsync(Scene scene, bool suppressAmdSmuReapply)
    {
        if (scene == null || IsDisposed || _stopToken.IsCancellationRequested) return;
        ActiveSceneId = scene.Id;
        if (!SkipHostSideEffectsForTest || PersistSceneStateInTests)
            SceneStore.SetActive(scene.Id);

        AppFanMode? sceneFan = scene.SetFan && scene.Fan != AppFanMode.Leave ? scene.Fan : null;

        if (_previewMode && !SkipHostSideEffectsForTest)
        {
            if (scene.SetProfile) CurrentProfile = scene.Profile;
            if (sceneFan is { } previewFan) ApplyTargetFanModeState(previewFan, persistToSettings: false, resetHardwareOverrideState: true);
            StateChanged?.Invoke();
            return;
        }

        if (scene.SetProfile)
        {
            await SetPowerModeCoreAsync(
                scene.Profile,
                showOsd: false,
                trigger: $"scene:{scene.Name}",
                notifyStateChanged: false,
                targetFanMode: sceneFan,
                deferAmdSmuReapply: suppressAmdSmuReapply).ConfigureAwait(false);
        }
        else if (sceneFan is { } fanOnly)
        {
            await SetFanModeCoreAsync(fanOnly, notifyStateChanged: false, trigger: $"scene:{scene.Name}").ConfigureAwait(false);
        }

        if (!SkipHostSideEffectsForTest)
        {
            if (scene.SetCpu && scene.CpuBoost >= 0)
                await CpuPowerManager.ApplyBoostModeAsync(IsAcPower, scene.CpuBoost).ConfigureAwait(false);

            if (scene.SetGpu && _gpuManager != null)
            {
                var targetProfile = scene.SetProfile ? scene.Profile : CurrentProfile;
                NvidiaGpuManager.SaveCoreOffset(targetProfile, scene.GpuCore);
                NvidiaGpuManager.SaveMemoryOffset(targetProfile, scene.GpuMemory);
                if (scene.GpuCore != 0 || scene.GpuMemory != 0)
                {
                    SettingsManager.Save(NvidiaGpuManager.ManageGpuClocksKey, 1);
                    _gpuManager.TrySetClocks(scene.GpuCore, scene.GpuMemory, out _, $"scene:{scene.Name}");
                }
                else
                {
                    bool clearedOrNoOwned = !_gpuManager.HasOwnedOffsets() || _gpuManager.TryClearAppliedOffsets(out _);
                    if (clearedOrNoOwned && !NvidiaGpuManager.HasAnySavedOffsets() && NvidiaGpuManager.IsClockManagementEnabled())
                        SettingsManager.Save(NvidiaGpuManager.ManageGpuClocksKey, 0);
                }
                if (scene.GpuThermal > 0)
                {
                    GpuThermalTarget.SaveFor(targetProfile, scene.GpuThermal);
                    GpuThermalTarget.Apply(scene.GpuThermal);
                }
                if (scene.GpuClock > 0)
                {
                    GpuClockLimit.SaveFor(targetProfile, scene.GpuClock);
                    GpuClockLimit.Apply(scene.GpuClock, scene.GpuCore);
                }
            }

            if (scene.SetAudio && !string.IsNullOrWhiteSpace(scene.Audio))
                await SetDtsPresetCoreAsync(scene.Audio, notifyStateChanged: false).ConfigureAwait(false);
        }

        StateChanged?.Invoke();
        if (OsdToastsEnabled)
            EmitStatusOsd(scene.Name, scene.Summary);
    }

    string? ITelemetryHost.ActiveAppProfileName => _appProfiles.ActiveAppRuleExe;

    long ITelemetryHost.CalibrationStateVersion => Volatile.Read(ref _calibrationStateVersion);

    void ITelemetryHost.UpdateAcPower(bool isAcPower) => IsAcPower = isAcPower;

    Task<GpuClockEnsureResult> ITelemetryHost.TryRunGpuClockWatchdogAsync(CancellationToken cancellationToken) =>
        TryRunGpuClockWatchdogAsync(cancellationToken);

    Task ITelemetryHost.HandleTelemetrySnapshotAsync(
        NTelemetrySnapshot snapshot,
        CancellationToken cancellationToken,
        bool calibrationPolled,
        long? observedCalibrationVersion) =>
        HandleTelemetrySnapshotAsync(snapshot, cancellationToken, calibrationPolled, observedCalibrationVersion);

    void ITelemetryHost.HandleCalibrationCompleted(bool restored80Limit) =>
        HandleCalibrationCompleted(restored80Limit);

    internal void HandleCalibrationCompleted(bool restored80Limit)
    {
        if (restored80Limit)
        {
            BatteryLimit80Enabled = true;
            _hasSavedBatteryLimit80 = true;
        }
        SafeInvokeStateChanged();
    }

    internal async Task<GpuClockEnsureResult> TryRunGpuClockWatchdogAsync(CancellationToken cancellationToken = default)
    {
        if ((IsPreviewMode && EnsureGpuClocksOverrideForTest == null) ||
            IsDisposed ||
            cancellationToken.IsCancellationRequested ||
            _stopToken.IsCancellationRequested)
        {
            return GpuClockEnsureResult.Skipped;
        }

        if (EnsureGpuClocksOverrideForTest == null && _gpuManager == null)
            return GpuClockEnsureResult.Skipped;

        if (!await _powerGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            return GpuClockEnsureResult.Skipped;

        try
        {
            if (IsDisposed || cancellationToken.IsCancellationRequested || _stopToken.IsCancellationRequested)
                return GpuClockEnsureResult.Skipped;

            var profile = CurrentProfile;
            if (EnsureGpuClocksOverrideForTest != null)
                return await EnsureGpuClocksOverrideForTest(profile).ConfigureAwait(false);

            var gpuManager = _gpuManager;
            if (gpuManager == null || gpuManager.IsGpuSleeping)
                return GpuClockEnsureResult.Skipped;

            return await gpuManager.EnsureClocksAppliedAsync(profile).ConfigureAwait(false);
        }
        finally
        {
            _powerGate.Release();
        }
    }

    private async Task HandleTelemetrySnapshotAsync(
        NTelemetrySnapshot snapshot,
        CancellationToken ct,
        bool calibrationPolled = true,
        long? observedCalibrationVersion = null)
    {
        if (IsDisposed || ct.IsCancellationRequested) return;

        lock (_calibrationTelemetryGate)
        {
            if (!calibrationPolled ||
                (observedCalibrationVersion.HasValue && _calibrationStateVersion != observedCalibrationVersion.Value))
            {
                snapshot = snapshot with
                {
                    CalibrationRunning = Telemetry.CalibrationRunning,
                    CalibrationStatusText = Telemetry.CalibrationStatusText
                };
            }

            Telemetry = snapshot;
        }

        KeepAwakeRequested?.Invoke(KeepAwakeEnabled, snapshot.CalibrationRunning);

        // Apply custom fan curve or anti-throttle boost when needed
        bool fansLocked = AcerWmiManager.FansLockedForMode(CurrentProfile);
        if (fansLocked)
        {
            if ((_antiThrottleOverridingAuto || _pendingAutoFanReassert) && await _powerGate.WaitAsync(0, ct).ConfigureAwait(false))
            {
                try
                {
                    if (IsDisposed || ct.IsCancellationRequested) return;
                    ConsumeResumeResetLocked();
                    if (AcerWmiManager.FansLockedForMode(CurrentProfile) && (_antiThrottleOverridingAuto || _pendingAutoFanReassert))
                    {
                        _antiThrottle.Reset();
                        _lastAppliedAntiThrottleSpeeds = null;
                        await TryReassertAutoFansOnTickLockedAsync(
                            fansLocked: true,
                            trigger: "mode-lock",
                            clearAntiThrottleOverride: true,
                            ct).ConfigureAwait(false);
                    }
                }
                finally { _powerGate.Release(); }
            }
        }
        else if (CurrentFanMode == AppFanMode.Custom)
        {
            if (await _powerGate.WaitAsync(0, ct).ConfigureAwait(false))
            {
                try
                {
                    if (IsDisposed || ct.IsCancellationRequested) return;
                    if (CurrentFanMode == AppFanMode.Custom && !AcerWmiManager.FansLockedForMode(CurrentProfile))
                    {
                        if (_customSensorFaultAutoOverride && snapshot.CpuTempC is <= 0 or > 150)
                        {
                            if (_pendingAutoFanReassert)
                            {
                                await TryReassertAutoFansOnTickLockedAsync(
                                    fansLocked: false,
                                    trigger: "sensor-fault",
                                    clearAntiThrottleOverride: false,
                                    ct).ConfigureAwait(false);
                            }
                        }
                        else
                        {
                            await ApplyCustomCurveForCurrentTempsAsync(CurrentProfile, trigger: "tick", settleDelayMs: 0, isTick: true, ct: ct).ConfigureAwait(false);
                        }
                    }
                }
                finally { _powerGate.Release(); }
            }
        }
        else if (CurrentFanMode == AppFanMode.Auto && (AntiThrottleEnabled || _antiThrottleOverridingAuto || _pendingAutoFanReassert))
        {
            if (await _powerGate.WaitAsync(0, ct).ConfigureAwait(false))
            {
                try
                {
                    if (IsDisposed || ct.IsCancellationRequested) return;
                    ConsumeResumeResetLocked();
                    if (CurrentFanMode != AppFanMode.Auto || AcerWmiManager.FansLockedForMode(CurrentProfile))
                        return;

                    if (!AntiThrottleEnabled)
                    {
                        _antiThrottle.Reset();
                        _lastAppliedAntiThrottleSpeeds = null;
                        if (_antiThrottleOverridingAuto || _pendingAutoFanReassert)
                        {
                            await TryReassertAutoFansOnTickLockedAsync(
                                fansLocked: false,
                                trigger: _antiThrottleOverridingAuto ? "anti-throttle:off" : "auto-reassert",
                                clearAntiThrottleOverride: true,
                                ct).ConfigureAwait(false);
                        }
                        return;
                    }

                    if (IsInAntiThrottleGraceWindow())
                    {
                        _antiThrottle.Reset();
                        _lastAppliedAntiThrottleSpeeds = null;
                        if (_antiThrottleOverridingAuto || _pendingAutoFanReassert)
                        {
                            await TryReassertAutoFansOnTickLockedAsync(
                                fansLocked: false,
                                trigger: _antiThrottleOverridingAuto ? "anti-throttle:grace" : "auto-reassert",
                                clearAntiThrottleOverride: true,
                                ct).ConfigureAwait(false);
                        }
                        return;
                    }

                    double gpuForAt = snapshot.GpuSleepingD3 ? 0 : snapshot.GpuTempC;
                    var at = _antiThrottle.Evaluate(snapshot.CpuTempC, gpuForAt, AntiThrottleThresholdC);
                    if (at.ShouldOverrideAuto)
                    {
                        var desiredSpeeds = (at.CpuBoostPercent, at.GpuBoostPercent);
                        if (_antiThrottleOverridingAuto && _lastAppliedAntiThrottleSpeeds == desiredSpeeds)
                        {
                            // Steady-state engaged with unchanged speeds: skip redundant WMI fan writes.
                        }
                        else
                        {
                            bool wasOverriding = _antiThrottleOverridingAuto;
                            bool wasPendingReassert = _pendingAutoFanReassert;
                            int prevAutoFanReassertFailures = _autoFanReassertFailures;
                            var prevAppliedSpeeds = _lastAppliedAntiThrottleSpeeds;
                            _antiThrottleOverridingAuto = true;
                            _pendingAutoFanReassert = false;
                            _autoFanReassertFailures = 0;
                            bool ok = false;
                            try
                            {
                                ok = await SetCustomFansHardwareAsync(at.CpuBoostPercent, at.GpuBoostPercent, settleDelayMs: 0, ct).ConfigureAwait(false);
                                if (ok)
                                    _lastAppliedAntiThrottleSpeeds = desiredSpeeds;
                            }
                            finally
                            {
                                if (!ok)
                                {
                                    _antiThrottleOverridingAuto = wasOverriding;
                                    _pendingAutoFanReassert = wasPendingReassert;
                                    _autoFanReassertFailures = prevAutoFanReassertFailures;
                                    _lastAppliedAntiThrottleSpeeds = prevAppliedSpeeds;
                                }
                            }
                            LogFanStateTransition(
                                AppFanMode.Auto,
                                antiThrottleActive: true,
                                fansLocked: false,
                                CurrentProfile,
                                trigger: "anti-throttle:engage",
                                writeSucceeded: ok,
                                isTick: true);
                        }
                    }
                    else if ((_antiThrottleOverridingAuto && !at.HoldPrevious) || (!_antiThrottleOverridingAuto && _pendingAutoFanReassert))
                    {
                        _lastAppliedAntiThrottleSpeeds = null;
                        await TryReassertAutoFansOnTickLockedAsync(
                            fansLocked: false,
                            trigger: _antiThrottleOverridingAuto ? "anti-throttle:release" : "auto-reassert",
                            clearAntiThrottleOverride: true,
                            ct).ConfigureAwait(false);
                    }
                }
                finally { _powerGate.Release(); }
            }
        }

        TelemetryUpdated?.Invoke(Telemetry);
    }

    private async Task TryReassertAutoFansOnTickLockedAsync(
        bool fansLocked,
        string trigger,
        bool clearAntiThrottleOverride,
        CancellationToken ct)
    {
        _lastAppliedAntiThrottleSpeeds = null;
        bool ok = await SetFansHardwareAsync(FanProfile.Auto, settleDelayMs: 0, ct).ConfigureAwait(false);
        if (ok)
        {
            _autoFanReassertFailures = 0;
            _pendingAutoFanReassert = false;
            if (clearAntiThrottleOverride)
                _antiThrottleOverridingAuto = false;

            LogFanStateTransition(
                AppFanMode.Auto,
                antiThrottleActive: false,
                fansLocked: fansLocked,
                CurrentProfile,
                trigger: trigger,
                writeSucceeded: true,
                isTick: true);
            return;
        }

        _autoFanReassertFailures++;
        LogFanStateTransition(
            AppFanMode.Auto,
            antiThrottleActive: false,
            fansLocked: fansLocked,
            CurrentProfile,
            trigger: trigger,
            writeSucceeded: false,
            isTick: true);

        if (_autoFanReassertFailures >= MaxAutoFanReassertRetries)
        {
            _pendingAutoFanReassert = false;
            if (clearAntiThrottleOverride)
                _antiThrottleOverridingAuto = false;

            Logger.Warn(
                $"Engine: stopping Auto fan reassert after {MaxAutoFanReassertRetries} consecutive failures " +
                $"(profile={CurrentProfile}, locked={fansLocked}, trigger={trigger}); will retry on next mode/fan change.");
        }
        else
        {
            _pendingAutoFanReassert = true;
        }
    }

    internal AppPreRuleSnapshot CapturePreRuleSnapshot() => _appProfiles.CapturePreRuleSnapshot();

    internal Task RestorePreRuleSnapshotAsync(AppPreRuleSnapshot snap, bool restoreRefresh, bool restoreSmu) =>
        _appProfiles.RestorePreRuleSnapshotAsync(snap, restoreRefresh, restoreSmu);

    void IAppProfileHost.ApplyTemporaryRefreshRate(int hz)
    {
        if (_previewMode)
        {
            CurrentRefreshHz = hz;
            return;
        }

        DisplayManager.ApplyTemporaryRefreshRate(hz);
        CurrentRefreshHz = DisplayManager.GetCurrentRefreshRate();
    }

    void IAppProfileHost.RestoreRefreshRate(RefreshMode mode, int hz)
    {
        CurrentRefreshMode = mode;
        if (_previewMode)
        {
            CurrentRefreshHz = hz;
        }
        else
        {
            DisplayManager.Apply(IsAcPower);
            CurrentRefreshHz = DisplayManager.GetCurrentRefreshRate();
        }
    }

    Task IAppProfileHost.SetPowerModeAsync(PowerProfile requested, bool showOsd, string trigger, bool suppressAmdSmuReapply) =>
        SetPowerModeCoreAsync(requested, showOsd, trigger, notifyStateChanged: true, targetFanMode: null, deferAmdSmuReapply: suppressAmdSmuReapply);

    Task IAppProfileHost.SetPowerAndFanModeAsync(PowerProfile requested, AppFanMode fanMode, bool showOsd, string trigger, bool suppressAmdSmuReapply) =>
        SetPowerModeCoreAsync(requested, showOsd, trigger, notifyStateChanged: true, targetFanMode: fanMode, deferAmdSmuReapply: suppressAmdSmuReapply);

    Task IAppProfileHost.ApplySceneAsync(Scene scene, bool suppressAmdSmuReapply) =>
        ApplySceneCoreAsync(scene, suppressAmdSmuReapply);

    void IAppProfileHost.RestoreActiveSceneId(string? sceneId)
    {
        var normalized = string.IsNullOrWhiteSpace(sceneId) ? null : sceneId;
        ActiveSceneId = normalized;
        if (!SkipHostSideEffectsForTest || PersistSceneStateInTests)
            SceneStore.SetActiveStateOnly(normalized);
    }

    Task<bool> IAppProfileHost.TryApplyAmdSmuPresetAsync(string presetKey, string trigger)
    {
        if (IsDisposed || _stopToken.IsCancellationRequested)
            return Task.FromResult(false);

        if ((_previewMode && ApplyAmdSmuOverrideForTest == null) || !AmdRyzenSmuManager.TryGetPreset(presetKey, out var smu))
            return Task.FromResult(false);

        if (ApplyAmdSmuOverrideForTest == null &&
            (!IsAmdCpu || PawnIo.IsAntiCheatPaused || !PawnIo.IsInstalled || !PawnIo.AnswersRyzenSmu))
        {
            return Task.FromResult(false);
        }

        var profile = CurrentProfile;
        var onBattery = !IsAcPower;
        var delayMs = ComputeRemainingEcSettleMs();

        ScheduleDeferredAmdSmu(trigger, delayMs, async token =>
        {
            if (ApplyAmdSmuOverrideForTest != null)
            {
                await ApplyAmdSmuOverrideForTest(profile, onBattery, smu, trigger, token).ConfigureAwait(false);
                return;
            }

            if (token.IsCancellationRequested)
                return;

            var savedCo = AmdRyzenSmuManager.LoadCoOffset();
            if (savedCo < 0 && PawnIo.HasAmdCpu && !PawnIo.IsAntiCheatPaused && PawnIo.IsInstalled)
                await AmdRyzenSmuManager.ApplyCurveOptimizerAsync(savedCo, trigger, token).ConfigureAwait(false);

            if (token.IsCancellationRequested)
                return;

            await AmdRyzenSmuManager.ApplyAsync(profile, onBattery, smu, trigger, token).ConfigureAwait(false);
        });

        return Task.FromResult(true);
    }

    Task IAppProfileHost.ScheduleAmdSmuReapplyAsync(string trigger)
    {
        if (!IsDisposed && !_stopToken.IsCancellationRequested && ShouldScheduleAmdSmu())
        {
            ScheduleDeferredAmdSmuReapply(CurrentProfile, !IsAcPower, trigger, delayMs: ComputeRemainingEcSettleMs());
        }
        return Task.CompletedTask;
    }

    internal static bool ShouldRestoreDefaultAmdSmuOnAppExit(PowerProfile profile, bool onBattery) =>
        SettingsManager.Get("ManageAmdSmu", 0) != 1 || !AmdRyzenSmuManager.HasSavedFor(profile, onBattery);

    Task IAppProfileHost.RestoreDefaultAmdSmuIfUnmanagedAsync(PowerProfile profile)
    {
        if (IsDisposed || _stopToken.IsCancellationRequested)
            return Task.CompletedTask;

        if ((_previewMode && ApplyAmdSmuOverrideForTest == null) || !IsAmdCpu)
            return Task.CompletedTask;

        if (ApplyAmdSmuOverrideForTest == null &&
            (PawnIo.IsAntiCheatPaused || !PawnIo.IsInstalled || !PawnIo.AnswersRyzenSmu))
        {
            Logger.Info($"AMD SMU [app:restore] ({profile}): PawnIO paused or unavailable; skipping baseline restore.");
            return Task.CompletedTask;
        }

        var onBattery = !IsAcPower;
        bool honorSettings = ApplyAmdSmuOverrideForTest == null || HonorAmdSmuSettingsInTests;
        if (honorSettings && !ShouldRestoreDefaultAmdSmuOnAppExit(profile, onBattery))
            return Task.CompletedTask;

        var baseline = AmdRyzenSmuManager.GetRestoreBaselineLimits(profile, onBattery);
        var delayMs = ComputeRemainingEcSettleMs();

        ScheduleDeferredAmdSmu("app:restore", delayMs, async token =>
        {
            if (ApplyAmdSmuOverrideForTest != null)
            {
                await ApplyAmdSmuOverrideForTest(profile, onBattery, baseline, "app:restore", token).ConfigureAwait(false);
                return;
            }

            if (token.IsCancellationRequested || PawnIo.IsAntiCheatPaused)
                return;

            var savedCo = AmdRyzenSmuManager.LoadCoOffset();
            if (savedCo < 0 && PawnIo.HasAmdCpu && !PawnIo.IsAntiCheatPaused && PawnIo.IsInstalled)
                await AmdRyzenSmuManager.ApplyCurveOptimizerAsync(savedCo, "app:restore", token).ConfigureAwait(false);

            if (token.IsCancellationRequested || PawnIo.IsAntiCheatPaused)
                return;

            await AmdRyzenSmuManager.RestoreBaselineAsync(profile, onBattery, baseline, "app:restore", token).ConfigureAwait(false);
        });

        return Task.CompletedTask;
    }

    void IAppProfileHost.NotifyStateChanged() => StateChanged?.Invoke();

    void IInputEventsHost.RequestToggleMainPopup() =>
        ((IInputEventsHost)this).RequestToggleMainPopup("toggle");

    void IInputEventsHost.RequestToggleMainPopup(string source)
    {
        Volatile.Write(ref _pendingTogglePopupSource, string.IsNullOrWhiteSpace(source) ? "toggle" : source);
        ToggleMainPopupRequested?.Invoke();
    }

    internal string ConsumeTogglePopupSource() =>
        Interlocked.Exchange(ref _pendingTogglePopupSource, "toggle");

    void IInputEventsHost.RequestStatusOsd(string title, string? subtitle) =>
        EmitStatusOsd(title, subtitle, OsdBadgeKind.Default);

    void IInputEventsHost.RequestStatusOsd(string title, string? subtitle, OsdBadgeKind badge) =>
        EmitStatusOsd(title, subtitle, badge);

    void IInputEventsHost.HandleSystemResume() => HandleSystemResume();

    void IInputEventsHost.HandlePowerSourceChanged(bool acOnline) => HandlePowerSourceChanged(acOnline);

    void IInputEventsHost.HandleDynamicPowerLimitChanged(string source) => HandleDynamicPowerLimitChanged(source);

    void IInputEventsHost.HandleBatteryCalibrationEvent(byte behavior)
    {
        if (IsDisposed || _cts.IsCancellationRequested || behavior > 1)
            return;

        var token = _stopToken;
        _ = Task.Run(() => HandleBatteryCalibrationEventAsync(behavior), token);
    }

    void IInputEventsHost.HandleBacklightHardwareEvent(string source) => HandleBacklightHardwareEvent(source);

    void IInputEventsHost.HandleBacklightHotkeyEvent(byte levelByte) => HandleBacklightHotkeyEvent(levelByte);

    void IInputEventsHost.HandleExternalPowerSchemeChanged(string source) => HandleExternalPowerSchemeChanged(source);

    void IInputEventsHost.HandleHardwareWinLockSyncRequested(string source) => HandleHardwareWinLockSyncRequested(source);

    private bool IsLegacyWriteOnlyRgbForBacklightSync() =>
        IsLegacyWriteOnlyRgbOverrideForTest != null
            ? IsLegacyWriteOnlyRgbOverrideForTest()
            : !SkipHostSideEffectsForTest && IsRgbKeyboard && !AcerKeyboard.IsAvailable() && WmiKeyboard.IsLegacyWriteOnly;

    internal static int? DecodeBacklightHotkeyBrightness(byte levelByte)
    {
        if (levelByte == 0)
            return 0;
        if (levelByte <= 4)
            return levelByte * 25;
        if (levelByte <= 100)
            return AcerWmiManager.NearestKeyboardBrightness(levelByte);
        return null;
    }

    internal void HandleBacklightHardwareEvent(string source)
    {
        if (IsDisposed || _cts.IsCancellationRequested)
            return;

        // On legacy NitroSense 3.1 write-only 4-zone RGB (GetGamingKBBacklight / GetGamingRgbKb absent),
        // EC already stepped the hardware brightness on Fn+F9/F10: update cached UI brightness by +-25%
        // strictly read-only without sending any WMI write. Guard against double-stepping when a BIOS
        // emits both APGeEvent kind 1 (absolute level) and RIM_TYPEKEYBOARD E0 6F/70 for the same press.
        if (IsLegacyWriteOnlyRgbForBacklightSync() &&
            source is nameof(NHelper.Hooks.AcerRawHidEventKind.BacklightBrightnessUp)
                   or nameof(NHelper.Hooks.AcerRawHidEventKind.BacklightBrightnessDown))
        {
            long lastHotkeyTick = Volatile.Read(ref _lastBacklightHotkeyTickMs);
            if (lastHotkeyTick != long.MinValue)
            {
                long elapsedMs = CurrentMonotonicMs() - lastHotkeyTick;
                if (elapsedMs >= 0 && elapsedMs < BacklightHotkeyDoubleStepGuardMs)
                {
                    Logger.Info($"Keyboard: skipped duplicate relative {source} step ({elapsedMs}ms after APGeEvent backlight hotkey sync).");
                    return;
                }
            }

            int delta = source == nameof(NHelper.Hooks.AcerRawHidEventKind.BacklightBrightnessUp) ? 25 : -25;
            int updated = Math.Clamp(RgbBrightness + delta, 0, 100);
            if (updated != RgbBrightness || KeyboardBrightness != updated)
            {
                RgbBrightness = updated;
                KeyboardBrightness = updated;
                Logger.Info($"Keyboard: stepped write-only 4-zone RGB UI brightness after {source} -> {updated}% (read-only).");
                SafeInvokeStateChanged();
            }
            return;
        }

        _pendingBacklightSyncSource = source;
        if (Interlocked.Exchange(ref _backlightSyncRunning, 1) != 0)
            return;

        var token = _stopToken;
        _ = Task.Run(async () =>
        {
            try
            {
                while (!IsDisposed && !token.IsCancellationRequested)
                {
                    if (_pendingBacklightSyncSource is null)
                        break;

                    int coalesceMs = BacklightSyncCoalesceMsForTest;
                    if (coalesceMs > 0)
                        await Task.Delay(coalesceMs, token).ConfigureAwait(false);

                    var nextSource = Interlocked.Exchange(ref _pendingBacklightSyncSource, null);
                    if (nextSource is null)
                        break;

                    RefreshBacklightStateReadOnly(nextSource);
                }
            }
            catch (OperationCanceledException) { }
            finally
            {
                Interlocked.Exchange(ref _backlightSyncRunning, 0);
                var trailing = Interlocked.Exchange(ref _pendingBacklightSyncSource, null);
                if (trailing != null && !IsDisposed && !token.IsCancellationRequested)
                    HandleBacklightHardwareEvent(trailing);
            }
        });
    }

    internal void HandleBacklightHotkeyEvent(byte levelByte)
    {
        if (IsDisposed || _cts.IsCancellationRequested)
            return;

        // Strictly read-only sync from APGeEvent kind 1 (BK_Hotkey_Number); never writes back to WMI/EC.
        bool writeOnlyOrDirect = IsLegacyWriteOnlyRgbForBacklightSync() ||
            (SkipHostSideEffectsForTest &&
             GetKeyboardBacklightStateOverrideForTest == null &&
             GetWmiRgbBrightnessOverrideForTest == null);

        if (writeOnlyOrDirect)
        {
            var decoded = DecodeBacklightHotkeyBrightness(levelByte);
            if (decoded is { } pct)
            {
                Volatile.Write(ref _lastBacklightHotkeyTickMs, CurrentMonotonicMs());
                bool changed = false;
                if (IsRgbKeyboard)
                {
                    if (RgbBrightness != pct)
                    {
                        RgbBrightness = pct;
                        changed = true;
                    }
                }
                if (KeyboardBrightness != pct)
                {
                    KeyboardBrightness = pct;
                    changed = true;
                }

                if (changed)
                {
                    Logger.Info($"Keyboard: synced backlight hotkey event (detail[2]=0x{levelByte:X2} -> {pct}%, read-only).");
                    SafeInvokeStateChanged();
                }
            }
            return;
        }

        HandleBacklightHardwareEvent($"wmi-backlight-hotkey:0x{levelByte:X2}");
    }

    internal void HandleExternalPowerSchemeChanged(string source)
    {
        if (IsDisposed || _cts.IsCancellationRequested)
            return;

        if (GetWindowsPowerPlanModeOverrideForTest == null &&
            (SkipHostSideEffectsForTest || AcerCapabilitiesProvider.Current.PowerModeChannel != PowerModeChannel.WindowsPowerPlan))
        {
            return;
        }

        _pendingExternalPowerSchemeSource = source;
        if (Interlocked.Exchange(ref _externalPowerSchemeSyncRunning, 1) != 0)
            return;

        var token = _stopToken;
        _ = Task.Run(async () =>
        {
            try
            {
                while (!IsDisposed && !token.IsCancellationRequested)
                {
                    if (_pendingExternalPowerSchemeSource is null)
                        break;

                    int coalesceMs = ExternalPowerSchemeSyncCoalesceMsForTest;
                    if (coalesceMs > 0)
                        await Task.Delay(coalesceMs, token).ConfigureAwait(false);

                    var nextSource = Interlocked.Exchange(ref _pendingExternalPowerSchemeSource, null);
                    if (nextSource is null)
                        break;

                    SyncWindowsPowerPlanReadOnly(nextSource);
                }
            }
            catch (OperationCanceledException) { }
            finally
            {
                Interlocked.Exchange(ref _externalPowerSchemeSyncRunning, 0);
                var trailing = Interlocked.Exchange(ref _pendingExternalPowerSchemeSource, null);
                if (trailing != null && !IsDisposed && !token.IsCancellationRequested)
                    HandleExternalPowerSchemeChanged(trailing);
            }
        });
    }

    internal bool SyncWindowsPowerPlanReadOnly(string source)
    {
        if (IsDisposed || _stopToken.IsCancellationRequested)
            return false;

        if (GetWindowsPowerPlanModeOverrideForTest == null &&
            (SkipHostSideEffectsForTest ||
             !_startupPowerApplyCompleted ||
             AcerCapabilitiesProvider.Current.PowerModeChannel != PowerModeChannel.WindowsPowerPlan))
        {
            return false;
        }

        // Guard against self-triggered OS notifications (e.g. PERFEPP fallback reactivating Balanced
        // right after _powerGate releases, which would otherwise overwrite CurrentProfile).
        long lastSwitchTick = Interlocked.Read(ref _lastEcModeSwitchTickMs);
        if (lastSwitchTick != long.MinValue)
        {
            long elapsedMs = CurrentMonotonicMs() - lastSwitchTick;
            if (elapsedMs >= 0 && elapsedMs < WindowsPowerPlanSelfTriggerGuardMs)
                return false;
        }

        // Non-blocking try-acquire: if _powerGate is held by an in-flight SetPowerModeCoreAsync,
        // skip so we never deadlock or race our own power plan write.
        if (!_powerGate.Wait(0))
            return false;

        PowerProfile? synced = null;
        try
        {
            if (IsDisposed || _stopToken.IsCancellationRequested)
                return false;

            var live = GetWindowsPowerPlanModeOverrideForTest != null
                ? GetWindowsPowerPlanModeOverrideForTest()
                : AcerWmiManager.GetWindowsPowerPlanMode();

            if (!live.HasValue || live.Value == CurrentProfile)
                return false;

            CurrentProfile = live.Value;
            _hasSavedPowerProfile = true;
            SaveSetting("LastPowerProfile", (int)live.Value);
            synced = live.Value;
        }
        catch (Exception ex)
        {
            Logger.Warn($"WindowsPowerPlan: read-only OS scheme sync failed (source={source}).", ex);
            return false;
        }
        finally
        {
            _powerGate.Release();
        }

        if (synced.HasValue)
        {
            Logger.Info($"Engine: synced external Windows power scheme -> {synced.Value} (source={source}, read-only).");
            SafeInvokeStateChanged();
            return true;
        }

        return false;
    }

    internal void RefreshBacklightStateReadOnly(string source)
    {
        if (IsDisposed || _stopToken.IsCancellationRequested)
            return;

        try
        {
            bool changed = false;
            bool syncedWmiRgb = false;

            if (IsRgbKeyboard &&
                (GetWmiRgbBrightnessOverrideForTest != null ||
                 (!SkipHostSideEffectsForTest && !AcerKeyboard.IsAvailable() && WmiKeyboard.IsAvailable() && !WmiKeyboard.IsLegacyWriteOnly)))
            {
                var wmiRgbPct = GetWmiRgbBrightnessOverrideForTest != null
                    ? GetWmiRgbBrightnessOverrideForTest()
                    : WmiKeyboard.ReadBrightness();
                if (wmiRgbPct.HasValue)
                {
                    syncedWmiRgb = true;
                    int clamped = Math.Clamp(wmiRgbPct.Value, 0, 100);
                    int snapped = AcerWmiManager.NearestKeyboardBrightness(clamped);
                    if (RgbBrightness != clamped)
                    {
                        RgbBrightness = clamped;
                        changed = true;
                    }
                    if (KeyboardBrightness != snapped)
                    {
                        KeyboardBrightness = snapped;
                        changed = true;
                    }
                }
            }

            var state = GetKeyboardBacklightStateOverrideForTest != null
                ? GetKeyboardBacklightStateOverrideForTest()
                : !SkipHostSideEffectsForTest
                    ? AcerWmiManager.GetKeyboardBacklightState()
                    : null;

            if (state.HasValue)
            {
                bool skipBrightnessBecauseBlind =
                    GetKeyboardBacklightStateOverrideForTest == null &&
                    AcerWmiManager.BacklightLevelReadbackBlind &&
                    AcerWmiManager.GetKeyboardBacklightPath() == AcerWmiManager.KeyboardBacklightPath.Wmi;

                if (!skipBrightnessBecauseBlind)
                {
                    var liveBrightness = AcerWmiManager.NearestKeyboardBrightness(state.Value.Brightness);
                    if (!syncedWmiRgb && KeyboardBrightness != liveBrightness)
                    {
                        KeyboardBrightness = liveBrightness;
                        changed = true;
                    }
                    if (IsRgbKeyboard && !syncedWmiRgb)
                    {
                        int clampedLive = Math.Clamp(state.Value.Brightness, 0, 100);
                        if (RgbBrightness != clampedLive)
                        {
                            RgbBrightness = clampedLive;
                            changed = true;
                        }
                    }
                }

                var liveAutoOff = state.Value.TimeoutSeconds > 0;
                if (KeyboardAutoOff != liveAutoOff || !KeyboardAutoOffSupported)
                {
                    KeyboardAutoOff = liveAutoOff;
                    KeyboardAutoOffSupported = true;
                    changed = true;
                }
            }
            else
            {
                var autoOff = GetKeyboardAutoOffOverrideForTest != null
                    ? GetKeyboardAutoOffOverrideForTest()
                    : !SkipHostSideEffectsForTest
                        ? AcerWmiManager.GetKeyboardAutoOff()
                        : null;

                if (autoOff.HasValue && (KeyboardAutoOff != autoOff.Value || !KeyboardAutoOffSupported))
                {
                    KeyboardAutoOff = autoOff.Value;
                    KeyboardAutoOffSupported = true;
                    changed = true;
                }
            }

            if (changed)
            {
                Logger.Info($"Keyboard: synced live hardware state after {source} (brightness={KeyboardBrightness}%, rgbBrightness={RgbBrightness}%, autoOff={KeyboardAutoOff}).");
                SafeInvokeStateChanged();
            }
        }
        catch (Exception ex)
        {
            Logger.Warn($"Keyboard: read-only backlight sync failed (source={source}).", ex);
        }
    }

    internal async Task HandleBatteryCalibrationEventAsync(byte behavior)
    {
        if (IsDisposed || _stopToken.IsCancellationRequested || behavior > 1)
            return;

        try
        {
            var result = await BatteryCalibrationManager
                .HandleFirmwareCalibrationEventAsync(behavior)
                .ConfigureAwait(false);
            SetCalibrationTelemetryState(running: false, statusText: null, notifyKeepAwake: true);
            if (result.Restored80Limit)
            {
                BatteryLimit80Enabled = true;
                _hasSavedBatteryLimit80 = true;
            }
            SafeInvokeStateChanged();
        }
        catch (Exception ex)
        {
            Logger.Warn($"Engine: failed handling firmware battery calibration event (behavior={behavior}).", ex);
        }
    }

    private void HandleSystemResume()
    {
        if (IsDisposed || _cts.IsCancellationRequested) return;

        Logger.Info("Engine: system resumed from sleep; reinitializing hardware connections and state.");
        AcerWmiManager.InvalidateConnections();
        AcerCapabilitiesProvider.Invalidate();
        WmiKeyboard.InvalidateCache();
        AcerKeyboard.InvalidateCache();
        Volatile.Write(ref _resumeResetPending, 1);
        if (_powerGate.Wait(0))
        {
            try { ConsumeResumeResetLocked(); }
            finally { _powerGate.Release(); }
        }
        lock (_fanLogGate)
        {
            _lastLoggedFanState = null;
            _fanWriteFailureLogged = false;
        }

        var token = _stopToken;
        _ = Task.Run(() => HandleResumeAsync(token), token);
    }

    internal async Task HandleResumeAsync(CancellationToken token, int resumeDelayMs = 1500)
    {
        try
        {
            WmiKeyboard.InvalidateCache();
            AcerKeyboard.InvalidateCache();

            if (resumeDelayMs > 0)
                await Task.Delay(resumeDelayMs, token).ConfigureAwait(false);
            bool online = SkipHostSideEffectsForTest
                ? IsAcPower
                : SimulationRuntime.ActiveBackend?.IsAcOnline
                  ?? (SystemInformation.PowerStatus.PowerLineStatus == PowerLineStatus.Online);
            _inputEvents.SyncAcOnline(online);
            IsAcPower = online;

            RefreshCoolBoostSupported();

            await _powerGate.WaitAsync(token).ConfigureAwait(false);
            PowerProfile appliedProfile = CurrentProfile;
            bool onBattery = !online;
            bool resumeApplied = false;
            bool canceled = false;
            try
            {
                if (IsDisposed || token.IsCancellationRequested) return;

                ConsumeResumeResetLocked();
                var clamped = ClampModeForCurrentSource(CurrentProfile, online);
                CurrentProfile = clamped;
                appliedProfile = clamped;
                onBattery = !online;

                SuppressSmuPollingBeforeEcSwitch();
                await SetPowerModeHardwareAsync(clamped).ConfigureAwait(false);
                Interlocked.Exchange(ref _lastEcModeSwitchTickMs, CurrentMonotonicMs());
                resumeApplied = true;

                if ((!SkipHostSideEffectsForTest || SetCoolBoostOverrideForTest != null) &&
                    CoolBoostSupported &&
                    (_hasSavedCoolBoost || CoolBoostEnabled))
                {
                    ApplyCoolBoostHardware(CoolBoostEnabled);
                }

                if ((!SkipHostSideEffectsForTest || SetChargeLimitOverrideForTest != null) &&
                    BatteryLimit80Supported &&
                    BatteryLimit80Enabled &&
                    !IsCalibrationActiveForBatteryLimitGuard())
                {
                    await SetChargeLimitHardwareAsync(true).ConfigureAwait(false);
                }

                await ApplyEffectiveFanModeLockedAsync(
                    clamped,
                    trigger: "resume",
                    settleDelayMs: (SkipHostSideEffectsForTest || IsSimulationMode) ? 0 : PowerModeFanSettleMs).ConfigureAwait(false);

                if (!SkipHostSideEffectsForTest)
                {
                    await CpuPowerManager.ApplyProfileLimitsAsync(clamped, online).ConfigureAwait(false);
                    if (IsIntelCpu)
                        CpuPowerCap.Reassert(clamped, CpuPowerCap.TuningProfile(), modeChanged: true);

                    if (HasNvidiaGpu)
                    {
                        try { WhisperMode.Apply(WhisperModeEnabled); }
                        catch (Exception ex) { Logger.Warn("Engine: WhisperMode resume apply failed.", ex); }
                    }

                    if (_gpuManager != null)
                    {
                        await _gpuManager.ApplyPowerProfileOcAsync(
                            clamped,
                            allowStockReset: _gpuManager.HasOwnedOffsets(),
                            source: "resume").ConfigureAwait(false);
                        GpuThermalTarget.Reassert(clamped);
                        GpuClockLimit.Reassert(clamped);
                    }

                    DisplayManager.Apply(online);
                    CurrentRefreshHz = DisplayManager.GetCurrentRefreshRate();
                }
            }
            catch (OperationCanceledException)
            {
                canceled = true;
                throw;
            }
            finally
            {
                try
                {
                    if (resumeApplied)
                        Interlocked.Exchange(ref _lastEcModeSwitchTickMs, CurrentMonotonicMs());
                    if (resumeApplied && !canceled && !IsDisposed && !token.IsCancellationRequested && ShouldScheduleAmdSmu())
                        ScheduleDeferredAmdSmuReapply(appliedProfile, onBattery, "resume", delayMs: PowerModeSmuSettleMsForTest);
                }
                finally
                {
                    _powerGate.Release();
                }
            }

            bool ddsChanged = false;
            if (resumeApplied && !canceled && !IsDisposed && !token.IsCancellationRequested)
            {
                RestoreLightingOnResume();
                RefreshLcdOverdriveReadOnlyOnResume();
                RefreshHardwareWinLockReadOnly("resume");
                ddsChanged = ReprobeNvidiaDdsIfPendingOnResume();
            }

            if (!ddsChanged)
                SafeInvokeStateChanged();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Logger.Warn("Engine: resume recovery handler failed.", ex);
        }
    }

    private bool ReprobeNvidiaDdsIfPendingOnResume()
    {
        if (!HasNvidiaGpu || IsDisposed || _stopToken.IsCancellationRequested)
            return false;

        if (SkipHostSideEffectsForTest &&
            ResumeNvidiaDdsIsSupportedOverrideForTest == null &&
            ResumeNvidiaDdsHasDefinitiveResultOverrideForTest == null &&
            ResumeGpuAsleepOverrideForTest == null)
        {
            return false;
        }

        if (IsAdvancedOptimus)
            return false;

        bool hasDefinitiveResult = ResumeNvidiaDdsHasDefinitiveResultOverrideForTest != null
            ? ResumeNvidiaDdsHasDefinitiveResultOverrideForTest()
            : NvidiaDds.HasDefinitiveResult;
        if (hasDefinitiveResult)
            return false;

        bool gpuAsleep = ResumeGpuAsleepOverrideForTest != null
            ? ResumeGpuAsleepOverrideForTest()
            : GpuPowerState.IsAsleep;
        if (gpuAsleep)
            return false;

        try
        {
            var ddsSupported = ResumeNvidiaDdsIsSupportedOverrideForTest != null
                ? ResumeNvidiaDdsIsSupportedOverrideForTest()
                : NvidiaDds.IsSupported();

            if (ddsSupported == true)
            {
                IsAdvancedOptimus = true;
                GpuMuxSupported = false;
                Logger.Info("Engine: NVIDIA DDS (Advanced Optimus) confirmed on resume; hiding BIOS MUX.");
                SafeInvokeStateChanged();
                return true;
            }
        }
        catch (Exception ex)
        {
            Logger.Warn("Engine: NVIDIA DDS re-probe on resume failed.", ex);
        }

        return false;
    }

    private void RefreshLcdOverdriveReadOnlyOnResume()
    {
        if (IsDisposed || _stopToken.IsCancellationRequested)
            return;

        if (SkipHostSideEffectsForTest && GetLcdOverdriveOverrideForTest == null)
            return;

        try
        {
            var od = GetLcdOverdriveOverrideForTest != null
                ? GetLcdOverdriveOverrideForTest()
                : AcerWmiManager.GetLcdOverdrive();

            if (!od.HasValue)
                return;

            var supported = od.Value.Supported;
            var enabled = supported && od.Value.On;
            if (LcdOverdriveSupported != supported || LcdOverdriveEnabled != enabled)
            {
                Logger.Info(
                    $"Engine: LCD Overdrive synced on resume (supported={supported}, enabled={enabled}; " +
                    $"was supported={LcdOverdriveSupported}, enabled={LcdOverdriveEnabled}).");
                LcdOverdriveSupported = supported;
                LcdOverdriveEnabled = enabled;
            }
        }
        catch (Exception ex)
        {
            Logger.Warn("Engine: read-only LCD Overdrive sync on resume failed.", ex);
        }
    }

    private DynamicPowerLimitsRefreshResult RefreshDynamicPowerLimitsCore() =>
        RefreshDynamicPowerLimitsOverrideForTest != null
            ? RefreshDynamicPowerLimitsOverrideForTest()
            : AcerCapabilitiesProvider.RefreshDynamicPowerLimits();

    internal void HandleDynamicPowerLimitChanged(string source)
    {
        if (IsDisposed || _cts.IsCancellationRequested) return;

        _pendingDynamicPowerLimitSource = source;
        if (Interlocked.Exchange(ref _dynamicPowerLimitRunning, 1) != 0)
            return;

        var token = _stopToken;
        _ = Task.Run(async () =>
        {
            try
            {
                while (!IsDisposed && !token.IsCancellationRequested)
                {
                    if (_pendingDynamicPowerLimitSource is null)
                        break;

                    int coalesceMs = DynamicPowerLimitCoalesceMsForTest;
                    if (coalesceMs > 0)
                        await Task.Delay(coalesceMs, token).ConfigureAwait(false);

                    var nextSource = Interlocked.Exchange(ref _pendingDynamicPowerLimitSource, null);
                    if (nextSource is null)
                        break;

                    await HandleDynamicPowerLimitChangedAsync(nextSource, token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
            finally
            {
                Interlocked.Exchange(ref _dynamicPowerLimitRunning, 0);
                var trailing = Interlocked.Exchange(ref _pendingDynamicPowerLimitSource, null);
                if (trailing != null && !IsDisposed && !token.IsCancellationRequested)
                    HandleDynamicPowerLimitChanged(trailing);
            }
        });
    }

    internal async Task HandleDynamicPowerLimitChangedAsync(string source, CancellationToken token = default)
    {
        try
        {
            if (IsDisposed || token.IsCancellationRequested || _stopToken.IsCancellationRequested)
                return;

            var refresh = RefreshDynamicPowerLimitsCore();

            if (Volatile.Read(ref _powerSourceTransitionDepth) > 0)
            {
                if (refresh.PowerLimitChanged)
                    SafeInvokeStateChanged();
                return;
            }

            bool acOnline = IsAcPower;
            var current = CurrentProfile;
            var clamped = current;

            if (ClampModeOverrideForTest != null)
            {
                clamped = ClampModeOverrideForTest(current, acOnline);
            }
            else if (refresh.Current.CanSetPowerMode)
            {
                if (RefreshDynamicPowerLimitsOverrideForTest != null)
                {
                    var allowed = refresh.Current.AllowedModes(acOnline);
                    if (allowed.Count > 0 && !allowed.Contains(current))
                        clamped = allowed.Contains(PowerProfile.Balanced) ? PowerProfile.Balanced : PowerProfile.Quiet;
                }
                else
                {
                    clamped = AcerWmiManager.ClampModeForSource(current, acOnline);
                }
            }

            if (clamped != current)
            {
                Logger.Info(
                    $"Engine: dynamic power-limit update ({source}) clamped mode {current} -> {clamped} " +
                    $"(ac={acOnline}, limitedOnAc={refresh.Current.IsPowerLimitedOnAc}).");
                bool applied = await SetPowerModeCoreAsync(
                    clamped,
                    showOsd: true,
                    trigger: $"power-limit:{source}",
                    notifyStateChanged: true,
                    expectedCurrentProfile: current,
                    expectedAcPower: acOnline,
                    abortIfPowerSourceTransitioning: true).ConfigureAwait(false);
                if (refresh.PowerLimitChanged && (!applied || CurrentProfile != clamped))
                    SafeInvokeStateChanged();
            }
            else if (refresh.PowerLimitChanged)
            {
                Logger.Info(
                    $"Engine: AC power-limit state changed ({refresh.Previous.IsPowerLimitedOnAc} -> " +
                    $"{refresh.Current.IsPowerLimitedOnAc}, source={source}); notifying UI.");
                SafeInvokeStateChanged();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Logger.Warn($"Engine: dynamic power-limit refresh failed (source={source}).", ex);
        }
    }

    private void HandlePowerSourceChanged(bool acOnline)
    {
        if (IsDisposed || _cts.IsCancellationRequested) return;

        IsAcPower = acOnline;
        var statusToken = _stopToken;
        Interlocked.Increment(ref _powerSourceTransitionDepth);
        bool scheduled = false;
        try
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    if (IsDisposed || statusToken.IsCancellationRequested)
                        return;
                    await HandlePowerSourceChangedAsync(acOnline, statusToken).ConfigureAwait(false);
                }
                finally
                {
                    Interlocked.Decrement(ref _powerSourceTransitionDepth);
                }
            });
            scheduled = true;
        }
        finally
        {
            if (!scheduled)
                Interlocked.Decrement(ref _powerSourceTransitionDepth);
        }
    }

    internal async Task HandlePowerSourceChangedAsync(bool acOnline, CancellationToken token = default)
    {
        try
        {
            IsAcPower = acOnline;
            Logger.Info($"Engine: power source changed -> {(acOnline ? "AC" : "Battery")}.");

            if (!acOnline && (Telemetry.CalibrationRunning || IsCalibrationActiveForBatteryLimitGuard()))
            {
                try
                {
                    var result = await BatteryCalibrationManager.HandleAcUnpluggedAsync().ConfigureAwait(false);
                    SetCalibrationTelemetryState(running: false, statusText: null, notifyKeepAwake: true);
                    if (result.Restored80Limit)
                    {
                        BatteryLimit80Enabled = true;
                        _hasSavedBatteryLimit80 = true;
                    }
                    SafeInvokeStateChanged();
                }
                catch (Exception ex)
                {
                    Logger.Warn("Engine: failed to finalize battery calibration on AC unplug.", ex);
                }
            }

            if (!SkipHostSideEffectsForTest || RefreshDynamicPowerLimitsOverrideForTest != null)
                RefreshDynamicPowerLimitsCore();

            if (!SkipHostSideEffectsForTest)
            {
                DisplayManager.Apply(acOnline);
                CurrentRefreshHz = DisplayManager.GetCurrentRefreshRate();
            }

            var autoScene = SkipHostSideEffectsForTest ? null : SceneStore.AutoSwitchScene(acOnline);
            if (autoScene != null)
            {
                await ApplySceneAsync(autoScene).ConfigureAwait(false);
            }
            else
            {
                var clamped = ClampModeForCurrentSource(CurrentProfile, acOnline);
                await SetPowerModeAsync(clamped, showOsd: !SkipHostSideEffectsForTest, trigger: "power-change").ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Logger.Warn("Engine: AC/Battery transition handler failed.", ex);
        }
    }

    public void RefreshNitroKeyInterception()
    {
        if (IsSimulationMode) return;
        _inputEvents.RefreshNitroKeyInterception();
    }

    public void RegisterHotkeys()
    {
        if (IsSimulationMode) return;
        _inputEvents.RegisterHotkeys();
    }

    private void RestoreLightingOnResume()
    {
        try
        {
            if (SkipHostSideEffectsForTest &&
                SetKeyboardAutoOffOverrideForTest == null &&
                RestoreLightingOnResumeOverrideForTest == null)
            {
                return;
            }

            if (_hasSavedKeyboardAutoOff && IsKeyboardAutoOffAvailable)
            {
                int? liveBrightness = null;
                KeyboardAutoOffWriteStatus status;
                if (SetKeyboardAutoOffOverrideForTest != null)
                {
                    status = SetKeyboardAutoOffOverrideForTest(KeyboardAutoOff, null);
                }
                else if (!SkipHostSideEffectsForTest)
                {
                    status = AcerWmiManager.SetKeyboardAutoOffDetailed(KeyboardAutoOff, brightness: null, out liveBrightness);
                }
                else
                {
                    status = KeyboardAutoOffWriteStatus.TransportUnavailable;
                }

                if (status == KeyboardAutoOffWriteStatus.Applied && liveBrightness.HasValue)
                {
                    KeyboardBrightness = AcerWmiManager.NearestKeyboardBrightness(liveBrightness.Value);
                }
                else if (status == KeyboardAutoOffWriteStatus.FirmwareRefused)
                {
                    KeyboardAutoOffRefused = true;
                    SaveSetting(KeyboardTimeoutRefusedKey, 1);
                }
            }

            if (LightingSync.IsRunning)
                return;

            var syncVal = SettingsManager.Get("KbSyncEnabled", -1);
            var syncOn = syncVal >= 0 ? syncVal == 1 : SettingsManager.Get("KbScreenSync", 0) == 1;
            if (syncOn)
                return;

            if (IsRgbKeyboard && WindowsDynamicLighting.IsEnabled())
            {
                Logger.Info("Engine: Windows 11 Dynamic Lighting is active; skipping RGB restore on resume.");
                return;
            }

            if (RestoreLightingOnResumeOverrideForTest != null)
            {
                RestoreLightingOnResumeOverrideForTest(true);
                return;
            }

            if (SkipHostSideEffectsForTest)
                return;

            LightingPresetRestorer.RestoreSavedPreset(forceNudge: true, respectDynamicLighting: true);
        }
        catch (Exception ex)
        {
            Logger.Warn("Engine: resume lighting restore failed.", ex);
        }
    }

    private void CancelPendingPostModeLighting()
    {
        CancellationTokenSource? previousCts;
        lock (_lightingReapplyGate)
        {
            Interlocked.Increment(ref _lightingReapplyGeneration);
            previousCts = _lightingReapplyCts;
            _lightingReapplyCts = null;
        }

        if (previousCts != null)
        {
            try { previousCts.Cancel(); }
            catch (ObjectDisposedException) { }
            catch { }
        }
    }

    private void SchedulePostModeLighting(PowerProfile profile)
    {
        CancellationTokenSource? previousCts;
        bool shouldFlash;
        long gen;

        lock (_lightingReapplyGate)
        {
            if (IsDisposed || _cts.IsCancellationRequested) return;

            gen = Interlocked.Increment(ref _lightingReapplyGeneration);
            previousCts = _lightingReapplyCts;
            var nextCts = CancellationTokenSource.CreateLinkedTokenSource(_stopToken);
            _lightingReapplyCts = nextCts;
            var token = nextCts.Token;

            shouldFlash = _lastBlinkedMode != profile && SettingsManager.Get("KbBlinkOnMode", true);
            if (shouldFlash)
            {
                _lastBlinkedMode = profile;
                SaveSetting("LastBlinkedMode", profile.ToString());
            }

            var delayMs = Math.Max(0, PostModeLightingDelayMsForTest);
            PendingPostModeLightingTaskForTest = Task.Run(async () =>
            {
                try
                {
                    if (delayMs > 0)
                        await Task.Delay(delayMs, token).ConfigureAwait(false);
                    if (token.IsCancellationRequested || IsDisposed || Interlocked.Read(ref _lightingReapplyGeneration) != gen)
                        return;

                    Logger.Info($"Engine: reapplying saved keyboard lighting preset after mode switch to {profile}.");
                    if (ReapplySavedPresetOverrideForTest != null)
                        ReapplySavedPresetOverrideForTest(true);
                    else
                        LightingSync.ReapplySavedPreset(forceNudge: true);
                }
                catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) { }
                catch (Exception ex)
                {
                    Logger.Warn("Engine: post-mode lighting reapply failed.", ex);
                }
                finally
                {
                    lock (_lightingReapplyGate)
                    {
                        if (ReferenceEquals(_lightingReapplyCts, nextCts))
                            _lightingReapplyCts = null;
                    }
                    nextCts.Dispose();
                }
            });
        }

        if (previousCts != null)
        {
            try { previousCts.Cancel(); }
            catch (ObjectDisposedException) { }
            catch { }
        }

        if (shouldFlash)
        {
            var stopToken = _stopToken;
            _ = Task.Run(() =>
            {
                if (stopToken.IsCancellationRequested || IsDisposed) return;
                if (FlashForModeOverrideForTest != null)
                    FlashForModeOverrideForTest(profile);
                else
                    AcerWmiManager.FlashForMode(profile);
            }, stopToken);
        }
    }

    private void OnSettingsImported()
    {
        if (IsDisposed) return;
        InvalidateCurveCache();
        bool prevOverlay = OverlayEnabled;
        if (_previewMode)
        {
            OverlayEnabled = SettingsManager.Get(TelemetryOverlayForm.VisibleSettingKey, OverlayEnabled ? 1 : 0) == 1;
            SyncOverlayAfterImport(prevOverlay);
            StateChanged?.Invoke();
            return;
        }
        LoadSavedPreferences();
        SyncOverlayAfterImport(prevOverlay);
        if (!IsSimulationMode)
        {
            _inputEvents.RegisterHotkeys();
            _inputEvents.RefreshNitroKeyInterception();
            _appProfiles.RestartWatcher();
        }
        StateChanged?.Invoke();
    }

    internal void SyncOverlayAfterImport(bool prevOverlay)
    {
        if (OverlayEnabled != prevOverlay)
            ToggleOverlayRequested?.Invoke(OverlayEnabled);
        else if (OverlayEnabled)
            RefreshOverlay();
    }

    private static string SafeGetModelName()
    {
        try
        {
            var m = SystemInfoManager.GetSystemModel();
            return string.IsNullOrWhiteSpace(m) ? "Acer Nitro" : m;
        }
        catch { return "Acer Nitro"; }
    }

    private static IReadOnlyList<int> LoadSupportedRefreshRates()
    {
        try
        {
            var rates = DisplayManager.GetSupportedRefreshRates();
            return rates.Count > 0 ? rates : new[] { 60, 165 };
        }
        catch { return new[] { 60, 165 }; }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        // 1. Stop poll timer
        _telemetryPoller.Dispose();

        // 2. Cancel lighting/SMU reapply CTS and cancel main _cts BEFORE restoring Auto fans
        CancelPendingPostModeLighting();
        CancelPendingDeferredAmdSmu();

        try { _cts.Cancel(); } catch { }

        // 3. Unhook events and detach anti-cheat coordinator
        AppEvents.SettingsImported -= OnSettingsImported;
        _inputEvents.UnhookEvents();
        _appProfiles.UnhookEvents();
        _antiCheat.Dispose();

        // 4. Restore Auto fans cleanly under _powerGate
        _autoFanReassertFailures = 0;
        _lastAppliedAntiThrottleSpeeds = null;
        if (!_previewMode && (CurrentFanMode == AppFanMode.Custom || _antiThrottleOverridingAuto || _pendingAutoFanReassert))
        {
            _antiThrottleOverridingAuto = false;
            _pendingAutoFanReassert = false;
            try
            {
                bool acquired = _powerGate.Wait(TimeSpan.FromSeconds(2));
                try
                {
                    if (acquired)
                    {
                        _antiThrottle.Reset();
                        _autoFanReassertFailures = 0;
                    }
                    var restoreTask = SetFansHardwareAsync(FanProfile.Auto, settleDelayMs: 0, CancellationToken.None);
                    bool completed = restoreTask.Wait(TimeSpan.FromSeconds(2));
                    bool ok = completed && restoreTask.IsCompletedSuccessfully && restoreTask.Result;
                    LogFanStateTransition(
                        AppFanMode.Auto,
                        antiThrottleActive: false,
                        fansLocked: AcerWmiManager.FansLockedForMode(CurrentProfile),
                        CurrentProfile,
                        trigger: "dispose",
                        writeSucceeded: ok,
                        isTick: false);
                }
                finally
                {
                    if (acquired) _powerGate.Release();
                }
            }
            catch (Exception ex)
            {
                Logger.Warn("Engine: failed to restore Auto fans on dispose.", ex);
            }
        }

        // 5. Mark CrashGuard clean and dispose watchers/hooks/GPU manager (never dispose gates or _cts)
        if (!_previewMode && !IsSimulationMode)
        {
            try { CrashGuard.MarkCleanOnManualTrayExit(); } catch { }
        }

        _appProfiles.Dispose();
        _inputEvents.Dispose();
        _gpuManager?.Dispose();
    }
}
