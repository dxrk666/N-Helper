using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;
using NHelper.Diagnostics;
using NHelper.Enums;
using NHelper.Helpers;
using NHelper.Hooks;
using NHelper.Localization;
using NHelper.Managers;
using NHelper.Ui;

namespace NHelper.Engine;

public enum PreviewHardwareProfile
{
    AmdNitroOrange = 0,
    IntelNitroRgbRed = 1,
    PredatorBlue = 2,
    IgpuOnly = 3
}

public sealed record NTelemetrySnapshot(
    int CpuTempC,
    double? CpuWatts,
    int? CpuClockMhz,
    int CpuRpm,
    int GpuTempC,
    int GpuRpm,
    bool GpuSleepingD3,
    double? GpuWatts,
    int? GpuLoadPct,
    int? GpuClockMhz,
    int? IgpuLoadPct,
    int BatteryPct,
    bool IsAcPower,
    bool IsCharging,
    double? BatteryRateW,
    PawnIoDriverState PawnState,
    string? ActiveAppProfileName,
    bool CalibrationRunning,
    string? CalibrationStatusText,
    double? CpuVcoreV = null,
    double? PmStapmW = null,
    double? PmSlowW = null,
    double? PmFastW = null,
    int? IgpuVramUsedMb = null,
    int? IntelPl1W = null,
    int? IntelPl2W = null,
    int? IntelAskPl1W = null,
    int? IntelAskPl2W = null);

internal sealed record AppPreRuleSnapshot(
    PowerProfile Profile,
    AppFanMode FanMode,
    bool WinKeyLocked,
    bool LcdOverdriveEnabled,
    string CurrentDtsPreset,
    RefreshMode RefreshMode,
    int RefreshHz);

/// <summary>
/// Unified single-process engine coordinating Acer WMI/EC HID, AMD Ryzen SMU &amp; Intel MSR/MCHBAR
/// via PawnIO, NVIDIA dGPU (with strict D3 sleep respect), Display/MUX/Advanced Optimus,
/// 4-Zone RGB &amp; Single-Color Keyboard, CoolBoost, DTS TrueHarmony, Hotkeys, Nitro Key,
/// Per-App Profiles, Scenes, Auto Anti-Cheat, and CrashGuard across Acer Nitro &amp; Predator laptops.
/// Lock ordering invariant: always acquire _appProfileGate BEFORE _powerGate.
/// </summary>
public sealed class NHelperEngine : IDisposable
{
    public const string NitroKeyActionKey = "NitroKeyAction"; // "open" | "cycle" | "off"
    public const string OsdToastsEnabledKey = "OsdToastsEnabled";
    public const string FanModeKey = "FanProfileMode";
    public const string WhisperModeKey = "GpuWhisperMode";
    public const string BatteryLimit80Key = "BatteryLimit80";
    public const string KeyboardBrightnessKey = "KeyboardBrightnessPct";
    public const string KeyboardAutoOffKey = "KeyboardAutoOff";
    public const string RgbEffectKey = "KeyboardRgbEffect";
    public const string RgbColorKey = "KeyboardRgbColor";
    public const string RgbBrightnessKey = "KeyboardRgbBrightness";
    public const string CoolBoostKey = "CoolBoostEnabled";
    public const string AntiThrottleEnabledKey = "AntiThrottleEnabled";
    public const string AntiThrottleTempKey = "AntiThrottleTempC";
    public const string FanRampPresetKey = "FanRampPreset";
    public const string KeepAwakeKey = "KeepAwakeEnabled";

    public const int HotkeyIdDashboard = 1;
    public const int HotkeyIdOverlay = 2;
    public const int HotkeyIdMuteMic = 3;
    public const int HotkeyIdWinLock = 4;
    public const int HotkeyIdCycleMode = 5;
    public const int HotkeyIdNvidiaApp = 6;

    private readonly bool _previewMode;
    private readonly PreviewHardwareProfile _previewProfile;
    private readonly SemaphoreSlim _appProfileGate = new(1, 1);
    private readonly SemaphoreSlim _powerGate = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private readonly CancellationToken _stopToken;
    private readonly AntiThrottleController _antiThrottle = new();
    private readonly FanRampState _cpuRamp = new();
    private readonly FanRampState _gpuRamp = new();
    private readonly object _nitroKeyGate = new();
    private readonly object _modeKeyGate = new();
    private readonly object _curveCacheGate = new();
    private readonly object _lightingReapplyGate = new();
    private readonly Dictionary<PowerProfile, List<FanPoint>> _cpuCurveCache = new();
    private readonly Dictionary<PowerProfile, List<FanPoint>> _gpuCurveCache = new();
    private string _fanRampPreset = FanRamp.Balanced;
    private DateTime _lastNitroKeyUtc = DateTime.MinValue;
    private DateTime _lastModeKeyUtc = DateTime.MinValue;
    private DateTime _lastCurveApplyUtc = DateTime.MinValue;
    private volatile bool _antiThrottleOverridingAuto;
    private CancellationTokenSource? _lightingReapplyCts;
    private PowerProfile? _lastBlinkedMode;

    private System.Threading.Timer? _pollTimer;
    private int _pollRunning;
    private int _tickCount;
    private int _disposed;
    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    private NitroKeyHook? _nitroHook;
    private GlobalHotkeyManager? _hotkeyManager;
    private ProcessEventWatcher? _processWatcher;
    private MicrophoneWatcher? _micWatcher;
    private NvidiaGpuManager? _gpuManager;
    private bool _lastAcOnline = true;
    private bool _autoAntiCheatPausedByUs;
    private string? _activeAppRuleExe;
    private AppPreRuleSnapshot? _preAppSnapshot;
    private bool _appRuleTouchedRefresh;
    private bool _appRuleAppliedSmu;

    public NHelperEngine(bool previewMode = false, PreviewHardwareProfile previewProfile = PreviewHardwareProfile.AmdNitroOrange)
    {
        _stopToken = _cts.Token;
        _previewMode = previewMode;
        _previewProfile = previewProfile;
        AppEvents.SettingsImported += OnSettingsImported;

        if (previewMode)
        {
            SeedPreviewState(previewProfile);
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
            CoolBoostSupported = AcerWmiManager.CoolBoostSupported;
        }
    }

    public bool IsPreviewMode => _previewMode;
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
    public KeyboardEffect CurrentRgbEffect { get; private set; } = KeyboardEffect.Static;
    public Color CurrentRgbColor { get; private set; } = NTheme.NitroOrangeAccent;
    public int RgbBrightness { get; private set; } = 100;
    public bool CoolBoostSupported { get; private set; }
    public bool CoolBoostEnabled { get; private set; }
    public bool CalibrationSupported { get; private set; } = true;

    public IReadOnlyList<PowerProfile> GetAllowedModes(bool isAc)
    {
        if (!_previewMode)
            return AcerWmiManager.AllowedProfileChoices(isAc);

        return _previewProfile switch
        {
            PreviewHardwareProfile.IntelNitroRgbRed => isAc
                ? new[] { PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Performance }
                : new[] { PowerProfile.Quiet, PowerProfile.Balanced },
            PreviewHardwareProfile.IgpuOnly => isAc
                ? new[] { PowerProfile.Eco, PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Performance }
                : new[] { PowerProfile.Eco, PowerProfile.Quiet, PowerProfile.Balanced },
            _ => isAc
                ? new[] { PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Performance, PowerProfile.Turbo }
                : new[] { PowerProfile.Eco, PowerProfile.Quiet, PowerProfile.Balanced }
        };
    }

