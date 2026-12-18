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
    public static string RgbZoneKey(int zone) => $"KeyboardRgbZone{Math.Clamp(zone, 1, AcerKeyboard.ZoneCount)}";
    public const string CoolBoostKey = "CoolBoostEnabled";
    public const string AntiThrottleEnabledKey = "AntiThrottleEnabled";
    public const string AntiThrottleTempKey = "AntiThrottleTempC";
    public const string FanRampPresetKey = "FanRampPreset";
    public const string KeepAwakeKey = "KeepAwakeEnabled";
    internal const int PowerModeFanSettleMs = AcerFanTelemetryService.PowerModeFanSettleMs;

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
    private readonly AntiThrottleController _antiThrottle = new();
    private readonly FanRampState _cpuRamp = new();
    private readonly FanRampState _gpuRamp = new();
    private readonly object _curveCacheGate = new();
    private readonly object _lightingReapplyGate = new();
    private readonly object _fanLogGate = new();
    private readonly Dictionary<PowerProfile, List<FanPoint>> _cpuCurveCache = new();
    private readonly Dictionary<PowerProfile, List<FanPoint>> _gpuCurveCache = new();
    private string _fanRampPreset = FanRamp.Balanced;
    private DateTime _lastCurveApplyUtc = DateTime.MinValue;
    private volatile bool _antiThrottleOverridingAuto;
    private (AppFanMode EffectiveMode, bool AntiThrottleActive, bool FansLocked)? _lastLoggedFanState;
    private bool _fanWriteFailureLogged;
    private CancellationTokenSource? _lightingReapplyCts;
    private PowerProfile? _lastBlinkedMode;

    private readonly TelemetryPoller _telemetryPoller;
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
            ModelName = SafeGetModelName();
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
            RgbEffectsWritable = KeyboardLighting.EffectsWritable;
            RgbZoneCount = IsRgbKeyboard ? Math.Max(1, KeyboardLighting.ZoneCount) : 1;
            CoolBoostSupported = AcerWmiManager.CoolBoostSupported;
        }
    }

    public bool IsPreviewMode => _previewMode;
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
    public bool RgbEffectsWritable { get; private set; }
    public int RgbZoneCount { get; private set; } = AcerKeyboard.ZoneCount;
    public bool RgbPerZoneMode { get; private set; }
    public KeyboardEffect CurrentRgbEffect { get; private set; } = KeyboardEffect.Static;
    public Color CurrentRgbColor { get; private set; } = NTheme.NitroOrangeAccent;
    public Color[] CurrentRgbZoneColors { get; private set; } = CreateUniformZoneColors(NTheme.NitroOrangeAccent);
    public int RgbBrightness { get; private set; } = 100;
    public bool CoolBoostSupported { get; private set; }
    public bool CoolBoostEnabled { get; private set; }
    public bool CalibrationSupported { get; private set; } = true;

    public IReadOnlyList<PowerProfile> GetAllowedModes(bool isAc) =>
        _previewMode
            ? PreviewStateFactory.GetAllowedModes(_previewProfile, isAc)
            : AcerWmiManager.AllowedProfileChoices(isAc);

    public PowerProfile CurrentProfile { get; private set; } = PowerProfile.Balanced;
    public AppFanMode CurrentFanMode { get; private set; } = AppFanMode.Auto;
    public bool IsFanModeLocked => AcerWmiManager.FansLockedForMode(CurrentProfile);
    public AppFanMode EffectiveFanMode => ResolveEffectiveFanMode(CurrentProfile, CurrentFanMode);
    public bool IsAcPower { get; private set; } = true;
    public bool GpuMuxSupported { get; private set; } = true;
    public GpuMuxMode CurrentMuxMode { get; private set; } = GpuMuxMode.Hybrid;
    public bool WhisperModeEnabled { get; private set; }
    public RefreshMode CurrentRefreshMode { get; private set; } = RefreshMode.Auto;
    public int CurrentRefreshHz { get; private set; } = 165;
    public bool LcdOverdriveSupported { get; private set; } = true;
    public bool LcdOverdriveEnabled { get; private set; } = true;
    public int KeyboardBrightness { get; private set; } = 50;
    public bool KeyboardAutoOff { get; private set; } = true;
    public bool KeyboardAutoOffSupported { get; private set; } = true;
    public bool KeyboardAutoOffRefused { get; private set; }
    public bool IsKeyboardAutoOffAvailable => KeyboardAutoOffSupported && !KeyboardAutoOffRefused;
    public string CurrentDtsPreset { get; private set; } = "APO4-Automatic";
    public bool DtsAvailable { get; private set; } = true;
    public bool BatteryLimit80Enabled { get; private set; } = true;
    public SystemInfoManager.BatteryHealthInfo? BatteryHealth { get; private set; }
    public bool UsbChargingSupported { get; private set; }
    public bool UsbChargingEnabled { get; private set; }
    public int UsbChargingFloor { get; private set; } = 20;
    public bool KeepAwakeEnabled { get; private set; }
    public bool WinKeyLocked { get; private set; }
    public bool OverlayEnabled { get; private set; }
    public bool OsdToastsEnabled { get; private set; } = true;
    public bool FnOsdEnabled { get; private set; } = true;
    public bool AntiThrottleEnabled { get; private set; }
    public int AntiThrottleThresholdC { get; private set; } = 90;
    public string FanRampPreset
    {
        get { lock (_curveCacheGate) return _fanRampPreset; }
    }
    public string? ActiveSceneId { get; private set; }
    public TuningDomains RecoveredCrashDomains { get; private set; } = TuningDomains.None;

    internal bool IsAntiThrottleOverridingAuto => _antiThrottleOverridingAuto;
    internal void SetAntiThrottleOverrideForTest(bool active) => _antiThrottleOverridingAuto = active;
    internal Func<PowerProfile, Task>? SetPowerModeOverrideForTest { get; set; }
    internal Func<FanProfile, Task<bool>>? SetFansOverrideForTest { get; set; }
    internal Func<FanProfile, int, CancellationToken, Task<bool>>? SetFansWithSettleOverrideForTest { get; set; }
    internal Func<int, int, Task<bool>>? SetCustomFansOverrideForTest { get; set; }
    internal Func<int, int, int, CancellationToken, Task<bool>>? SetCustomFansWithSettleOverrideForTest { get; set; }
    internal Func<IReadOnlyList<KeyboardColor>, int, bool>? SetRgbZoneColorsOverrideForTest { get; set; }
    internal Func<KeyboardEffect, int, int, bool, KeyboardColor, bool>? SetRgbEffectOverrideForTest { get; set; }
    internal Func<bool, int?, KeyboardAutoOffWriteStatus>? SetKeyboardAutoOffOverrideForTest { get; set; }
    internal Action<string, object>? SaveSettingOverrideForTest { get; set; }
    internal bool SkipHostSideEffectsForTest { get; set; }
    internal SemaphoreSlim PowerGateForTest => _powerGate;

    internal void SetKeyboardAutoOffStateForTest(bool supported, bool refused, bool enabled)
    {
        KeyboardAutoOffSupported = supported;
        KeyboardAutoOffRefused = refused;
        KeyboardAutoOff = enabled;
        StateChanged?.Invoke();
    }
    internal Task HandleTelemetrySnapshotForTestAsync(NTelemetrySnapshot snapshot, CancellationToken ct = default) =>
        HandleTelemetrySnapshotAsync(snapshot, ct);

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

        Logger.Info($"Engine: starting {AppIdentity.ProductName} on {ModelName}.");
        HotkeyDefaults.EnsureSeeded();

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

        if (HasNvidiaGpu)
            _gpuManager = new NvidiaGpuManager();
        LoadSavedPreferences();
        ReadInitialHardwareState();

        // Start hardware/firmware input hooks, global hotkeys, system power watcher, and mic pin guard
        _inputEvents.Start(IsAcPower, WinKeyLocked);

        // Start per-app process watcher and push-based Auto Anti-Cheat coordinator
        _appProfiles.Start();
        _antiCheat.Start();

        // Apply Keep Awake state on UI thread
        KeepAwakeRequested?.Invoke(KeepAwakeEnabled, false);

        // Apply saved startup tuning in background
        _ = Task.Run(ApplyStartupHardwareAsync);

        // Start 1.5s telemetry + fan curve loop
        _telemetryPoller.Start();
        StateChanged?.Invoke();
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
        RgbEffectsWritable = state.RgbEffectsWritable;
        RgbZoneCount = state.IsRgbKeyboard ? Math.Clamp(state.RgbZoneCount, 1, AcerKeyboard.ZoneCount) : 1;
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
        BatteryLimit80Enabled = state.BatteryLimit80Enabled;
        BatteryHealth = state.BatteryHealth;
        UsbChargingSupported = state.UsbChargingSupported;
        UsbChargingEnabled = state.UsbChargingEnabled;
        UsbChargingFloor = state.UsbChargingFloor;
        KeepAwakeEnabled = state.KeepAwakeEnabled;
        WinKeyLocked = state.WinKeyLocked;
        OverlayEnabled = state.OverlayEnabled;
        OsdToastsEnabled = state.OsdToastsEnabled;
        PreviewAcerServices = state.PreviewAcerServices;
        Telemetry = state.Telemetry;
    }

    private void LoadSavedPreferences()
    {
        IsAcPower = SystemInformation.PowerStatus.PowerLineStatus == PowerLineStatus.Online;
        _inputEvents.SyncAcOnline(IsAcPower);

        var savedMode = (PowerProfile)SettingsManager.Get("LastPowerProfile", (int)PowerProfile.Balanced);
        CurrentProfile = AcerWmiManager.ClampModeForSource(savedMode, IsAcPower);

        CurrentFanMode = (AppFanMode)SettingsManager.Get(FanModeKey, (int)AppFanMode.Auto);
        WhisperModeEnabled = HasNvidiaGpu && SettingsManager.Get(WhisperModeKey, 0) == 1;
        BatteryLimit80Enabled = SettingsManager.Get(BatteryLimit80Key, 0) == 1;
        KeepAwakeEnabled = SettingsManager.Get(KeepAwakeKey, 0) == 1;
        KeyboardBrightness = AcerWmiManager.NearestKeyboardBrightness(SettingsManager.Get(KeyboardBrightnessKey, 50));
        KeyboardAutoOff = SettingsManager.Get(KeyboardAutoOffKey, 1) == 1;
        KeyboardAutoOffRefused = SettingsManager.Get(KeyboardTimeoutRefusedKey, 0) == 1;
        CurrentRgbEffect = AcerKeyboard.ParseEffect(SettingsManager.Get(RgbEffectKey, "Static"));
        var rgbHex = KeyboardColor.FromHex(SettingsManager.Get(RgbColorKey, "#FF6B00"));
        CurrentRgbColor = Color.FromArgb(rgbHex.R, rgbHex.G, rgbHex.B);
        RgbPerZoneMode = SettingsManager.Get(RgbPerZoneKey, 0) == 1;
        var defaultZoneHex = rgbHex.ToHex();
        var loadedZones = new Color[AcerKeyboard.ZoneCount];
        for (int i = 0; i < loadedZones.Length; i++)
        {
            var raw = SettingsManager.Get(RgbZoneKey(i + 1), defaultZoneHex);
            var kc = string.IsNullOrWhiteSpace(raw) ? rgbHex : KeyboardColor.FromHex(raw);
            loadedZones[i] = Color.FromArgb(kc.R, kc.G, kc.B);
        }
        CurrentRgbZoneColors = loadedZones;
        RgbBrightness = Math.Clamp(SettingsManager.Get(RgbBrightnessKey, 100), 0, 100);
        CoolBoostEnabled = SettingsManager.Get(CoolBoostKey, 0) == 1;
        OverlayEnabled = SettingsManager.Get(TelemetryOverlayForm.VisibleSettingKey, 0) == 1;
        OsdToastsEnabled = SettingsManager.Get(OsdToastsEnabledKey, 1) == 1;
        FnOsdEnabled = SettingsManager.Get(FnOsdEnabledKey, 1) == 1;
        LoadAntiThrottlePreferences();
        var rampPreset = NormalizeFanRampPreset(SettingsManager.Get(FanRampPresetKey, FanRamp.Balanced));
        lock (_curveCacheGate)
        {
            _fanRampPreset = rampPreset;
        }
        ActiveSceneId = SettingsManager.Get("ActiveScene", "");
    }

    internal void LoadAntiThrottlePreferences()
    {
        AntiThrottleEnabled = SettingsManager.Get(AntiThrottleEnabledKey, 0) == 1;
        AntiThrottleThresholdC = Math.Clamp(SettingsManager.Get(AntiThrottleTempKey, 90), 75, 98);
    }

    private void ReadInitialHardwareState()
    {
        try
        {
            CurrentRefreshMode = DisplayManager.GetMode();
            CurrentRefreshHz = DisplayManager.GetCurrentRefreshRate();
        }
        catch { }

        _ = Task.Run(async () =>
        {
            if (IsDisposed || _stopToken.IsCancellationRequested) return;

            try
            {
                var ecMode = AcerWmiManager.GetEcPowerMode();
                if (ecMode.HasValue)
                    CurrentProfile = AcerWmiManager.ClampModeForSource(ecMode.Value, IsAcPower);
            }
            catch { }

            try
            {
                var od = AcerWmiManager.GetLcdOverdrive();
                if (od.HasValue)
                {
                    LcdOverdriveSupported = od.Value.Supported;
                    LcdOverdriveEnabled = od.Value.On;
                }
            }
            catch { }

            try
            {
                var kbd = AcerWmiManager.GetKeyboardBacklightState();
                if (kbd.HasValue)
                {
                    KeyboardBrightness = AcerWmiManager.NearestKeyboardBrightness(kbd.Value.Brightness);
                    KeyboardAutoOff = kbd.Value.TimeoutSeconds > 0;
                    KeyboardAutoOffSupported = true;
                }
                else
                {
                    var autoOff = AcerWmiManager.GetKeyboardAutoOff();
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
            }
            catch { KeyboardAutoOffSupported = false; }

            try
            {
                var cb = AcerWmiManager.GetCoolBoost();
                if (cb.HasValue) CoolBoostEnabled = cb.Value;
            }
            catch { }

            try
            {
                var cal = AcerWmiManager.GetBatteryCalibration();
                CalibrationSupported = cal is { Supported: true };
            }
            catch { CalibrationSupported = false; }

            if (HasNvidiaGpu)
            {
                try
                {
                    if (NvidiaDds.IsSupported() == true)
                    {
                        IsAdvancedOptimus = true;
                        GpuMuxSupported = false;
                    }
                    else
                    {
                        var mux = await GpuMux.ReadAsync().ConfigureAwait(false);
                        if (mux.HasValue)
                        {
                            GpuMuxSupported = mux.Value.Mask != 0;
                            CurrentMuxMode = (GpuMuxMode)mux.Value.Mode;
                        }
                        else
                        {
                            GpuMuxSupported = false;
                        }
                    }
                }
                catch { GpuMuxSupported = false; }
            }
            else
            {
                GpuMuxSupported = false;
            }

            try
            {
                var dts = DtsTrueHarmony.Read();
                if (dts != null)
                {
                    DtsAvailable = true;
                    CurrentDtsPreset = dts.CurrentBase;
                }
                else
                {
                    DtsAvailable = false;
                }
            }
            catch { DtsAvailable = false; }

            try
            {
                BatteryHealth = SystemInfoManager.GetBatteryHealth();
            }
            catch { }

            try
            {
                var usb = AcerWmiManager.GetUsbCharging();
                if (usb.HasValue)
                {
                    UsbChargingSupported = true;
                    UsbChargingEnabled = usb.Value.On;
                    if (usb.Value.Floor is > 0) UsbChargingFloor = usb.Value.Floor.Value;
                }
            }
            catch { }

            if (!IsDisposed && !_stopToken.IsCancellationRequested)
                StateChanged?.Invoke();
        });
    }

    private async Task ApplyStartupHardwareAsync()
    {
        try
        {
            await _powerGate.WaitAsync(_stopToken).ConfigureAwait(false);
            try
            {
                await SetPowerModeHardwareAsync(CurrentProfile).ConfigureAwait(false);
                await CpuPowerManager.ApplyProfileLimitsAsync(CurrentProfile, IsAcPower).ConfigureAwait(false);

                if (IsAmdCpu)
                    await AmdRyzenSmuManager.ReapplyIfManagedAsync(CurrentProfile, !IsAcPower, "startup").ConfigureAwait(false);
                else if (IsIntelCpu)
                {
                    CpuPowerCap.MigrateLegacyCap(CurrentProfile);
                    CpuPowerCap.Reassert(CurrentProfile, CpuPowerCap.TuningProfile(), modeChanged: false);
                }

                if (_gpuManager != null)
                    await _gpuManager.ApplyOnBootAsync(CurrentProfile).ConfigureAwait(false);

                if (HasNvidiaGpu)
                {
                    try { WhisperMode.Apply(WhisperModeEnabled); }
                    catch (Exception ex) { Logger.Warn("Engine: WhisperMode startup apply failed.", ex); }
                }

                if (CoolBoostSupported && CoolBoostEnabled)
                    AcerWmiManager.SetCoolBoost(true);

                await ApplyEffectiveFanModeLockedAsync(CurrentProfile, trigger: "startup", settleDelayMs: PowerModeFanSettleMs).ConfigureAwait(false);

                if (BatteryLimit80Enabled)
                    await AcerWmiManager.SetChargeLimitAsync(true).ConfigureAwait(false);

                DisplayManager.Apply(IsAcPower);
            }
            finally
            {
                _powerGate.Release();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Logger.Warn("Engine: startup hardware apply encountered an error.", ex);
        }
    }

    public Task SetPowerModeAsync(PowerProfile requested, bool showOsd = true, string trigger = "user") =>
        SetPowerModeCoreAsync(requested, showOsd, trigger, notifyStateChanged: true, targetFanMode: null);

    public Task SetPowerAndFanModeAsync(PowerProfile requested, AppFanMode fanMode, bool showOsd = true, string trigger = "user") =>
        SetPowerModeCoreAsync(requested, showOsd, trigger, notifyStateChanged: true, targetFanMode: fanMode);

    private void ApplyTargetFanModeState(AppFanMode mode, bool persistToSettings)
    {
        CurrentFanMode = mode;
        if (persistToSettings)
            SettingsManager.Save(FanModeKey, (int)mode);

        if (mode != AppFanMode.Custom)
        {
            _cpuRamp.Reset();
            _gpuRamp.Reset();
            _lastCurveApplyUtc = DateTime.MinValue;
            _antiThrottleOverridingAuto = false;
            _antiThrottle.Reset();
        }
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
        if (IsAmdCpu)
            await AmdRyzenSmuManager.ReapplyIfManagedAsync(clamped, !IsAcPower, trigger).ConfigureAwait(false);
        else if (IsIntelCpu)
            CpuPowerCap.Reassert(clamped, CpuPowerCap.TuningProfile(), modeChanged: true);

        if (_gpuManager != null)
        {
            await _gpuManager.ApplyPowerProfileOcAsync(clamped).ConfigureAwait(false);
            GpuThermalTarget.Reassert(clamped);
            GpuClockLimit.Reassert(clamped);
        }
    }

    private async Task SetPowerModeCoreAsync(
        PowerProfile requested,
        bool showOsd,
        string trigger,
        bool notifyStateChanged,
        AppFanMode? targetFanMode = null)
    {
        if (_previewMode && !SkipHostSideEffectsForTest)
        {
            if (IsDisposed || _stopToken.IsCancellationRequested) return;
            var previewAllowed = GetAllowedModes(IsAcPower);
            var previewClamped = previewAllowed.Contains(requested)
                ? requested
                : (previewAllowed.Contains(PowerProfile.Balanced) ? PowerProfile.Balanced : PowerProfile.Quiet);
            CurrentProfile = previewClamped;
            if (targetFanMode is { } previewFan && previewFan != AppFanMode.Leave)
                ApplyTargetFanModeState(previewFan, persistToSettings: false);
            if (!HasNvidiaGpu) WhisperModeEnabled = false;
            if (notifyStateChanged) StateChanged?.Invoke();
            if (showOsd) ModeOsdRequested?.Invoke(previewClamped, null);
            return;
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
            return;
        }

        try
        {
            if (IsDisposed || _stopToken.IsCancellationRequested) return;
            CurrentProfile = clamped;
            if (!SkipHostSideEffectsForTest)
                SettingsManager.Save("LastPowerProfile", (int)clamped);

            if (targetFanMode is { } resolvedFan && resolvedFan != AppFanMode.Leave)
                ApplyTargetFanModeState(resolvedFan, persistToSettings: !SkipHostSideEffectsForTest);

            await SetPowerModeHardwareAsync(clamped).ConfigureAwait(false);

            if (!SkipHostSideEffectsForTest)
                await ApplyPowerModeAuxiliaryHardwareLockedAsync(clamped, trigger).ConfigureAwait(false);

            await ApplyEffectiveFanModeLockedAsync(clamped, trigger, settleDelayMs: PowerModeFanSettleMs).ConfigureAwait(false);

            Logger.Info($"Engine: mode switched to {clamped} (trigger={trigger}, ac={IsAcPower}).");
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            Logger.Warn($"Engine: failed to set power mode {clamped}.", ex);
        }
        finally
        {
            _powerGate.Release();
        }

        if (!SkipHostSideEffectsForTest)
            SchedulePostModeLighting(clamped);
        if (notifyStateChanged) StateChanged?.Invoke();
        if (showOsd && OsdToastsEnabled)
            ModeOsdRequested?.Invoke(clamped, null);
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
            ApplyTargetFanModeState(mode, persistToSettings: true);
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
            ApplyTargetFanModeState(mode, persistToSettings: !SkipHostSideEffectsForTest);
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
                if (IsDisposed || _stopToken.IsCancellationRequested) return;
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
        if (AcerWmiManager.FansLockedForMode(profile))
        {
            _cpuRamp.Reset();
            _gpuRamp.Reset();
            _lastCurveApplyUtc = DateTime.MinValue;
            _antiThrottle.Reset();
            _antiThrottleOverridingAuto = false;
            bool ok = await SetFansHardwareAsync(FanProfile.Auto, settleDelayMs, _stopToken).ConfigureAwait(false);
            LogFanStateTransition(AppFanMode.Auto, antiThrottleActive: false, fansLocked: true, profile, trigger, ok, isTick: false);
            return;
        }

        switch (CurrentFanMode)
        {
            case AppFanMode.Auto:
            {
                _antiThrottle.Reset();
                _antiThrottleOverridingAuto = false;
                bool ok = await SetFansHardwareAsync(FanProfile.Auto, settleDelayMs, _stopToken).ConfigureAwait(false);
                LogFanStateTransition(AppFanMode.Auto, antiThrottleActive: false, fansLocked: false, profile, trigger, ok, isTick: false);
                break;
            }
            case AppFanMode.Max:
            {
                _antiThrottle.Reset();
                _antiThrottleOverridingAuto = false;
                bool ok = await SetFansHardwareAsync(FanProfile.Max, settleDelayMs, _stopToken).ConfigureAwait(false);
                LogFanStateTransition(AppFanMode.Max, antiThrottleActive: false, fansLocked: false, profile, trigger, ok, isTick: false);
                break;
            }
            case AppFanMode.Custom:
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
        var profile = profileOverride ?? CurrentProfile;
        if (AcerWmiManager.FansLockedForMode(profile)) return;

        var cpuCurve = GetCpuCurve(profile);
        var gpuCurve = GetGpuCurve(profile);

        int cpuTemp = Telemetry.CpuTempC > 0 ? Telemetry.CpuTempC : 50;
        int gpuTemp = Telemetry.GpuTempC > 0 ? Telemetry.GpuTempC : 45;

        int cpuTarget = FanCurveHelper.InterpolateSpeed(cpuCurve, cpuTemp);
        int gpuTarget = FanCurveHelper.InterpolateSpeed(gpuCurve, gpuTemp);

        bool antiThrottleBoosting = false;
        if (AntiThrottleEnabled)
        {
            double gpuForAt = Telemetry.GpuSleepingD3 ? 0 : gpuTemp;
            var at = _antiThrottle.Evaluate(cpuTemp, gpuForAt, AntiThrottleThresholdC);
            if (at.ShouldOverrideAuto)
            {
                antiThrottleBoosting = true;
                cpuTarget = Math.Max(cpuTarget, at.CpuBoostPercent);
                gpuTarget = Math.Max(gpuTarget, at.GpuBoostPercent);
            }
        }

        int rate = FanRamp.PerSecondFor(FanRampPreset);
        var now = DateTime.UtcNow;
        var elapsed = ClampCurveElapsed(now, _lastCurveApplyUtc);
        _lastCurveApplyUtc = now;
        cpuTarget = _cpuRamp.Next(cpuTarget, cpuTemp, rate, elapsed, FanRamp.Hold, now);
        gpuTarget = _gpuRamp.Next(gpuTarget, gpuTemp, rate, elapsed, FanRamp.Hold, now);

        bool ok = await SetCustomFansHardwareAsync(
            FanSafety.Clamp(cpuTarget),
            FanSafety.Clamp(gpuTarget),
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
        LcdOverdriveEnabled = enable;
        if (!_previewMode)
            AcerWmiManager.SetLcdOverdrive(enable);
        StateChanged?.Invoke();
    }

    public void SetKeyboardBrightness(int pct)
    {
        int snapped = AcerWmiManager.NearestKeyboardBrightness(pct);
        KeyboardBrightness = snapped;
        SettingsManager.Save(KeyboardBrightnessKey, snapped);
        if (!_previewMode)
            AcerWmiManager.SetKeyboardBrightness(snapped, verify: false);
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
            SaveSetting(KeyboardAutoOffKey, enable ? 1 : 0);
            StateChanged?.Invoke();
            return true;
        }

        var status = SetKeyboardAutoOffOverrideForTest != null
            ? SetKeyboardAutoOffOverrideForTest(enable, KeyboardBrightness)
            : AcerWmiManager.SetKeyboardAutoOffDetailed(enable, KeyboardBrightness);

        if (status == KeyboardAutoOffWriteStatus.Applied)
        {
            KeyboardAutoOff = enable;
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
        if (zoneIndex < 0 || zoneIndex >= AcerKeyboard.ZoneCount)
            return false;

        if (CurrentRgbZoneColors.Length != AcerKeyboard.ZoneCount)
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
        var zones = new Color[AcerKeyboard.ZoneCount];
        Array.Fill(zones, color);
        return zones;
    }

    private static Color[] NormalizeZoneColors(Color[]? source, Color fallback)
    {
        var zones = new Color[AcerKeyboard.ZoneCount];
        for (int i = 0; i < zones.Length; i++)
            zones[i] = source is not null && i < source.Length ? source[i] : fallback;
        return zones;
    }

    private static KeyboardColor[] ToKeyboardColors(IReadOnlyList<Color> colors)
    {
        var result = new KeyboardColor[AcerKeyboard.ZoneCount];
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

    public async Task SetBatteryLimit80Async(bool enable)
    {
        BatteryLimit80Enabled = enable;
        SettingsManager.Save(BatteryLimit80Key, enable ? 1 : 0);
        if (!_previewMode)
        {
            await AcerWmiManager.SetChargeLimitAsync(enable).ConfigureAwait(false);
        }
        StateChanged?.Invoke();
    }

    public async Task<(bool Ok, string Message)> ToggleBatteryCalibrationAsync()
    {
        if (_previewMode)
            return (true, "Preview calibration toggled");

        if (Telemetry.CalibrationRunning)
        {
            var res = await BatteryCalibrationManager.StopAsync().ConfigureAwait(false);
            StateChanged?.Invoke();
            return res;
        }
        else
        {
            var res = await BatteryCalibrationManager.StartAsync().ConfigureAwait(false);
            StateChanged?.Invoke();
            return res;
        }
    }

    public void SetWinKeyLock(bool locked, bool showOsd = true)
    {
        WinKeyLocked = locked;
        _inputEvents.SetWinKeyLocked(locked);
        StateChanged?.Invoke();
        if (showOsd && OsdToastsEnabled)
        {
            EmitStatusOsd(
                Loc.Get("NH_OsdWinLockTitle"),
                locked ? Loc.Get("NH_OsdWinLockOn") : Loc.Get("NH_OsdWinLockOff"));
        }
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

    public void EnforceMicPins() => _inputEvents.EnforceMicPins();

    public void RefreshMicWatcher() => _inputEvents.RefreshMicWatcher();

    public void SetAntiThrottle(bool enabled, int thresholdC)
    {
        AntiThrottleEnabled = enabled;
        AntiThrottleThresholdC = Math.Clamp(thresholdC, 75, 98);
        if (!SkipHostSideEffectsForTest)
        {
            SettingsManager.Save(AntiThrottleEnabledKey, enabled ? 1 : 0);
            SettingsManager.Save(AntiThrottleTempKey, AntiThrottleThresholdC);
        }

        if (!enabled)
        {
            _antiThrottle.Reset();
            if (_antiThrottleOverridingAuto)
            {
                _antiThrottleOverridingAuto = false;
                if (!_previewMode && !IsDisposed && CurrentFanMode == AppFanMode.Auto)
                {
                    var token = _stopToken;
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await _powerGate.WaitAsync(token).ConfigureAwait(false);
                            try
                            {
                                if (!IsDisposed && !token.IsCancellationRequested && CurrentFanMode == AppFanMode.Auto && !_antiThrottleOverridingAuto)
                                {
                                    bool ok = await SetFansHardwareAsync(FanProfile.Auto, settleDelayMs: 0, token).ConfigureAwait(false);
                                    LogFanStateTransition(
                                        AppFanMode.Auto,
                                        antiThrottleActive: false,
                                        fansLocked: AcerWmiManager.FansLockedForMode(CurrentProfile),
                                        CurrentProfile,
                                        trigger: "anti-throttle:off",
                                        writeSucceeded: ok,
                                        isTick: false);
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
            }
        }

        StateChanged?.Invoke();
    }

    public async Task ApplySceneAsync(Scene scene)
    {
        if (scene == null || IsDisposed || _stopToken.IsCancellationRequested) return;
        ActiveSceneId = scene.Id;
        if (!SkipHostSideEffectsForTest)
            SceneStore.SetActive(scene.Id);

        AppFanMode? sceneFan = scene.SetFan && scene.Fan != AppFanMode.Leave ? scene.Fan : null;

        if (_previewMode && !SkipHostSideEffectsForTest)
        {
            if (scene.SetProfile) CurrentProfile = scene.Profile;
            if (sceneFan is { } previewFan) ApplyTargetFanModeState(previewFan, persistToSettings: false);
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
                targetFanMode: sceneFan).ConfigureAwait(false);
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
                SettingsManager.Save($"GpuCore_{targetProfile}", scene.GpuCore);
                SettingsManager.Save($"GpuMem_{targetProfile}", scene.GpuMemory);
                _gpuManager.TrySetClocks(scene.GpuCore, scene.GpuMemory, out _, $"scene:{scene.Name}");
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

    void ITelemetryHost.UpdateAcPower(bool isAcPower) => IsAcPower = isAcPower;

    Task ITelemetryHost.HandleTelemetrySnapshotAsync(NTelemetrySnapshot snapshot, CancellationToken cancellationToken) =>
        HandleTelemetrySnapshotAsync(snapshot, cancellationToken);

    private async Task HandleTelemetrySnapshotAsync(NTelemetrySnapshot snapshot, CancellationToken ct)
    {
        if (IsDisposed || ct.IsCancellationRequested) return;

        Telemetry = snapshot;

        KeepAwakeRequested?.Invoke(KeepAwakeEnabled, snapshot.CalibrationRunning);

        // Apply custom fan curve or anti-throttle boost when needed
        bool fansLocked = AcerWmiManager.FansLockedForMode(CurrentProfile);
        if (fansLocked)
        {
            if (_antiThrottleOverridingAuto && await _powerGate.WaitAsync(0, ct).ConfigureAwait(false))
            {
                try
                {
                    if (IsDisposed || ct.IsCancellationRequested) return;
                    if (AcerWmiManager.FansLockedForMode(CurrentProfile) && _antiThrottleOverridingAuto)
                    {
                        _antiThrottle.Reset();
                        _antiThrottleOverridingAuto = false;
                        bool ok = await SetFansHardwareAsync(FanProfile.Auto, settleDelayMs: 0, ct).ConfigureAwait(false);
                        LogFanStateTransition(
                            AppFanMode.Auto,
                            antiThrottleActive: false,
                            fansLocked: true,
                            CurrentProfile,
                            trigger: "mode-lock",
                            writeSucceeded: ok,
                            isTick: true);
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
                        await ApplyCustomCurveForCurrentTempsAsync(CurrentProfile, trigger: "tick", settleDelayMs: 0, isTick: true, ct: ct).ConfigureAwait(false);
                }
                finally { _powerGate.Release(); }
            }
        }
        else if (AntiThrottleEnabled && CurrentFanMode == AppFanMode.Auto)
        {
            double gpuForAt = snapshot.GpuSleepingD3 ? 0 : snapshot.GpuTempC;
            var at = _antiThrottle.Evaluate(snapshot.CpuTempC, gpuForAt, AntiThrottleThresholdC);
            if (at.ShouldOverrideAuto)
            {
                if (await _powerGate.WaitAsync(0, ct).ConfigureAwait(false))
                {
                    try
                    {
                        if (IsDisposed || ct.IsCancellationRequested) return;
                        if (AntiThrottleEnabled && CurrentFanMode == AppFanMode.Auto && !AcerWmiManager.FansLockedForMode(CurrentProfile))
                        {
                            _antiThrottleOverridingAuto = true;
                            bool ok = await SetCustomFansHardwareAsync(at.CpuBoostPercent, at.GpuBoostPercent, settleDelayMs: 0, ct).ConfigureAwait(false);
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
                    finally { _powerGate.Release(); }
                }
            }
            else if (_antiThrottleOverridingAuto && !at.HoldPrevious)
            {
                if (await _powerGate.WaitAsync(0, ct).ConfigureAwait(false))
                {
                    try
                    {
                        if (IsDisposed || ct.IsCancellationRequested) return;
                        if (!AcerWmiManager.FansLockedForMode(CurrentProfile) && _antiThrottleOverridingAuto)
                        {
                            _antiThrottleOverridingAuto = false;
                            bool ok = await SetFansHardwareAsync(FanProfile.Auto, settleDelayMs: 0, ct).ConfigureAwait(false);
                            LogFanStateTransition(
                                AppFanMode.Auto,
                                antiThrottleActive: false,
                                fansLocked: false,
                                CurrentProfile,
                                trigger: "anti-throttle:release",
                                writeSucceeded: ok,
                                isTick: true);
                        }
                    }
                    finally { _powerGate.Release(); }
                }
            }
        }

        TelemetryUpdated?.Invoke(Telemetry);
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

    async Task<bool> IAppProfileHost.TryApplyAmdSmuPresetAsync(string presetKey, string trigger)
    {
        if (_previewMode || !AmdRyzenSmuManager.TryGetPreset(presetKey, out var smu))
            return false;

        var res = await AmdRyzenSmuManager.ApplyAsync(CurrentProfile, !IsAcPower, smu, trigger).ConfigureAwait(false);
        return res.Ok;
    }

    async Task IAppProfileHost.RestoreDefaultAmdSmuIfUnmanagedAsync(PowerProfile profile)
    {
        if (!_previewMode && IsAmdCpu && SettingsManager.Get("ManageAmdSmu", 0) != 1)
            await AmdRyzenSmuManager.ApplyAsync(profile, !IsAcPower, AmdRyzenSmuManager.GetDefaultLimits(profile, !IsAcPower), "app:restore").ConfigureAwait(false);
    }

    void IAppProfileHost.NotifyStateChanged() => StateChanged?.Invoke();

    void IInputEventsHost.RequestToggleMainPopup() => ToggleMainPopupRequested?.Invoke();

    void IInputEventsHost.RequestStatusOsd(string title, string? subtitle) =>
        EmitStatusOsd(title, subtitle, OsdBadgeKind.Default);

    void IInputEventsHost.RequestStatusOsd(string title, string? subtitle, OsdBadgeKind badge) =>
        EmitStatusOsd(title, subtitle, badge);

    void IInputEventsHost.HandleSystemResume() => HandleSystemResume();

    void IInputEventsHost.HandlePowerSourceChanged(bool acOnline) => HandlePowerSourceChanged(acOnline);

    private void HandleSystemResume()
    {
        if (IsDisposed || _cts.IsCancellationRequested) return;

        Logger.Info("Engine: system resumed from sleep; reinitializing hardware connections and state.");
        AcerWmiManager.InvalidateConnections();
        AcerCapabilitiesProvider.Invalidate();
        _cpuRamp.Reset();
        _gpuRamp.Reset();
        _antiThrottle.Reset();
        _antiThrottleOverridingAuto = false;
        _lastCurveApplyUtc = DateTime.MinValue;
        lock (_fanLogGate)
        {
            _lastLoggedFanState = null;
            _fanWriteFailureLogged = false;
        }

        var token = _stopToken;
        _ = Task.Run(() => HandleResumeAsync(token), token);
    }

    private async Task HandleResumeAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(1500, token).ConfigureAwait(false);
            var power = SystemInformation.PowerStatus;
            bool online = power.PowerLineStatus == PowerLineStatus.Online;
            _inputEvents.SyncAcOnline(online);
            IsAcPower = online;

            await _powerGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var clamped = AcerWmiManager.ClampModeForSource(CurrentProfile, online);
                CurrentProfile = clamped;

                await SetPowerModeHardwareAsync(clamped).ConfigureAwait(false);

                if (BatteryLimit80Enabled)
                    await AcerWmiManager.SetChargeLimitAsync(true).ConfigureAwait(false);

                await ApplyEffectiveFanModeLockedAsync(clamped, trigger: "resume", settleDelayMs: PowerModeFanSettleMs).ConfigureAwait(false);

                await CpuPowerManager.ApplyProfileLimitsAsync(clamped, online).ConfigureAwait(false);
                if (IsAmdCpu)
                    await AmdRyzenSmuManager.ReapplyIfManagedAsync(clamped, !online, "resume").ConfigureAwait(false);
                else if (IsIntelCpu)
                    CpuPowerCap.Reassert(clamped, CpuPowerCap.TuningProfile(), modeChanged: true);

                if (HasNvidiaGpu)
                {
                    try { WhisperMode.Apply(WhisperModeEnabled); }
                    catch (Exception ex) { Logger.Warn("Engine: WhisperMode resume apply failed.", ex); }
                }

                DisplayManager.Apply(online);
                CurrentRefreshHz = DisplayManager.GetCurrentRefreshRate();
            }
            finally
            {
                _powerGate.Release();
            }

            StateChanged?.Invoke();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Logger.Warn("Engine: resume recovery handler failed.", ex);
        }
    }

    private void HandlePowerSourceChanged(bool acOnline)
    {
        if (IsDisposed || _cts.IsCancellationRequested) return;

        IsAcPower = acOnline;
        var statusToken = _stopToken;
        _ = Task.Run(() => HandlePowerSourceChangedAsync(acOnline, statusToken), statusToken);
    }

    private async Task HandlePowerSourceChangedAsync(bool acOnline, CancellationToken token)
    {
        try
        {
            Logger.Info($"Engine: power source changed -> {(acOnline ? "AC" : "Battery")}.");
            DisplayManager.Apply(acOnline);
            CurrentRefreshHz = DisplayManager.GetCurrentRefreshRate();

            var autoScene = SceneStore.AutoSwitchScene(acOnline);
            if (autoScene != null)
            {
                await ApplySceneAsync(autoScene).ConfigureAwait(false);
            }
            else
            {
                var clamped = AcerWmiManager.ClampModeForSource(CurrentProfile, acOnline);
                await SetPowerModeAsync(clamped, showOsd: true, trigger: "power-change").ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Logger.Warn("Engine: AC/Battery transition handler failed.", ex);
        }
    }

    public void RefreshNitroKeyInterception() => _inputEvents.RefreshNitroKeyInterception();

    public void RegisterHotkeys() => _inputEvents.RegisterHotkeys();

    private void SchedulePostModeLighting(PowerProfile profile)
    {
        CancellationToken token;
        CancellationTokenSource? previousCts;
        bool shouldFlash;

        lock (_lightingReapplyGate)
        {
            if (IsDisposed || _cts.IsCancellationRequested) return;

            previousCts = _lightingReapplyCts;
            _lightingReapplyCts = CancellationTokenSource.CreateLinkedTokenSource(_stopToken);
            token = _lightingReapplyCts.Token;

            shouldFlash = _lastBlinkedMode != profile && SettingsManager.Get("KbBlinkOnMode", true);
            if (shouldFlash)
            {
                _lastBlinkedMode = profile;
                SettingsManager.Save("LastBlinkedMode", profile.ToString());
            }
        }

        if (previousCts != null)
        {
            try { previousCts.Cancel(); } catch { }
            previousCts.Dispose();
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(2000, token).ConfigureAwait(false);
                if (token.IsCancellationRequested) return;
                Logger.Info($"Engine: reapplying saved keyboard lighting preset after mode switch to {profile}.");
                LightingSync.ReapplySavedPreset(forceNudge: true);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) { }
            catch (Exception ex)
            {
                Logger.Warn("Engine: post-mode lighting reapply failed.", ex);
            }
        }, token);

        if (shouldFlash)
        {
            _ = Task.Run(() =>
            {
                if (token.IsCancellationRequested) return;
                AcerWmiManager.FlashForMode(profile);
            }, token);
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
        _inputEvents.RegisterHotkeys();
        _inputEvents.RefreshNitroKeyInterception();
        _appProfiles.RestartWatcher();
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

        // 2. Cancel & dispose lighting reapply CTS and cancel main _cts BEFORE restoring Auto fans
        CancellationTokenSource? lightingCts;
        lock (_lightingReapplyGate)
        {
            lightingCts = _lightingReapplyCts;
            _lightingReapplyCts = null;
        }
        if (lightingCts != null)
        {
            try { lightingCts.Cancel(); } catch { }
            lightingCts.Dispose();
        }

        try { _cts.Cancel(); } catch { }

        // 3. Unhook events and detach anti-cheat coordinator
        AppEvents.SettingsImported -= OnSettingsImported;
        _inputEvents.UnhookEvents();
        _appProfiles.UnhookEvents();
        _antiCheat.Dispose();

        // 4. Restore Auto fans cleanly under _powerGate
        if (!_previewMode && (CurrentFanMode == AppFanMode.Custom || _antiThrottleOverridingAuto))
        {
            _antiThrottleOverridingAuto = false;
            _antiThrottle.Reset();
            try
            {
                bool acquired = _powerGate.Wait(TimeSpan.FromSeconds(2));
                try
                {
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
        if (!_previewMode)
        {
            try { CrashGuard.MarkCleanOnManualTrayExit(); } catch { }
        }

        _appProfiles.Dispose();
        _inputEvents.Dispose();
        _gpuManager?.Dispose();
    }
}