    public PowerProfile CurrentProfile { get; private set; } = PowerProfile.Balanced;
    public AppFanMode CurrentFanMode { get; private set; } = AppFanMode.Auto;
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
    public bool AntiThrottleEnabled { get; private set; } = true;
    public int AntiThrottleThresholdC { get; private set; } = 90;
    public string FanRampPreset
    {
        get { lock (_curveCacheGate) return _fanRampPreset; }
    }
    public string? ActiveSceneId { get; private set; }
    public TuningDomains RecoveredCrashDomains { get; private set; } = TuningDomains.None;

    internal bool IsAntiThrottleOverridingAuto => _antiThrottleOverridingAuto;
    internal void SetAntiThrottleOverrideForTest(bool active) => _antiThrottleOverridingAuto = active;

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
        _appProfileGate.Wait();
        try
        {
            _powerGate.Wait();
            _powerGate.Release();
        }
        finally
        {
            _appProfileGate.Release();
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
    public event Action? ToggleMainPopupRequested;
    public event Action<bool>? ToggleOverlayRequested;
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

        // Install hardware key hook (Nitro key + HID Mode key + WinKeyLock)
        try
        {
            _nitroHook = new NitroKeyHook();
            _nitroHook.NitroKeyPressed += OnNitroKeyPressed;
            _nitroHook.ModeKeyPressed += OnHidModeKeyPressed;
            _nitroHook.WinKeyLocked = WinKeyLocked;
            _nitroHook.SwallowNitroKey = !string.Equals(SettingsManager.Get(NitroKeyActionKey, "open"), "off", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            Logger.Warn("Engine: NitroKeyHook initialization failed.", ex);
        }

        // Watch Acer WMI APGeEvent for the physical Mode key (ANV16-41 / AN515 WMI transport)
        try
        {
            FirmwareEvents.ModeKeyPressed += OnFirmwareModeKeyPressed;
            FirmwareEvents.Start();
        }
        catch (Exception ex)
        {
            Logger.Warn("Engine: FirmwareEvents initialization failed.", ex);
        }

        // Install global Win32 hotkeys
        try
        {
            _hotkeyManager = new GlobalHotkeyManager();
            _hotkeyManager.HotkeyPressed += OnGlobalHotkeyPressed;
            RegisterHotkeys();
        }
        catch (Exception ex)
        {
            Logger.Warn("Engine: GlobalHotkeyManager initialization failed.", ex);
        }

        // Listen for AC/Battery transitions
        SystemEvents.PowerModeChanged += OnSystemPowerModeChanged;

        // Subscribe to single-process events
        AppEvents.HotkeysChanged += RegisterHotkeys;
        AppEvents.AppProfilesChanged += RestartAppProfileWatcher;

        // Start per-app process watcher
        RestartAppProfileWatcher();

        // Start push-based microphone pin guard
        try
        {
            MicrophoneManager.MigrateLegacyPin();
            _micWatcher = new MicrophoneWatcher();
            _micWatcher.Changed += EnforceMicPins;
            _micWatcher.Sync();
            EnforceMicPins();
        }
        catch (Exception ex)
        {
            Logger.Warn("Engine: MicrophoneWatcher initialization failed.", ex);
        }

        // Apply Keep Awake state on UI thread
        KeepAwakeRequested?.Invoke(KeepAwakeEnabled, false);

        // Apply saved startup tuning in background
        _ = Task.Run(ApplyStartupHardwareAsync);

        // Start 1.5s telemetry + curve + anti-cheat loop
        _pollTimer = new System.Threading.Timer(OnPollTick, null, 600, 1500);
        StateChanged?.Invoke();
    }

    private void SeedPreviewState(PreviewHardwareProfile profile)
    {
        switch (profile)
        {
            case PreviewHardwareProfile.IntelNitroRgbRed:
                ModelName = "Nitro AN515-58";
                CpuName = "Core i7-12700H";
                GpuName = "RTX 3070 Ti";
                IgpuName = "Iris Xe";
                HasNvidiaGpu = true;
                IsAdvancedOptimus = false;
                IsAmdCpu = false;
                IsIntelCpu = true;
                IsPredator = false;
                SupportedRefreshRates = new[] { 60, 144 };
                KeyboardBrightnessSteps = new[] { 0, 25, 50, 75, 100 };
                IsRgbKeyboard = true;
                RgbEffectsWritable = true;
                CurrentRgbEffect = KeyboardEffect.Breathing;
                CurrentRgbColor = NTheme.NitroRedAccent;
                RgbBrightness = 100;
                CoolBoostSupported = true;
                CoolBoostEnabled = true;
                CalibrationSupported = true;
                CurrentProfile = PowerProfile.Performance;
                CurrentMuxMode = GpuMuxMode.Hybrid;
                GpuMuxSupported = true;
                CurrentRefreshHz = 144;
                LcdOverdriveSupported = true;
                LcdOverdriveEnabled = true;
                DtsAvailable = true;
                CurrentDtsPreset = "APO4-Automatic";
                Telemetry = new NTelemetrySnapshot(
                    CpuTempC: 58, CpuWatts: 28.0, CpuClockMhz: 4100, CpuRpm: 2850,
                    GpuTempC: 51, GpuRpm: 2600, GpuSleepingD3: false, GpuWatts: 42.0, GpuLoadPct: 38, GpuClockMhz: 1620,
                    IgpuLoadPct: null, BatteryPct: 80, IsAcPower: true, IsCharging: false, BatteryRateW: 0.0,
                    PawnState: PawnIoDriverState.Running, ActiveAppProfileName: null,
                    CalibrationRunning: false, CalibrationStatusText: null,
                    IntelPl1W: 45, IntelPl2W: 80, IntelAskPl1W: 65, IntelAskPl2W: 115);
                break;

            case PreviewHardwareProfile.PredatorBlue:
                ModelName = "Predator PHN16-72";
                CpuName = "Core i9-14900HX";
                GpuName = "RTX 4070";
                IgpuName = "Intel UHD";
                HasNvidiaGpu = true;
                IsAdvancedOptimus = true;
                IsAmdCpu = false;
                IsIntelCpu = true;
                IsPredator = true;
                SupportedRefreshRates = new[] { 60, 240 };
                KeyboardBrightnessSteps = new[] { 0, 25, 50, 75, 100 };
                IsRgbKeyboard = true;
                RgbEffectsWritable = true;
                CurrentRgbEffect = KeyboardEffect.Wave;
                CurrentRgbColor = NTheme.PredatorBlueAccent;
                RgbBrightness = 100;
                CoolBoostSupported = false;
                CalibrationSupported = true;
                CurrentProfile = PowerProfile.Turbo;
                GpuMuxSupported = false;
                CurrentRefreshHz = 240;
                LcdOverdriveSupported = true;
                LcdOverdriveEnabled = true;
                DtsAvailable = true;
                CurrentDtsPreset = "APO4-Game3";
                Telemetry = new NTelemetrySnapshot(
                    CpuTempC: 62, CpuWatts: 48.0, CpuClockMhz: 4700, CpuRpm: 3400,
                    GpuTempC: 57, GpuRpm: 3200, GpuSleepingD3: false, GpuWatts: 88.0, GpuLoadPct: 76, GpuClockMhz: 2340,
                    IgpuLoadPct: null, BatteryPct: 80, IsAcPower: true, IsCharging: false, BatteryRateW: 0.0,
                    PawnState: PawnIoDriverState.Running, ActiveAppProfileName: "Cyberpunk2077.exe",
                    CalibrationRunning: false, CalibrationStatusText: null,
                    IntelPl1W: 55, IntelPl2W: 110, IntelAskPl1W: 90, IntelAskPl2W: 157);
                break;

            case PreviewHardwareProfile.IgpuOnly:
                ModelName = "Nitro V 15 (iGPU)";
                CpuName = "Ryzen 5 7535HS";
                GpuName = "Radeon 660M";
                IgpuName = "Radeon 660M";
                HasNvidiaGpu = false;
                IsAdvancedOptimus = false;
                IsAmdCpu = true;
                IsIntelCpu = false;
                IsPredator = false;
                SupportedRefreshRates = new[] { 60 };
                KeyboardBrightnessSteps = new[] { 0, 50, 100 };
                IsRgbKeyboard = false;
                CoolBoostSupported = false;
                CalibrationSupported = false;
                CurrentProfile = PowerProfile.Balanced;
                GpuMuxSupported = false;
                CurrentRefreshHz = 60;
                LcdOverdriveSupported = false;
                LcdOverdriveEnabled = false;
                DtsAvailable = false;
                Telemetry = new NTelemetrySnapshot(
                    CpuTempC: 44, CpuWatts: 9.2, CpuClockMhz: 2950, CpuRpm: 1800,
                    GpuTempC: 0, GpuRpm: 0, GpuSleepingD3: true, GpuWatts: null, GpuLoadPct: null, GpuClockMhz: null,
                    IgpuLoadPct: 12, BatteryPct: 76, IsAcPower: false, IsCharging: false, BatteryRateW: 11.4,
                    PawnState: PawnIoDriverState.NotInstalled, ActiveAppProfileName: null,
                    CalibrationRunning: false, CalibrationStatusText: null);
                break;

            default:
                ModelName = "Nitro ANV16-41";
                CpuName = "Ryzen 7 8845HS";
                GpuName = "RTX 4050";
                IgpuName = "Radeon 780M";
                HasNvidiaGpu = true;
                IsAdvancedOptimus = false;
                IsAmdCpu = true;
                IsIntelCpu = false;
                IsPredator = false;
                SupportedRefreshRates = new[] { 60, 165 };
                KeyboardBrightnessSteps = new[] { 0, 25, 50, 75, 100 };
                IsRgbKeyboard = false;
                CoolBoostSupported = false;
                CalibrationSupported = true;
                CurrentProfile = PowerProfile.Performance;
                GpuMuxSupported = true;
                CurrentMuxMode = GpuMuxMode.Hybrid;
                CurrentRefreshHz = 165;
                LcdOverdriveSupported = true;
                LcdOverdriveEnabled = true;
                DtsAvailable = true;
                CurrentDtsPreset = "APO4-Game3";
                Telemetry = new NTelemetrySnapshot(
                    CpuTempC: 49, CpuWatts: 13.4, CpuClockMhz: 3820, CpuRpm: 2350,
                    GpuTempC: 45, GpuRpm: 2200, GpuSleepingD3: true, GpuWatts: null, GpuLoadPct: null, GpuClockMhz: null,
                    IgpuLoadPct: 8, BatteryPct: 80, IsAcPower: true, IsCharging: false, BatteryRateW: 0.0,
                    PawnState: PawnIoDriverState.Running, ActiveAppProfileName: null,
                    CalibrationRunning: false, CalibrationStatusText: null,
                    CpuVcoreV: 1.11, PmStapmW: 45.0, PmSlowW: 50.0, PmFastW: 58.0, IgpuVramUsedMb: 420);
                break;
        }

        CurrentFanMode = AppFanMode.Auto;
        IsAcPower = profile != PreviewHardwareProfile.IgpuOnly;
        WhisperModeEnabled = false;
        CurrentRefreshMode = RefreshMode.Auto;
        KeyboardBrightness = KeyboardBrightnessSteps.Contains(75) ? 75 : KeyboardBrightnessSteps[^1];
        KeyboardAutoOff = true;
        BatteryLimit80Enabled = true;
        BatteryHealth = new SystemInfoManager.BatteryHealthInfo(57488, 55820, 38);
        UsbChargingSupported = true;
        UsbChargingEnabled = true;
        UsbChargingFloor = 20;
        KeepAwakeEnabled = false;
        WinKeyLocked = false;
        OverlayEnabled = false;
        OsdToastsEnabled = true;
    }

    private void LoadSavedPreferences()
    {
        IsAcPower = SystemInformation.PowerStatus.PowerLineStatus == PowerLineStatus.Online;
        _lastAcOnline = IsAcPower;

        var savedMode = (PowerProfile)SettingsManager.Get("LastPowerProfile", (int)PowerProfile.Balanced);
        CurrentProfile = AcerWmiManager.ClampModeForSource(savedMode, IsAcPower);

        CurrentFanMode = (AppFanMode)SettingsManager.Get(FanModeKey, (int)AppFanMode.Auto);
        WhisperModeEnabled = HasNvidiaGpu && SettingsManager.Get(WhisperModeKey, 0) == 1;
        BatteryLimit80Enabled = SettingsManager.Get(BatteryLimit80Key, 0) == 1;
        KeepAwakeEnabled = SettingsManager.Get(KeepAwakeKey, 0) == 1;
        KeyboardBrightness = AcerWmiManager.NearestKeyboardBrightness(SettingsManager.Get(KeyboardBrightnessKey, 50));
        KeyboardAutoOff = SettingsManager.Get(KeyboardAutoOffKey, 1) == 1;
        CurrentRgbEffect = AcerKeyboard.ParseEffect(SettingsManager.Get(RgbEffectKey, "Static"));
        var rgbHex = KeyboardColor.FromHex(SettingsManager.Get(RgbColorKey, "#FF6B00"));
        CurrentRgbColor = Color.FromArgb(rgbHex.R, rgbHex.G, rgbHex.B);
        RgbBrightness = Math.Clamp(SettingsManager.Get(RgbBrightnessKey, 100), 0, 100);
        CoolBoostEnabled = SettingsManager.Get(CoolBoostKey, 0) == 1;
        OverlayEnabled = SettingsManager.Get(TelemetryOverlayForm.VisibleSettingKey, 0) == 1;
        OsdToastsEnabled = SettingsManager.Get(OsdToastsEnabledKey, 1) == 1;
        AntiThrottleEnabled = SettingsManager.Get(AntiThrottleEnabledKey, 1) == 1;
        AntiThrottleThresholdC = Math.Clamp(SettingsManager.Get(AntiThrottleTempKey, 90), 75, 98);
        var rampPreset = NormalizeFanRampPreset(SettingsManager.Get(FanRampPresetKey, FanRamp.Balanced));
        lock (_curveCacheGate)
        {
            _fanRampPreset = rampPreset;
        }
        ActiveSceneId = SettingsManager.Get("ActiveScene", "");
    }

    private void ReadInitialHardwareState()
    {
        try
        {
            var ecMode = AcerWmiManager.GetEcPowerMode();
            if (ecMode.HasValue)
                CurrentProfile = AcerWmiManager.ClampModeForSource(ecMode.Value, IsAcPower);
        }
        catch { }

        try
        {
            CurrentRefreshMode = DisplayManager.GetMode();
            CurrentRefreshHz = DisplayManager.GetCurrentRefreshRate();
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
            var kbd = AcerWmiManager.GetWmiKeyboardBacklight();
            if (kbd.HasValue)
            {
                KeyboardBrightness = AcerWmiManager.NearestKeyboardBrightness(kbd.Value.Brightness);
                KeyboardAutoOff = kbd.Value.TimeoutSeconds > 0;
            }
        }
        catch { }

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

        _ = Task.Run(async () =>
        {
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
                await AcerWmiManager.SetPowerModeAsync(CurrentProfile).ConfigureAwait(false);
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

                if (CurrentFanMode == AppFanMode.Max)
                    await AcerWmiManager.SetFansAsync(FanProfile.Max).ConfigureAwait(false);
                else if (CurrentFanMode == AppFanMode.Auto)
                    await AcerWmiManager.SetFansAsync(FanProfile.Auto).ConfigureAwait(false);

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

    public async Task SetPowerModeAsync(PowerProfile requested, bool showOsd = true, string trigger = "user")
    {
        if (_previewMode)
        {
            var previewAllowed = GetAllowedModes(IsAcPower);
            var previewClamped = previewAllowed.Contains(requested)
                ? requested
                : (previewAllowed.Contains(PowerProfile.Balanced) ? PowerProfile.Balanced : PowerProfile.Quiet);
            CurrentProfile = previewClamped;
            if (!HasNvidiaGpu) WhisperModeEnabled = false;
            StateChanged?.Invoke();
            if (showOsd) ModeOsdRequested?.Invoke(previewClamped, null);
            return;
        }

        var clamped = AcerWmiManager.ClampModeForSource(requested, IsAcPower);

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
            SettingsManager.Save("LastPowerProfile", (int)clamped);

            await AcerWmiManager.SetPowerModeAsync(clamped).ConfigureAwait(false);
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

            if (CurrentFanMode == AppFanMode.Max && !AcerWmiManager.FansLockedForMode(clamped))
                await AcerWmiManager.SetFansAsync(FanProfile.Max).ConfigureAwait(false);
            else if (CurrentFanMode == AppFanMode.Custom && !AcerWmiManager.FansLockedForMode(clamped))
                await ApplyCustomCurveForCurrentTempsAsync().ConfigureAwait(false);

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

        SchedulePostModeLighting(clamped);
        StateChanged?.Invoke();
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

    public async Task SetFanModeAsync(AppFanMode mode)
    {
        CurrentFanMode = mode;
        SettingsManager.Save(FanModeKey, (int)mode);
        if (mode != AppFanMode.Custom)
        {
            _cpuRamp.Reset();
            _gpuRamp.Reset();
            _lastCurveApplyUtc = DateTime.MinValue;
            _antiThrottleOverridingAuto = false;
            _antiThrottle.Reset();
        }
        if (_previewMode) { StateChanged?.Invoke(); return; }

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
            if (mode == AppFanMode.Auto)
                await AcerWmiManager.SetFansAsync(FanProfile.Auto).ConfigureAwait(false);
            else if (mode == AppFanMode.Max)
                await AcerWmiManager.SetFansAsync(FanProfile.Max).ConfigureAwait(false);
            else
                await ApplyCustomCurveForCurrentTempsAsync().ConfigureAwait(false);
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

        StateChanged?.Invoke();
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
            await SetFanModeAsync(AppFanMode.Custom).ConfigureAwait(false);
        }
        else if (CurrentFanMode == AppFanMode.Custom && profile == CurrentProfile && !_previewMode)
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
                await ApplyCustomCurveForCurrentTempsAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return; }
            finally { _powerGate.Release(); }
        }
        StateChanged?.Invoke();
    }

    private async Task ApplyCustomCurveForCurrentTempsAsync()
    {
        if (IsDisposed || _stopToken.IsCancellationRequested) return;
        if (AcerWmiManager.FansLockedForMode(CurrentProfile)) return;

        var cpuCurve = GetCpuCurve(CurrentProfile);
        var gpuCurve = GetGpuCurve(CurrentProfile);

        int cpuTemp = Telemetry.CpuTempC > 0 ? Telemetry.CpuTempC : 50;
        int gpuTemp = Telemetry.GpuTempC > 0 ? Telemetry.GpuTempC : 45;

        int cpuTarget = FanCurveHelper.InterpolateSpeed(cpuCurve, cpuTemp);
        int gpuTarget = FanCurveHelper.InterpolateSpeed(gpuCurve, gpuTemp);

        if (AntiThrottleEnabled)
        {
            double gpuForAt = Telemetry.GpuSleepingD3 ? 0 : gpuTemp;
            var at = _antiThrottle.Evaluate(cpuTemp, gpuForAt, AntiThrottleThresholdC);
            if (at.ShouldOverrideAuto)
            {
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

        await AcerWmiManager.SetCustomFansAsync(FanSafety.Clamp(cpuTarget), FanSafety.Clamp(gpuTarget)).ConfigureAwait(false);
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

    public void SetKeyboardAutoOff(bool enable)
    {
        KeyboardAutoOff = enable;
        SettingsManager.Save(KeyboardAutoOffKey, enable ? 1 : 0);
        if (!_previewMode)
            AcerWmiManager.SetKeyboardAutoOff(enable, KeyboardBrightness);
        StateChanged?.Invoke();
    }

    public bool SetRgbKeyboard(KeyboardEffect effect, Color color, int brightness)
    {
        int clamped = Math.Clamp(brightness, 0, 100);
        CurrentRgbEffect = effect;
        CurrentRgbColor = color;
        RgbBrightness = clamped;

        var kc = new KeyboardColor(color.R, color.G, color.B);
        SettingsManager.Save(RgbEffectKey, effect.ToString());
        SettingsManager.Save(RgbColorKey, kc.ToHex());
        SettingsManager.Save(RgbBrightnessKey, clamped);

        bool ok = true;
        if (!_previewMode && IsRgbKeyboard)
        {
            if (effect == KeyboardEffect.Static || !RgbEffectsWritable)
                ok = KeyboardLighting.SetZoneColors(new[] { kc, kc, kc, kc }, clamped);
            else
                ok = KeyboardLighting.SetEffect(effect, clamped, speed: 5, leftwards: false, kc);
        }

        StateChanged?.Invoke();
        return ok;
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

    public async Task SetDtsPresetAsync(string presetKey)
    {
        CurrentDtsPreset = presetKey;
        if (_previewMode) { StateChanged?.Invoke(); return; }

        await Task.Run(() =>
        {
            var (applied, msg) = DtsTrueHarmony.Set(presetKey);
            if (applied != null) CurrentDtsPreset = applied.CurrentBase;
            else Logger.Warn($"Engine: DTS preset '{presetKey}' failed: {msg}");
        }).ConfigureAwait(false);

        StateChanged?.Invoke();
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
        if (_nitroHook != null) _nitroHook.WinKeyLocked = locked;
        StateChanged?.Invoke();
        if (showOsd && OsdToastsEnabled)
        {
            StatusOsdRequested?.Invoke(
                "WinLock",
                locked ? (Loc.IsRussian ? "Клавиша Win заблокирована" : "Windows key locked")
                       : (Loc.IsRussian ? "Клавиша Win разблокирована" : "Windows key unlocked"));
        }
    }

    public void SetOverlayEnabled(bool enabled)
    {
        OverlayEnabled = enabled;
        SettingsManager.Save(TelemetryOverlayForm.VisibleSettingKey, enabled ? 1 : 0);
        ToggleOverlayRequested?.Invoke(enabled);
        StateChanged?.Invoke();
    }

    public void SetKeepAwake(bool enabled)
    {
        KeepAwakeEnabled = enabled;
        SettingsManager.Save(KeepAwakeKey, enabled ? 1 : 0);
        KeepAwakeRequested?.Invoke(enabled, Telemetry.CalibrationRunning);
        StateChanged?.Invoke();
    }

    public bool SetUsbCharging(bool enabled, int floorPct)
    {
        int clampedFloor = Math.Clamp(floorPct, 10, 50);
        UsbChargingEnabled = enabled;
        UsbChargingFloor = clampedFloor;
        if (_previewMode) { StateChanged?.Invoke(); return true; }

        bool ok = AcerWmiManager.SetUsbCharging(enabled, clampedFloor);
        StateChanged?.Invoke();
        return ok;
    }

    public void EnforceMicPins()
    {
        if (_previewMode) return;
        try
        {
            var pins = MicrophoneManager.Pins;
            if (pins.Count == 0) return;

            var devices = MicrophoneManager.Enumerate();
            foreach (var pin in pins)
            {
                var dev = devices.FirstOrDefault(d => string.Equals(d.Id, pin.Id, StringComparison.OrdinalIgnoreCase));
                if (dev != null && Math.Abs(dev.Level - pin.Level) > MicrophoneManager.KeepTolerance)
                {
                    MicrophoneManager.SetLevel(dev.Id, pin.Level);
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Warn("Microphone: EnforceMicPins failed.", ex);
        }
    }

    public void RefreshMicWatcher()
    {
        if (_previewMode) return;
        try
        {
            _micWatcher?.Sync();
            EnforceMicPins();
        }
        catch { }
    }

    public void SetAntiThrottle(bool enabled, int thresholdC)
    {
        AntiThrottleEnabled = enabled;
        AntiThrottleThresholdC = Math.Clamp(thresholdC, 75, 98);
        SettingsManager.Save(AntiThrottleEnabledKey, enabled ? 1 : 0);
        SettingsManager.Save(AntiThrottleTempKey, AntiThrottleThresholdC);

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
                                    await AcerWmiManager.SetFansAsync(FanProfile.Auto).ConfigureAwait(false);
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
        if (scene == null) return;
        ActiveSceneId = scene.Id;
        SceneStore.SetActive(scene.Id);

        if (_previewMode)
        {
            if (scene.SetProfile) CurrentProfile = scene.Profile;
            StateChanged?.Invoke();
            return;
        }

        if (scene.SetProfile)
            await SetPowerModeAsync(scene.Profile, showOsd: false, trigger: $"scene:{scene.Name}").ConfigureAwait(false);

        if (scene.SetFan && scene.Fan != AppFanMode.Leave)
            await SetFanModeAsync(scene.Fan).ConfigureAwait(false);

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
            await SetDtsPresetAsync(scene.Audio).ConfigureAwait(false);

        StateChanged?.Invoke();
        if (OsdToastsEnabled)
            StatusOsdRequested?.Invoke(scene.Name, scene.Summary);
    }

    private void OnPollTick(object? _)
    {
        if (IsDisposed || _cts.IsCancellationRequested) return;
        if (Interlocked.Exchange(ref _pollRunning, 1) == 1) return;

        _ = Task.Run(async () =>
        {
            try
            {
                await PollHardwareOnceAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Logger.Warn("Engine: telemetry tick error.", ex);
            }
            finally
            {
                Interlocked.Exchange(ref _pollRunning, 0);
            }
        });
    }

    private async Task PollHardwareOnceAsync()
    {
        int tick = Interlocked.Increment(ref _tickCount);

        var power = SystemInformation.PowerStatus;
        bool acNow = power.PowerLineStatus == PowerLineStatus.Online;
        int batPct = Math.Clamp((int)Math.Round(power.BatteryLifePercent * 100f), 0, 100);
        bool charging = (power.BatteryChargeStatus & BatteryChargeStatus.Charging) != 0;
        IsAcPower = acNow;

        var ec = AcerWmiManager.GetSystemTelemetry();

        int cpuTempOut = ec.CpuTemp;
        double? cpuWatts = null;
        int? cpuClockMhz = null;

        if (IsAmdCpu)
        {
            var cpu = AmdCpuTelemetry.ReadSample(ec.CpuTemp);
            if (cpu.TempC > 0) cpuTempOut = (int)Math.Round(cpu.TempC);
            cpuWatts = cpu.PowerWatts;
            cpuClockMhz = cpu.ClockMhz;
        }
        else if (CpuClock.TryRead(out var mhz) && mhz > 100)
        {
            cpuClockMhz = (int)Math.Round(mhz);
        }

        bool gpuSleeping = _gpuManager == null || !_gpuManager.IsGpuAwake;
        double? gpuW = null;
        int? gpuLoad = null;
        int? gpuClk = null;
        int gpuTemp = ec.GpuTemp;

        if (HasNvidiaGpu && !gpuSleeping && _gpuManager != null)
        {
            var nvml = await _gpuManager.GetNvmlTelemetryAsync(_stopToken).ConfigureAwait(false);
            if (!nvml.HasData && _gpuManager.IsGpuSleeping)
            {
                gpuSleeping = true;
            }
            else if (nvml.HasData)
            {
                if (nvml.CoreTemp > 0) gpuTemp = nvml.CoreTemp;
                if (nvml.PowerDrawW > 0.2) gpuW = nvml.PowerDrawW;
                if (nvml.GpuLoad >= 0) gpuLoad = nvml.GpuLoad;
                if (nvml.CurrentCoreClock > 0) gpuClk = nvml.CurrentCoreClock;
            }
        }

        int? igpuLoad = null;
        if (IsAmdCpu && gpuSleeping)
        {
            var igpu = AmdIgpuTelemetry.ReadSample();
            igpuLoad = igpu?.LoadPercent;
        }

        double? vcoreV = Telemetry.CpuVcoreV;
        double? pmStapmW = Telemetry.PmStapmW;
        double? pmSlowW = Telemetry.PmSlowW;
        double? pmFastW = Telemetry.PmFastW;
        int? igpuVramMb = Telemetry.IgpuVramUsedMb;
        int? intelPl1W = Telemetry.IntelPl1W;
        int? intelPl2W = Telemetry.IntelPl2W;
        int? intelAskPl1W = Telemetry.IntelAskPl1W;
        int? intelAskPl2W = Telemetry.IntelAskPl2W;

        if (tick % 2 == 1)
        {
            if (IsAmdCpu)
            {
                try
                {
                    var ext = AmdCpuTelemetry.ReadExtendedTelemetry();
                    vcoreV = ext.CoreVoltageV;
                    pmStapmW = ext.StapmLimitW;
                    pmSlowW = ext.SlowLimitW;
                    pmFastW = ext.FastLimitW;
                    if (ext.Igpu is { } ig)
                    {
                        igpuLoad ??= ig.LoadPercent;
                        igpuVramMb = ig.VramUsedMb;
                    }
                }
                catch { }
            }
            else if (IsIntelCpu)
            {
                try
                {
                    var reg = CpuPowerLimits.ReadRegister();
                    var fw = CpuPowerLimits.ReadFirmware();
                    intelPl1W = reg is { Pl1Watts: > 0 } r1 ? (int)Math.Round(r1.Pl1Watts) : null;
                    intelPl2W = reg is { Pl2Watts: > 0 } r2 ? (int)Math.Round(r2.Pl2Watts) : null;
                    intelAskPl1W = fw is { Pl1Watts: > 0 } f1 ? (int)Math.Round(f1.Pl1Watts) : null;
                    intelAskPl2W = fw is { Pl2Watts: > 0 } f2 ? (int)Math.Round(f2.Pl2Watts) : null;
                }
                catch { }
            }
        }

        if (IsIntelCpu && tick % 10 == 0)
        {
            try { CpuPowerCap.Reassert(CurrentProfile, CpuPowerCap.TuningProfile(), modeChanged: false); }
            catch { }
        }

        double? batRateW = Telemetry.BatteryRateW;
        if (tick % 3 == 1)
        {
            try
            {
                var bt = SystemInfoManager.GetBatteryPowerTelemetry();
                int mw = bt.Charging ? bt.ChargeRateMw : bt.DischargeRateMw;
                batRateW = mw > 0 ? mw / 1000.0 : 0.0;
            }
            catch { }
        }

        bool calRunning = Telemetry.CalibrationRunning;
        string? calText = Telemetry.CalibrationStatusText;
        if (tick % 4 == 1)
        {
            try
            {
                var cal = AcerWmiManager.GetBatteryCalibration();
                calRunning = cal is { Supported: true, Active: true };
                calText = calRunning ? BatteryCalibrationManager.GetLiveProgressText(true) : null;
                var completion = BatteryCalibrationManager.CheckBackgroundCompletion();
                if (completion.Completed)
                {
                    Logger.Info($"Battery calibration completed in background (restored80={completion.Restored80Limit}).");
                }
            }
            catch { }
        }

        // Auto Anti-Cheat watcher every ~3 seconds
        if (tick % 2 == 0)
            await CheckAutoAntiCheatAsync().ConfigureAwait(false);

        var pawnState = PawnIoServiceController.GetState();

        Telemetry = new NTelemetrySnapshot(
            CpuTempC: cpuTempOut,
            CpuWatts: cpuWatts,
            CpuClockMhz: cpuClockMhz,
            CpuRpm: ec.CpuRpm,
            GpuTempC: gpuTemp,
            GpuRpm: ec.GpuRpm,
            GpuSleepingD3: gpuSleeping,
            GpuWatts: gpuW,
            GpuLoadPct: gpuLoad,
            GpuClockMhz: gpuClk,
            IgpuLoadPct: igpuLoad,
            BatteryPct: batPct,
            IsAcPower: acNow,
            IsCharging: charging,
            BatteryRateW: batRateW,
            PawnState: pawnState,
            ActiveAppProfileName: _activeAppRuleExe,
            CalibrationRunning: calRunning,
            CalibrationStatusText: calText,
            CpuVcoreV: vcoreV,
            PmStapmW: pmStapmW,
            PmSlowW: pmSlowW,
            PmFastW: pmFastW,
            IgpuVramUsedMb: igpuVramMb,
            IntelPl1W: intelPl1W,
            IntelPl2W: intelPl2W,
            IntelAskPl1W: intelAskPl1W,
            IntelAskPl2W: intelAskPl2W);

        KeepAwakeRequested?.Invoke(KeepAwakeEnabled, calRunning);

        // Apply custom fan curve or anti-throttle boost when needed
        bool fansLocked = AcerWmiManager.FansLockedForMode(CurrentProfile);
        if (fansLocked && _antiThrottleOverridingAuto)
        {
            _antiThrottleOverridingAuto = false;
            _antiThrottle.Reset();
        }

        if (CurrentFanMode == AppFanMode.Custom && !fansLocked)
        {
            if (await _powerGate.WaitAsync(0).ConfigureAwait(false))
            {
                try
                {
                    if (IsDisposed || _stopToken.IsCancellationRequested) return;
                    if (CurrentFanMode == AppFanMode.Custom && !AcerWmiManager.FansLockedForMode(CurrentProfile))
                        await ApplyCustomCurveForCurrentTempsAsync().ConfigureAwait(false);
                }
                finally { _powerGate.Release(); }
            }
        }
        else if (AntiThrottleEnabled && CurrentFanMode == AppFanMode.Auto && !fansLocked)
        {
            double gpuForAt = gpuSleeping ? 0 : gpuTemp;
            var at = _antiThrottle.Evaluate(cpuTempOut, gpuForAt, AntiThrottleThresholdC);
            if (at.ShouldOverrideAuto)
            {
                if (await _powerGate.WaitAsync(0).ConfigureAwait(false))
                {
                    try
                    {
                        if (IsDisposed || _stopToken.IsCancellationRequested) return;
                        if (AntiThrottleEnabled && CurrentFanMode == AppFanMode.Auto && !AcerWmiManager.FansLockedForMode(CurrentProfile))
                        {
                            _antiThrottleOverridingAuto = true;
                            await AcerWmiManager.SetCustomFansAsync(at.CpuBoostPercent, at.GpuBoostPercent).ConfigureAwait(false);
                        }
                    }
                    finally { _powerGate.Release(); }
                }
            }
            else if (_antiThrottleOverridingAuto && !at.HoldPrevious)
            {
                if (await _powerGate.WaitAsync(0).ConfigureAwait(false))
                {
                    try
                    {
                        if (IsDisposed || _stopToken.IsCancellationRequested) return;
                        _antiThrottleOverridingAuto = false;
                        await AcerWmiManager.SetFansAsync(FanProfile.Auto).ConfigureAwait(false);
                    }
                    finally { _powerGate.Release(); }
                }
            }
        }

        TelemetryUpdated?.Invoke(Telemetry);
    }

    private async Task CheckAutoAntiCheatAsync()
    {
        if (!AutoAntiCheatManager.IsEnabled) return;
        try
        {
            var procs = Process.GetProcesses();
            var names = new List<string>(procs.Length);
            foreach (var p in procs)
            {
                try { names.Add(p.ProcessName); } catch { }
                finally { p.Dispose(); }
            }

            var matched = AutoAntiCheatManager.FindActiveProcess(names, AutoAntiCheatManager.ProcessList);
            if (!string.IsNullOrEmpty(matched))
            {
                if (!PawnIo.IsAntiCheatPaused)
                {
                    _autoAntiCheatPausedByUs = true;
                    await PawnIoServiceController.PauseForAntiCheatAsync().ConfigureAwait(false);
                    Logger.Info($"AutoAntiCheat: paused PawnIO because '{matched}' is running.");
                    StateChanged?.Invoke();
                }
            }
            else if (_autoAntiCheatPausedByUs && PawnIo.IsAntiCheatPaused)
            {
                _autoAntiCheatPausedByUs = false;
                await PawnIoServiceController.ResumeDriverAsync().ConfigureAwait(false);
                Logger.Info("AutoAntiCheat: resumed PawnIO after anti-cheat process exited.");
                StateChanged?.Invoke();
            }
        }
        catch (Exception ex)
        {
            Logger.Warn("AutoAntiCheat: poll check failed.", ex);
        }
    }

    private void RestartAppProfileWatcher()
    {
        if (_previewMode) return;
        try
        {
            _processWatcher?.Dispose();
            _processWatcher = null;

            if (!AppProfileStore.Enabled) return;
            var rules = AppProfileStore.Load().Where(r => r.Enabled && !string.IsNullOrWhiteSpace(r.Executable)).ToList();
            if (rules.Count == 0) return;

            _processWatcher = new ProcessEventWatcher();
            _processWatcher.ProcessChanged += (_, _, _) => OnWatchedProcessesChanged();
            _processWatcher.Resynced += OnWatchedProcessesChanged;
            _processWatcher.Start(rules.Select(r => r.Executable).ToList());
            OnWatchedProcessesChanged();
        }
        catch (Exception ex)
        {
            Logger.Warn("AppProfiles: watcher restart failed.", ex);
        }
    }

    internal AppPreRuleSnapshot CapturePreRuleSnapshot() => new(
        Profile: CurrentProfile,
        FanMode: CurrentFanMode,
        WinKeyLocked: WinKeyLocked,
        LcdOverdriveEnabled: LcdOverdriveEnabled,
        CurrentDtsPreset: CurrentDtsPreset,
        RefreshMode: CurrentRefreshMode,
        RefreshHz: CurrentRefreshHz);

    internal async Task RestorePreRuleSnapshotAsync(AppPreRuleSnapshot snap, bool restoreRefresh, bool restoreSmu)
    {
        await SetPowerModeAsync(snap.Profile, showOsd: true, trigger: "app:restore").ConfigureAwait(false);

        if (restoreSmu && !_previewMode && IsAmdCpu && SettingsManager.Get("ManageAmdSmu", 0) != 1)
            await AmdRyzenSmuManager.ApplyAsync(snap.Profile, !IsAcPower, AmdRyzenSmuManager.GetDefaultLimits(snap.Profile, !IsAcPower), "app:restore").ConfigureAwait(false);

        if (CurrentFanMode != snap.FanMode)
            await SetFanModeAsync(snap.FanMode).ConfigureAwait(false);

        if (restoreRefresh)
        {
            if (snap.RefreshMode == RefreshMode.Fixed && snap.RefreshHz > 0)
            {
                SetRefreshFixed(snap.RefreshHz);
            }
            else if (_previewMode)
            {
                CurrentRefreshMode = snap.RefreshMode;
                CurrentRefreshHz = snap.RefreshHz;
            }
            else
            {
                CurrentRefreshMode = snap.RefreshMode;
                DisplayManager.Apply(IsAcPower);
                CurrentRefreshHz = DisplayManager.GetCurrentRefreshRate();
            }
        }

        if (LcdOverdriveSupported && LcdOverdriveEnabled != snap.LcdOverdriveEnabled)
            SetLcdOverdrive(snap.LcdOverdriveEnabled);

        if (DtsAvailable && !string.Equals(CurrentDtsPreset, snap.CurrentDtsPreset, StringComparison.OrdinalIgnoreCase))
            await SetDtsPresetAsync(snap.CurrentDtsPreset).ConfigureAwait(false);

        if (WinKeyLocked != snap.WinKeyLocked)
            SetWinKeyLock(snap.WinKeyLocked, showOsd: false);
    }

    private void OnWatchedProcessesChanged()
    {
        if (IsDisposed || _cts.IsCancellationRequested) return;

        _ = Task.Run(async () =>
        {
            // Strict lock ordering: ALWAYS _appProfileGate -> _powerGate
            try
            {
                await _appProfileGate.WaitAsync(_stopToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                var watcher = _processWatcher;
                if (watcher == null || !AppProfileStore.Enabled) return;

                var running = watcher.RunningNames();
                var rules = AppProfileStore.Load().Where(r => r.Enabled).ToList();
                var matched = rules.FirstOrDefault(r => running.Contains(r.MatchName));

                if (matched != null)
                {
                    if (string.Equals(_activeAppRuleExe, matched.Executable, StringComparison.OrdinalIgnoreCase))
                        return;

                    if (_activeAppRuleExe == null)
                    {
                        _preAppSnapshot = CapturePreRuleSnapshot();
                        _appRuleTouchedRefresh = false;
                        _appRuleAppliedSmu = false;
                    }

                    _activeAppRuleExe = matched.Executable;
                    SettingsManager.Save(AppProfileStore.ActiveKey, matched.DisplayName);
                    Logger.Info($"AppProfiles: activating rule '{matched.DisplayName}' ({matched.Executable}).");

                    if (!string.IsNullOrWhiteSpace(matched.SceneId))
                    {
                        var scene = SceneStore.Load().FirstOrDefault(s => s.Id == matched.SceneId);
                        if (scene != null)
                            await ApplySceneAsync(scene).ConfigureAwait(false);
                    }
                    else
                    {
                        await SetPowerModeAsync(matched.Profile, showOsd: true, trigger: $"app:{matched.MatchName}").ConfigureAwait(false);
                    }

                    if (matched.RefreshHz > 0)
                    {
                        _appRuleTouchedRefresh = true;
                        DisplayManager.ApplyTemporaryRefreshRate(matched.RefreshHz);
                        CurrentRefreshHz = DisplayManager.GetCurrentRefreshRate();
                    }
                    if (matched.LcdOverdrive.HasValue)
                        SetLcdOverdrive(matched.LcdOverdrive.Value);
                    if (matched.WinKeyLock)
                        SetWinKeyLock(true, showOsd: false);
                    if (!string.IsNullOrWhiteSpace(matched.AmdSmuPreset) && AmdRyzenSmuManager.TryGetPreset(matched.AmdSmuPreset, out var smu))
                    {
                        var smuRes = await AmdRyzenSmuManager.ApplyAsync(CurrentProfile, !IsAcPower, smu, $"app:{matched.MatchName}").ConfigureAwait(false);
                        if (smuRes.Ok)
                            _appRuleAppliedSmu = true;
                    }

                    StateChanged?.Invoke();
                }
                else if (_activeAppRuleExe != null)
                {
                    Logger.Info($"AppProfiles: restoring previous state after '{_activeAppRuleExe}' exited.");
                    _activeAppRuleExe = null;
                    SettingsManager.Delete(AppProfileStore.ActiveKey);

                    var snap = _preAppSnapshot;
                    _preAppSnapshot = null;
                    bool restoreRefresh = _appRuleTouchedRefresh;
                    _appRuleTouchedRefresh = false;
                    bool restoreSmu = _appRuleAppliedSmu;
                    _appRuleAppliedSmu = false;

                    if (snap != null)
                        await RestorePreRuleSnapshotAsync(snap, restoreRefresh, restoreSmu).ConfigureAwait(false);

                    StateChanged?.Invoke();
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Logger.Warn("AppProfiles: evaluation error.", ex);
            }
            finally
            {
                _appProfileGate.Release();
            }
        });
    }

    private void OnSystemPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (IsDisposed || _cts.IsCancellationRequested) return;

        if (e.Mode == PowerModes.Resume)
        {
            Logger.Info("Engine: system resumed from sleep; reinitializing hardware connections and state.");
            AcerWmiManager.InvalidateConnections();
            AcerCapabilitiesProvider.Invalidate();
            _cpuRamp.Reset();
            _gpuRamp.Reset();
            _antiThrottle.Reset();
            _antiThrottleOverridingAuto = false;
            _lastCurveApplyUtc = DateTime.MinValue;

            var token = _stopToken;
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(1500, token).ConfigureAwait(false);
                    var power = SystemInformation.PowerStatus;
                    bool online = power.PowerLineStatus == PowerLineStatus.Online;
                    _lastAcOnline = online;
                    IsAcPower = online;

                    await _powerGate.WaitAsync(token).ConfigureAwait(false);
                    try
                    {
                        var clamped = AcerWmiManager.ClampModeForSource(CurrentProfile, online);
                        CurrentProfile = clamped;

                        await AcerWmiManager.SetPowerModeAsync(clamped).ConfigureAwait(false);

                        if (BatteryLimit80Enabled)
                            await AcerWmiManager.SetChargeLimitAsync(true).ConfigureAwait(false);

                        if (CurrentFanMode == AppFanMode.Max && !AcerWmiManager.FansLockedForMode(clamped))
                            await AcerWmiManager.SetFansAsync(FanProfile.Max).ConfigureAwait(false);
                        else if (CurrentFanMode == AppFanMode.Custom && !AcerWmiManager.FansLockedForMode(clamped))
                            await ApplyCustomCurveForCurrentTempsAsync().ConfigureAwait(false);
                        else if (CurrentFanMode == AppFanMode.Auto)
                            await AcerWmiManager.SetFansAsync(FanProfile.Auto).ConfigureAwait(false);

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
            }, token);
            return;
        }

        if (e.Mode != PowerModes.StatusChange) return;
        bool acOnline = SystemInformation.PowerStatus.PowerLineStatus == PowerLineStatus.Online;
        if (acOnline == _lastAcOnline) return;
        _lastAcOnline = acOnline;
        IsAcPower = acOnline;

        var statusToken = _stopToken;
        _ = Task.Run(async () =>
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
        }, statusToken);
    }

    private void OnNitroKeyPressed(object? sender, EventArgs e)
    {
        lock (_nitroKeyGate)
        {
            var now = DateTime.UtcNow;
            if (now - _lastNitroKeyUtc < TimeSpan.FromMilliseconds(350)) return;
            _lastNitroKeyUtc = now;
        }

        var action = SettingsManager.Get(NitroKeyActionKey, "open").ToLowerInvariant();
        if (action == "off") return;
        Logger.Info($"Nitro key: executing action '{action}'.");
        if (action == "cycle")
        {
            _ = CyclePowerModeAsync();
            return;
        }
        ToggleMainPopupRequested?.Invoke();
    }

    private void OnHidModeKeyPressed(object? sender, EventArgs e) => HandlePhysicalModeKey("hid");

    private void OnFirmwareModeKeyPressed() => HandlePhysicalModeKey("wmi");

    private void HandlePhysicalModeKey(string source)
    {
        lock (_modeKeyGate)
        {
            var now = DateTime.UtcNow;
            if (now - _lastModeKeyUtc < TimeSpan.FromMilliseconds(400)) return;
            _lastModeKeyUtc = now;
        }

        Logger.Info($"Mode key: stepping power mode (source={source}).");
        _ = CyclePowerModeAsync();
    }

    public void RefreshNitroKeyInterception()
    {
        if (_nitroHook != null)
            _nitroHook.SwallowNitroKey = !string.Equals(SettingsManager.Get(NitroKeyActionKey, "open"), "off", StringComparison.OrdinalIgnoreCase);
    }

    private void OnGlobalHotkeyPressed(int id)
    {
        switch (id)
        {
            case HotkeyIdDashboard:
                ToggleMainPopupRequested?.Invoke();
                break;
            case HotkeyIdOverlay:
                SetOverlayEnabled(!OverlayEnabled);
                break;
            case HotkeyIdMuteMic:
                _ = Task.Run(() =>
                {
                    var mics = MicrophoneManager.Enumerate();
                    bool muteTarget = mics.Any(m => !m.Muted);
                    foreach (var m in mics) MicrophoneManager.SetMute(m.Id, muteTarget);
                    if (OsdToastsEnabled)
                    {
                        StatusOsdRequested?.Invoke(
                            Loc.IsRussian ? "Микрофон" : "Microphone",
                            muteTarget ? (Loc.IsRussian ? "Отключён (Mute)" : "Muted")
                                       : (Loc.IsRussian ? "Включён" : "Unmuted"));
                    }
                });
                break;
            case HotkeyIdWinLock:
                SetWinKeyLock(!WinKeyLocked, showOsd: true);
                break;
            case HotkeyIdCycleMode:
                _ = CyclePowerModeAsync();
                break;
            case HotkeyIdNvidiaApp:
                NvidiaTools.Open();
                break;
        }
    }

    public void RegisterHotkeys()
    {
        if (_hotkeyManager == null) return;
        int[] ids = { HotkeyIdDashboard, HotkeyIdOverlay, HotkeyIdMuteMic, HotkeyIdWinLock, HotkeyIdCycleMode, HotkeyIdNvidiaApp };
        _hotkeyManager.UnregisterAll(ids);

        TryReg(HotkeyIdDashboard, "Hotkey_Dashboard");
        TryReg(HotkeyIdOverlay, "Hotkey_Overlay");
        TryReg(HotkeyIdMuteMic, "Hotkey_MuteMic");
        TryReg(HotkeyIdWinLock, "Hotkey_WinLock");
        TryReg(HotkeyIdCycleMode, "Hotkey_CycleMode");
        TryReg(HotkeyIdNvidiaApp, "Hotkey_NvidiaApp");
    }

    private void TryReg(int id, string regKey)
    {
        var val = SettingsManager.Get(regKey, "");
        if (HotkeyBinding.TryParse(val, out var mod, out var vk))
            _hotkeyManager?.Register(id, mod, vk);
    }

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
        if (_previewMode)
        {
            StateChanged?.Invoke();
            return;
        }
        LoadSavedPreferences();
        RegisterHotkeys();
        RestartAppProfileWatcher();
        StateChanged?.Invoke();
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
        _pollTimer?.Dispose();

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

        // 3. Unhook events
        AppEvents.SettingsImported -= OnSettingsImported;
        if (!_previewMode)
        {
            FirmwareEvents.ModeKeyPressed -= OnFirmwareModeKeyPressed;
            FirmwareEvents.Stop();
            SystemEvents.PowerModeChanged -= OnSystemPowerModeChanged;
            AppEvents.HotkeysChanged -= RegisterHotkeys;
            AppEvents.AppProfilesChanged -= RestartAppProfileWatcher;
        }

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
                    AcerWmiManager.SetFansAsync(FanProfile.Auto).Wait(TimeSpan.FromSeconds(2));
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

        _processWatcher?.Dispose();
        _micWatcher?.Dispose();
        _hotkeyManager?.Dispose();
        _nitroHook?.Dispose();
        _gpuManager?.Dispose();
    }
}
