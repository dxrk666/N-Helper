using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using NHelper.Enums;
using NHelper.Managers;
using NHelper.Managers.Acer;

namespace NHelper.Simulation;

/// <summary>
/// Full in-memory virtual hardware/firmware backend backed by a <see cref="SimulationProfile"/>.
/// Emulates Acer WMI, 2024+ EC HID, Windows Power Plans / Modern Standby overlays, AMD SMU / Intel MSR,
/// ENEK LightingHID (0xFF5A), NVIDIA GPU telemetry/OC/caps, Display refresh rates, and battery/system metadata
/// with thread-safe command logging and typed assertion counters.
/// </summary>
internal sealed class SimulatedHardwareBackend
{
    private readonly object _gate = new();
    private readonly List<string> _commandLog = new();
    private readonly List<string> _diagnosticLog = new();
    private readonly List<ulong> _wmi0BWrites = new();
    private readonly HashSet<string> _gamingMethodSet;
    private readonly HashSet<string> _batteryMethodSet;
    private readonly KeyboardColor[] _wmiZoneColors =
    [
        new(0xFF, 0x6B, 0x00),
        new(0xFF, 0x6B, 0x00),
        new(0xFF, 0x6B, 0x00),
        new(0xFF, 0x6B, 0x00)
    ];
    private readonly byte[] _wmiKbRecord = new byte[16];
    private readonly byte[] _lastLightingHidPacket = new byte[64];

    private int _wmi0BWriteCount;
    private int _powerPlanWriteCount;
    private int _smuWriteCount;
    private int _ecWriteCount;
    private int _winLockWrites;
    private int _rgbWrites;
    private int _fanWrites;
    private int _backlightWrites;

    // Live mutable virtual hardware state
    public SimulationProfile Profile { get; }

    public PowerProfile CurrentWmiPowerMode { get; set; } = PowerProfile.Balanced;
    public PowerProfile CurrentEcHidPowerMode { get; set; } = PowerProfile.Balanced;
    public bool CoolBoostEnabled { get; set; }
    public bool BootLogoEnabled { get; set; }
    public byte CurrentGpuMuxMode { get; set; }
    public byte CurrentBootSoundRaw { get; set; } = 1;
    public bool WinLock { get; set; }
    public bool LcdOverdrive { get; set; }
    public bool ChargeLimit80Enabled { get; set; }
    public bool BatteryCalibrationActive { get; set; }
    public bool UsbChargingEnabled { get; set; }
    public int UsbChargingFloor { get; set; } = 20;

    public int CurrentKeyboardBrightness { get; set; }
    public int CurrentKeyboardTimeoutSeconds { get; set; }

    public FanBehaviorMode CpuFanMode { get; set; } = FanBehaviorMode.Auto;
    public FanBehaviorMode Gpu1FanMode { get; set; } = FanBehaviorMode.Auto;
    public FanBehaviorMode Gpu2FanMode { get; set; } = FanBehaviorMode.Auto;
    public int CpuFanSpeedPct { get; set; } = 40;
    public int Gpu1FanSpeedPct { get; set; } = 40;
    public int Gpu2FanSpeedPct { get; set; } = 40;

    public int CpuTempC { get; set; }
    public int CpuFanRpm { get; set; }
    public int GpuTempC { get; set; }
    public int GpuFanRpm { get; set; }
    public int Gpu2FanRpm { get; set; }
    public int CpuClockMhz { get; set; } = 3650;
    public bool IsAcOnline { get; set; }
    public int BatteryPercent { get; set; }

    public bool IsGpuSleepingD3 { get; set; }
    public int GpuCoreOffsetMhz { get; private set; }
    public int GpuMemoryOffsetMhz { get; private set; }
    public int GpuClockCapMhz { get; private set; }
    public int GpuMaxClockMhz { get; set; } = 2580;
    public int GpuThermalTargetC { get; private set; } = 87;
    public bool WhisperModeEnabled { get; private set; }

    public int CurrentRefreshHz { get; private set; }
    public IReadOnlyList<int> SupportedRefreshRatesHz { get; }

    // Sub-transports
    public SimulatedAcerWmiTransport WmiTransport { get; }
    public SimulatedEcHidTransport EcHidTransport { get; }
    public SimulatedPowerSchemeBackend PowerSchemeBackend { get; }
    public SimulatedSmuBackend Smu { get; }
    public SimulatedLightingHidBackend LightingHidBackend { get; }

    // Typed assertion counters & logs
    public IReadOnlyList<string> CommandLog { get { lock (_gate) return _commandLog.ToArray(); } }
    public IReadOnlyList<string> DiagnosticLog { get { lock (_gate) return _diagnosticLog.ToArray(); } }
    public IReadOnlyList<ulong> Wmi0BWrites { get { lock (_gate) return _wmi0BWrites.ToArray(); } }
    public int Wmi0BWriteCount => Volatile.Read(ref _wmi0BWriteCount);
    public int PowerPlanWriteCount => Volatile.Read(ref _powerPlanWriteCount);
    public int SmuWriteCount => Volatile.Read(ref _smuWriteCount);
    public int EcWriteCount => Volatile.Read(ref _ecWriteCount);
    public int WinLockWrites => Volatile.Read(ref _winLockWrites);
    public int RgbWrites => Volatile.Read(ref _rgbWrites);
    public int FanWrites => Volatile.Read(ref _fanWrites);
    public int BacklightWrites => Volatile.Read(ref _backlightWrites);

    public IReadOnlyList<KeyboardColor> WmiZoneColors { get { lock (_gate) return _wmiZoneColors.ToArray(); } }

    public SimulatedHardwareBackend(SimulationProfile profile)
    {
        Profile = profile ?? throw new ArgumentNullException(nameof(profile));
        _gamingMethodSet = new HashSet<string>(profile.GamingMethods ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        _batteryMethodSet = new HashSet<string>(profile.BatteryMethods ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);

        BootLogoEnabled = profile.InitialBootLogoEnabled;
        CurrentGpuMuxMode = profile.InitialGpuMuxMode;
        WinLock = profile.InitialWinLock;
        LcdOverdrive = profile.InitialLcdOverdrive;
        ChargeLimit80Enabled = profile.InitialChargeLimit80;

        CurrentKeyboardBrightness = Math.Clamp((int)profile.InitialKeyboardBrightnessByte, 0, 100);
        CurrentKeyboardTimeoutSeconds = Math.Max(0, profile.InitialKeyboardTimeoutSeconds);
        _wmiKbRecord[0] = 0; // Static
        _wmiKbRecord[2] = profile.InitialKeyboardBrightnessByte;
        _wmiKbRecord[8] = 3;
        _wmiKbRecord[9] = 1;

        var tel = profile.InitialTelemetry ?? new SimulatedTelemetrySpec();
        CpuTempC = tel.CpuTempC;
        CpuFanRpm = tel.CpuFanRpm;
        GpuTempC = tel.GpuTempC;
        GpuFanRpm = tel.GpuFanRpm;
        Gpu2FanRpm = tel.Gpu2FanRpm;
        IsAcOnline = tel.IsAcOnline;
        BatteryPercent = tel.BatteryPercent;
        SupportedRefreshRatesHz = tel.SupportedRefreshRatesHz is { Count: > 0 }
            ? tel.SupportedRefreshRatesHz.ToArray()
            : [60, 165];
        CurrentRefreshHz = SupportedRefreshRatesHz.Contains(tel.RefreshRateHz)
            ? tel.RefreshRateHz
            : SupportedRefreshRatesHz[^1];

        WmiTransport = new SimulatedAcerWmiTransport(this);
        EcHidTransport = new SimulatedEcHidTransport(this);
        PowerSchemeBackend = new SimulatedPowerSchemeBackend(this);
        Smu = new SimulatedSmuBackend(this);
        LightingHidBackend = new SimulatedLightingHidBackend(this);
    }

    internal void RecordCommand(string entry)
    {
        lock (_gate)
        {
            _commandLog.Add(entry);
        }
    }

    internal void RecordDiagnosticLog(string line)
    {
        lock (_gate)
        {
            if (_diagnosticLog.Count >= 4096)
                _diagnosticLog.RemoveAt(0);
            _diagnosticLog.Add(line);
        }
    }

    public void ClearCommandLog()
    {
        lock (_gate)
        {
            _commandLog.Clear();
            _wmi0BWrites.Clear();
            _wmi0BWriteCount = 0;
            _powerPlanWriteCount = 0;
            _smuWriteCount = 0;
            _ecWriteCount = 0;
            _winLockWrites = 0;
            _rgbWrites = 0;
            _fanWrites = 0;
            _backlightWrites = 0;
        }
    }

    private bool HasGamingMethod(string methodName) =>
        Profile.HasGamingClass && _gamingMethodSet.Contains(methodName);

    private void RecalculateFanRpms()
    {
        var baseTel = Profile.InitialTelemetry ?? new SimulatedTelemetrySpec();
        CpuFanRpm = CpuFanMode switch
        {
            FanBehaviorMode.Max => 5600,
            FanBehaviorMode.Custom => 1500 + CpuFanSpeedPct * 42,
            _ => baseTel.CpuFanRpm
        };
        GpuFanRpm = Gpu1FanMode switch
        {
            FanBehaviorMode.Max => 5800,
            FanBehaviorMode.Custom => 1500 + Gpu1FanSpeedPct * 44,
            _ => baseTel.GpuFanRpm
        };
        if ((Profile.FanTopologyMask & 0x0100) != 0)
        {
            Gpu2FanRpm = Gpu2FanMode switch
            {
                FanBehaviorMode.Max => 5600,
                FanBehaviorMode.Custom => 1500 + Gpu2FanSpeedPct * 42,
                _ => baseTel.Gpu2FanRpm > 0 ? baseTel.Gpu2FanRpm : baseTel.GpuFanRpm
            };
        }
    }

    // --- GPU / Display / Telemetry / System Info helpers ---

    internal bool TryGetGpuClocks(out int core, out int memory, out string? error)
    {
        lock (_gate)
        {
            if (!Profile.HasDiscreteNvidiaGpu)
            {
                core = 0;
                memory = 0;
                error = "No discrete NVIDIA GPU in simulated profile.";
                return false;
            }
            if (IsGpuSleepingD3)
            {
                core = 0;
                memory = 0;
                error = "Simulated dGPU is sleeping (D3).";
                return false;
            }
            core = GpuCoreOffsetMhz;
            memory = GpuMemoryOffsetMhz;
            error = null;
            return true;
        }
    }

    internal bool TrySetGpuClocks(int core, int memory, string source, out string? error)
    {
        lock (_gate)
        {
            if (!Profile.HasDiscreteNvidiaGpu)
            {
                error = "No discrete NVIDIA GPU in simulated profile.";
                return false;
            }
            if (IsGpuSleepingD3)
            {
                error = "Simulated dGPU is sleeping (D3).";
                return false;
            }
            GpuCoreOffsetMhz = core;
            GpuMemoryOffsetMhz = memory;
            error = null;
            _commandLog.Add($"[SIM GPU] SetClocks(core={core:+#;-#;0}MHz, mem={memory:+#;-#;0}MHz, source={source})");
            return true;
        }
    }

    internal void SetGpuClockCap(int mhz)
    {
        lock (_gate)
        {
            GpuClockCapMhz = Math.Max(0, mhz);
            _commandLog.Add($"[SIM GPU] SetClockCap({(GpuClockCapMhz > 0 ? $"{GpuClockCapMhz}MHz" : "none")})");
        }
    }

    internal void SetGpuThermalTarget(int celsius)
    {
        lock (_gate)
        {
            GpuThermalTargetC = celsius;
            _commandLog.Add($"[SIM GPU] SetThermalTarget({celsius}C)");
        }
    }

    internal void SetWhisperMode(bool enable)
    {
        lock (_gate)
        {
            WhisperModeEnabled = enable;
            _commandLog.Add($"[SIM GPU] WhisperMode({(enable ? "on" : "off")})");
        }
    }

    internal NvidiaGpuManager.GpuTelemetry ReadSimulatedGpuTelemetry()
    {
        lock (_gate)
        {
            if (!Profile.HasDiscreteNvidiaGpu || IsGpuSleepingD3)
                return new NvidiaGpuManager.GpuTelemetry { HasData = false };

            double limitW = CurrentWmiPowerMode switch
            {
                PowerProfile.Eco => 45,
                PowerProfile.Quiet => 65,
                PowerProfile.Balanced => 95,
                PowerProfile.Performance => 115,
                PowerProfile.Turbo => 140,
                _ => 95
            };

            return new NvidiaGpuManager.GpuTelemetry
            {
                HasData = true,
                Name = Profile.GpuName,
                Architecture = "Ada/Blackwell (SIM)",
                CoreTemp = GpuTempC,
                GpuLoad = 12,
                VramUsedMb = 768,
                VramTotalMb = 8192,
                PState = "P8",
                CurrentCoreClock = GpuClockCapMhz > 0 ? Math.Min(1850, GpuClockCapMhz) : 1850,
                CurrentMemoryClock = 7000,
                PowerDrawW = 14.5,
                MinPowerLimitW = 45,
                MaxPowerLimitW = 140,
                EnforcedPowerLimitW = limitW
            };
        }
    }

    internal CpuTelemetrySample ReadSimulatedCpuSample(int ecFallbackTempC)
    {
        lock (_gate)
        {
            var temp = CpuTempC > 0 ? CpuTempC : ecFallbackTempC;
            var source = Smu.IsAmdCpu && !PawnIo.IsAntiCheatPaused && Smu.IsPawnIoInstalled
                ? CpuTelemetrySource.PawnIoSmu
                : CpuTelemetrySource.EcWmi;
            double? watts = Smu.IsAmdCpu && !PawnIo.IsAntiCheatPaused ? 18.5 : null;
            return new CpuTelemetrySample(temp, watts, CpuClockMhz, source);
        }
    }

    internal AmdExtendedTelemetry ReadSimulatedAmdExtendedTelemetry()
    {
        lock (_gate)
        {
            var igpu = ReadSimulatedAmdIgpuSample();
            if (!Smu.IsAmdCpu || PawnIo.IsAntiCheatPaused || !Smu.IsPawnIoInstalled)
                return new AmdExtendedTelemetry(null, null, null, null, igpu);

            return new AmdExtendedTelemetry(
                CoreVoltageV: 1.085,
                StapmLimitW: Smu.StapmWatts,
                SlowLimitW: Smu.SlowPptWatts,
                FastLimitW: Smu.FastPptWatts,
                Igpu: igpu);
        }
    }

    internal AmdIgpuSample? ReadSimulatedAmdIgpuSample()
    {
        if (!Smu.IsAmdCpu)
            return null;

        return new AmdIgpuSample("AMD Radeon Graphics (SIM)", LoadPercent: 6, VramUsedMb: 512, VramDedicatedTotalMb: 2048);
    }

    internal DisplayManager.DisplayTarget GetSimulatedPrimaryDisplay()
    {
        lock (_gate)
        {
            return new DisplayManager.DisplayTarget(
                GdiName: @"\\.\DISPLAY1",
                Adapter: Profile.HasDiscreteNvidiaGpu ? Profile.GpuName : "Integrated Graphics",
                Monitor: "Internal Panel (SIM)",
                IsPrimary: true,
                Width: 1920,
                Height: 1200,
                CurrentHz: CurrentRefreshHz,
                Rates: SupportedRefreshRatesHz);
        }
    }

    internal int GetPrimaryMaxRefreshRate() =>
        SupportedRefreshRatesHz.Count > 0 ? SupportedRefreshRatesHz.Max() : 60;

    internal bool SetRefreshRate(string gdiName, int targetHz, RefreshMode mode, bool persist)
    {
        lock (_gate)
        {
            if (!SupportedRefreshRatesHz.Contains(targetHz))
                return false;

            CurrentRefreshHz = targetHz;
            _commandLog.Add($"[SIM Display] SetRefreshRate({gdiName}, {targetHz}Hz, mode={mode}, persist={persist})");
            return true;
        }
    }

    internal SystemInfoManager.BatteryHealthInfo GetSimulatedBatteryHealth() =>
        new(DesignCapacityMwh: 57500, FullChargeCapacityMwh: 55100, CycleCount: 38);

    internal SystemInfoManager.BatteryPowerTelemetry GetSimulatedBatteryPowerTelemetry()
    {
        lock (_gate)
        {
            bool charging = IsAcOnline && BatteryPercent < (ChargeLimit80Enabled ? 80 : 100);
            bool discharging = !IsAcOnline;
            return new SystemInfoManager.BatteryPowerTelemetry(
                PowerOnline: IsAcOnline,
                Charging: charging,
                Discharging: discharging,
                ChargeRateMw: charging ? 24500 : 0,
                DischargeRateMw: discharging ? 14200 : 0,
                VoltageMv: 15800);
        }
    }

    internal SystemInfoManager.HardwareNames GetSimulatedHardwareNames()
    {
        var cpuShort = SystemInfoManager.ShortenCpuName(Profile.CpuName);
        var discreteShort = Profile.HasDiscreteNvidiaGpu
            ? SystemInfoManager.ShortenGpuName(Profile.GpuName)
            : (!string.IsNullOrWhiteSpace(Profile.GpuName) &&
               (Profile.GpuName.Contains("Radeon RX", StringComparison.OrdinalIgnoreCase) ||
                Profile.GpuName.Contains("Intel Arc", StringComparison.OrdinalIgnoreCase)))
                ? SystemInfoManager.ShortenGpuName(Profile.GpuName)
                : null;
        var igpuShort = Smu.IsAmdCpu ? "Radeon Graphics" : "Intel Iris Xe";
        return new SystemInfoManager.HardwareNames(
            CpuShort: cpuShort,
            DiscreteGpuShort: discreteShort,
            IntegratedGpuShort: igpuShort,
            HasNvidiaGpu: Profile.HasDiscreteNvidiaGpu);
    }

    // =========================================================================
    // 1. SimulatedAcerWmiTransport : IAcerWmiTransport
    // =========================================================================

    internal sealed class SimulatedAcerWmiTransport : IAcerWmiTransport
    {
        private readonly SimulatedHardwareBackend _owner;

        public SimulatedAcerWmiTransport(SimulatedHardwareBackend owner)
        {
            _owner = owner;
        }

        public bool IsHardwareSupported() => _owner.Profile.HasGamingClass;
        public void InvalidateConnections() { }
        public void InvalidateGaming() { }
        public void InvalidateBattery() { }

        public T ExecuteLocked<T>(Func<T> action)
        {
            lock (_owner._gate)
                return action();
        }

        public bool IsGamingAvailable() => _owner.Profile.HasGamingClass;

        public bool InvokeGaming(string methodName, ulong input)
        {
            var raw = InvokeGamingRaw(methodName, input);
            return raw is { } v && (v & AcerWmiProtocol.ByteMask) == 0;
        }

        public ulong? InvokeGamingRaw(string methodName, ulong input)
        {
            TryInvokeGamingRaw(methodName, input, out var output);
            return output;
        }

        public bool TryInvokeGamingRaw(string methodName, ulong input, out ulong? output)
        {
            lock (_owner._gate)
            {
                output = null;
                if (!_owner.HasGamingMethod(methodName))
                    return false;

                switch (methodName)
                {
                    case AcerWmiProtocol.GetGamingMiscSetting:
                        output = HandleGetGamingMiscSetting((uint)(input & 0xFFFFFFFFu));
                        return true;

                    case AcerWmiProtocol.SetGamingMiscSetting:
                        output = HandleSetGamingMiscSetting(input);
                        return true;

                    case AcerWmiProtocol.GetGamingProfile:
                        output = HandleGetGamingProfile();
                        return true;

                    case AcerWmiProtocol.SetGamingProfile:
                        output = HandleSetGamingProfile(input);
                        return true;

                    case AcerWmiProtocol.GetGamingSysInfo:
                        output = HandleGetGamingSysInfo((uint)(input & 0xFFFFFFFFu));
                        return true;

                    case AcerWmiProtocol.GetGamingFanBehavior:
                        output = HandleGetGamingFanBehavior((uint)(input & 0xFFFFFFFFu));
                        return true;

                    case AcerWmiProtocol.SetGamingFanBehavior:
                        output = HandleSetGamingFanBehavior(input);
                        return true;

                    case AcerWmiProtocol.SetGamingFanSpeed:
                        output = HandleSetGamingFanSpeed(input);
                        return true;

                    case AcerWmiProtocol.GetGamingRgbKb:
                        output = HandleGetGamingRgbKb((uint)(input & 0xFFFFFFFFu));
                        return output.HasValue;

                    case AcerWmiProtocol.SetGamingRgbKb:
                        output = HandleSetGamingRgbKb(input);
                        return true;

                    case AcerWmiProtocol.SetGamingLED:
                        _owner._commandLog.Add($"[SIM WMI] SetGamingLED(scalar=0x{input:X})");
                        Interlocked.Increment(ref _owner._rgbWrites);
                        output = 0UL;
                        return true;

                    default:
                        return false;
                }
            }
        }

        private ulong HandleGetGamingMiscSetting(uint setting) => setting switch
        {
            AcerWmiProtocol.SupportedProfilesSetting => _owner.Profile.SupportedProfiles.EffectiveRaw,
            (uint)AcerWmiProtocol.PowerModeOpcode => _owner.Profile.SupportsWmiPowerMode0B
                ? ((ulong)_owner.CurrentWmiPowerMode << 8)
                : 1UL,
            0x08u => _owner.Profile.BootLogoWmi08Supported
                ? ((ulong)(_owner.BootLogoEnabled ? 1 : 0) << 8)
                : 1UL,
            AcerWmiProtocol.GpuMuxSupportSetting => _owner.Profile.SupportsGpuMux
                ? ((ulong)_owner.Profile.GpuMuxMask << 8)
                : 1UL,
            AcerWmiProtocol.GpuMuxSetting => _owner.Profile.SupportsGpuMux
                ? ((ulong)_owner.CurrentGpuMuxMode << 8)
                : 1UL,
            AcerWmiProtocol.BootSoundSetting => _owner.Profile.SupportsBootSound
                ? ((ulong)_owner.CurrentBootSoundRaw << 8)
                : 1UL,
            _ => 1UL
        };

        private ulong HandleSetGamingMiscSetting(ulong payload)
        {
            byte setting = (byte)(payload & 0xFF);
            byte value = (byte)((payload >> 8) & 0xFF);
            _owner._commandLog.Add($"[SIM WMI] SetGamingMiscSetting(0x{payload:X})");

            switch (setting)
            {
                case (byte)AcerWmiProtocol.PowerModeOpcode:
                    _owner._wmi0BWrites.Add(payload);
                    Interlocked.Increment(ref _owner._wmi0BWriteCount);
                    if (Enum.IsDefined(typeof(PowerProfile), (ulong)value))
                        _owner.CurrentWmiPowerMode = (PowerProfile)value;
                    return 0UL;

                case 0x08:
                    if (!_owner.Profile.BootLogoWmi08Supported) return 1UL;
                    _owner.BootLogoEnabled = value != 0;
                    return 0UL;

                case (byte)AcerWmiProtocol.GpuMuxSetting:
                    if (!_owner.Profile.SupportsGpuMux) return 1UL;
                    _owner.CurrentGpuMuxMode = value;
                    return 0UL;

                case (byte)AcerWmiProtocol.BootSoundSetting:
                    if (!_owner.Profile.SupportsBootSound) return 1UL;
                    _owner.CurrentBootSoundRaw = value;
                    return 0UL;

                default:
                    return 1UL;
            }
        }

        private ulong HandleGetGamingProfile()
        {
            ulong raw = 0UL; // byte 0 = status 0
            ulong winLockByte = _owner.Profile.SupportsWinLock
                ? (_owner.Profile.WinLockInvertedByte3
                    ? (_owner.WinLock ? 0UL : 1UL)
                    : (_owner.WinLock ? 1UL : 0UL))
                : 0xFFUL;
            ulong overdriveByte = _owner.Profile.SupportsLcdOverdrive
                ? (_owner.LcdOverdrive ? 1UL : 0UL)
                : 0xFFUL;

            raw |= winLockByte << AcerWmiProtocol.WinLockProfileByteShift;
            raw |= overdriveByte << 48;
            return raw;
        }

        private ulong HandleSetGamingProfile(ulong payload)
        {
            _owner._commandLog.Add($"[SIM WMI] SetGamingProfile(0x{payload:X})");
            var selector = (byte)(payload & 0xFF);
            var handled = false;

            if ((selector & 0x02) != 0)
            {
                if (!_owner.Profile.SupportsWinLock) return 1UL;
                var b3 = (byte)((payload >> AcerWmiProtocol.WinLockProfileByteShift) & 0xFF);
                _owner.WinLock = _owner.Profile.WinLockInvertedByte3 ? b3 == 0 : b3 != 0;
                Interlocked.Increment(ref _owner._winLockWrites);
                handled = true;
            }

            if ((selector & 0x10) != 0)
            {
                if (!_owner.Profile.SupportsLcdOverdrive) return 1UL;
                var b6 = (byte)((payload >> 48) & 0xFF);
                _owner.LcdOverdrive = b6 == 1;
                handled = true;
            }

            return handled ? 0UL : 1UL;
        }

        private ulong HandleGetGamingSysInfo(uint address) => address switch
        {
            AcerWmiProtocol.FanTopologyQuery => (ulong)_owner.Profile.FanTopologyMask << 24,
            AcerWmiProtocol.SysInfoBatteryBoost => _owner.IsAcOnline ? (1UL << 40) : 0UL,
            AcerWmiProtocol.CpuTemperature => (ulong)Math.Clamp(_owner.CpuTempC, 0, 255) << 8,
            AcerWmiProtocol.CpuFanRpm => (ulong)Math.Clamp(_owner.CpuFanRpm, 0, 65535) << 8,
            AcerWmiProtocol.GpuFanRpm => (ulong)Math.Clamp(_owner.GpuFanRpm, 0, 65535) << 8,
            AcerWmiProtocol.Gpu2FanRpm => (ulong)Math.Clamp(_owner.Gpu2FanRpm, 0, 65535) << 8,
            AcerWmiProtocol.GpuTemperaturePrimary or AcerWmiProtocol.GpuTemperatureFallbackB =>
                (ulong)Math.Clamp(_owner.GpuTempC, 0, 255) << 8,
            _ => 1UL
        };

        private ulong HandleGetGamingFanBehavior(uint queryMask)
        {
            ulong result = 0UL;
            if ((queryMask & AcerWmiProtocol.FanMaskCpu) != 0)
                result |= ((ulong)_owner.CpuFanMode & 0x03UL) << 8;
            if ((queryMask & AcerWmiProtocol.FanMaskGpu1) != 0)
                result |= ((ulong)_owner.Gpu1FanMode & 0x03UL) << 14;
            if ((queryMask & AcerWmiProtocol.FanMaskGpu2) != 0)
                result |= ((ulong)_owner.Gpu2FanMode & 0x03UL) << 16;

            // Legacy single-GPU probe masks (0x02 / 0x04)
            if (queryMask == AcerWmiProtocol.FanBehaviorQueryGpuA)
                result |= ((ulong)_owner.Gpu1FanMode & 0x03UL) << 10;
            else if (queryMask == AcerWmiProtocol.FanBehaviorQueryGpuB)
                result |= ((ulong)_owner.Gpu1FanMode & 0x03UL) << 12;

            return result;
        }

        private ulong HandleSetGamingFanBehavior(ulong payload)
        {
            _owner._commandLog.Add($"[SIM WMI] SetGamingFanBehavior(0x{payload:X})");
            Interlocked.Increment(ref _owner._fanWrites);

            var mask = (uint)(payload & 0xFF);
            if ((mask & AcerWmiProtocol.FanMaskCpu) != 0)
            {
                var mode = (FanBehaviorMode)((payload >> 16) & 0x03UL);
                if (mode is FanBehaviorMode.Auto or FanBehaviorMode.Max or FanBehaviorMode.Custom)
                    _owner.CpuFanMode = mode;
            }
            if ((mask & AcerWmiProtocol.FanMaskGpu1) != 0)
            {
                var mode = (FanBehaviorMode)((payload >> 22) & 0x03UL);
                if (mode is FanBehaviorMode.Auto or FanBehaviorMode.Max or FanBehaviorMode.Custom)
                    _owner.Gpu1FanMode = mode;
            }
            if ((mask & AcerWmiProtocol.FanMaskGpu2) != 0)
            {
                var mode = (FanBehaviorMode)((payload >> 24) & 0x03UL);
                if (mode is FanBehaviorMode.Auto or FanBehaviorMode.Max or FanBehaviorMode.Custom)
                    _owner.Gpu2FanMode = mode;
            }

            _owner.RecalculateFanRpms();
            return 0UL;
        }

        private ulong HandleSetGamingFanSpeed(ulong payload)
        {
            _owner._commandLog.Add($"[SIM WMI] SetGamingFanSpeed(0x{payload:X})");
            Interlocked.Increment(ref _owner._fanWrites);

            if (!_owner.Profile.SupportsCustomFans)
                return 1UL;

            var dev = payload & 0xFF;
            var pct = Math.Clamp((int)((payload >> 8) & 0xFF), 0, 100);
            switch (dev)
            {
                case AcerWmiProtocol.CpuFanDevice:
                    _owner.CpuFanSpeedPct = pct;
                    break;
                case AcerWmiProtocol.GpuFanDeviceA:
                case AcerWmiProtocol.GpuFanDeviceB:
                    _owner.Gpu1FanSpeedPct = pct;
                    break;
                case AcerWmiProtocol.GpuFanDevice2:
                    _owner.Gpu2FanSpeedPct = pct;
                    break;
                default:
                    return 1UL;
            }

            _owner.RecalculateFanRpms();
            return 0UL;
        }

        private ulong? HandleGetGamingRgbKb(uint zoneMask)
        {
            if (_owner.Profile.LegacyWmiRgbProtocol)
                return 1UL; // Non-zero status -> triggers legacy write-only detection in WmiKeyboard

            int zoneIdx = zoneMask switch
            {
                0x01 => 0,
                0x02 => 1,
                0x04 => 2,
                0x08 => 3,
                _ => -1
            };
            if (zoneIdx < 0) return 1UL;

            var c = _owner._wmiZoneColors[zoneIdx];
            return ((ulong)c.R << 8) | ((ulong)c.G << 16) | ((ulong)c.B << 24);
        }

        private ulong HandleSetGamingRgbKb(ulong payload)
        {
            _owner._commandLog.Add($"[SIM WMI] SetGamingRgbKb(0x{payload:X})");
            Interlocked.Increment(ref _owner._rgbWrites);

            var mask = (byte)(payload & 0x0F);
            var color = new KeyboardColor(
                (byte)((payload >> 8) & 0xFF),
                (byte)((payload >> 16) & 0xFF),
                (byte)((payload >> 24) & 0xFF));

            for (int i = 0; i < 4; i++)
            {
                if ((mask & (1 << i)) != 0)
                    _owner._wmiZoneColors[i] = color;
            }

            return 0UL;
        }

        public ulong? ReadGamingMethod(string methodName, uint input, bool logFailure = true) =>
            InvokeGamingRaw(methodName, input);

        public ulong? ReadGamingSensorRaw(uint address) =>
            InvokeGamingRaw(AcerWmiProtocol.GetGamingSysInfo, address);

        public ulong? ReadGamingScalar(string methodName, ulong input) =>
            InvokeGamingRaw(methodName, input);

        public bool WriteGamingScalar(string methodName, ulong input) =>
            InvokeGaming(methodName, input);

        public bool WriteGamingArray(string methodName, byte[] input)
        {
            ArgumentNullException.ThrowIfNull(input);
            lock (_owner._gate)
            {
                if (!_owner.HasGamingMethod(methodName))
                    return false;

                if (string.Equals(methodName, AcerWmiProtocol.SetGamingKBBacklight, StringComparison.OrdinalIgnoreCase))
                {
                    if (!_owner.Profile.SetGamingKBBacklightIsArray)
                        return false;

                    var copyLen = Math.Min(_owner._wmiKbRecord.Length, input.Length);
                    Array.Copy(input, _owner._wmiKbRecord, copyLen);
                    if (input.Length > 2)
                        _owner.CurrentKeyboardBrightness = Math.Clamp((int)input[2], 0, 100);
                    _owner._commandLog.Add($"[SIM WMI] SetGamingKBBacklight({Convert.ToHexString(input)})");
                    Interlocked.Increment(ref _owner._rgbWrites);
                    Interlocked.Increment(ref _owner._backlightWrites);
                    return true;
                }

                if (string.Equals(methodName, AcerWmiProtocol.SetGamingLED, StringComparison.OrdinalIgnoreCase))
                {
                    _owner._commandLog.Add($"[SIM WMI] SetGamingLED(array={Convert.ToHexString(input)})");
                    Interlocked.Increment(ref _owner._rgbWrites);
                    return true;
                }

                return false;
            }
        }

        public byte[]? ReadGamingArray(string methodName) =>
            ReadGamingArray(methodName, logFailure: true, invalidateOnError: true);

        public byte[]? ReadGamingArray(string methodName, bool logFailure, bool invalidateOnError)
        {
            lock (_owner._gate)
            {
                if (!_owner.HasGamingMethod(methodName))
                    return null;

                if (string.Equals(methodName, AcerWmiProtocol.GetGamingKBBacklight, StringComparison.OrdinalIgnoreCase))
                {
                    if (!_owner.Profile.GetGamingKBBacklightReadable)
                        return null;
                    return (byte[])_owner._wmiKbRecord.Clone();
                }

                return null;
            }
        }

        public bool GamingInputIsArray(string methodName)
        {
            if (string.Equals(methodName, AcerWmiProtocol.SetGamingKBBacklight, StringComparison.OrdinalIgnoreCase))
                return _owner.Profile.SetGamingKBBacklightIsArray;

            if (string.Equals(methodName, AcerWmiProtocol.SetGamingLED, StringComparison.OrdinalIgnoreCase))
            {
                var smbios = _owner.Profile.BuildSmbios();
                return smbios.LedArrayLength > 8;
            }

            return false;
        }

        public string GamingInputShape(string methodName) =>
            GamingInputIsArray(methodName) ? "uint8[]" : "uint64";

        public bool TryReadActionFunction(uint input, out ulong value)
        {
            lock (_owner._gate)
            {
                value = 0;
                if (!_owner.Profile.HasActionClass)
                    return false;

                if (input == 0x0007u)
                {
                    switch (_owner.Profile.ApgeAction)
                    {
                        case AcerActionFunction.OperatingMode:
                            value = 0x06UL << 16;
                            return true;
                        case AcerActionFunction.CoolBoost:
                            value = 0x01UL << 16;
                            return true;
                        default:
                            value = 1UL;
                            return false;
                    }
                }

                if (input == AcerWmiProtocol.CoolBoostRead)
                {
                    if (_owner.Profile.ApgeAction != AcerActionFunction.CoolBoost)
                    {
                        value = 1UL;
                        return true;
                    }
                    value = (_owner.CoolBoostEnabled ? 1UL : 0UL) << 8;
                    return true;
                }

                if (input == AcerWmiProtocol.UsbChargingQuery)
                {
                    if (!_owner.Profile.SupportsUsbCharging)
                    {
                        value = 1UL;
                        return true;
                    }
                    value = ((ulong)(_owner.UsbChargingEnabled ? AcerWmiProtocol.UsbChargingOn : AcerWmiProtocol.UsbChargingOff) << 8)
                          | ((ulong)_owner.UsbChargingFloor << 16);
                    return true;
                }

                if (input == AcerWmiProtocol.ActionFunctionAcStatus)
                {
                    ulong bits = _owner.IsAcOnline ? 0x03UL : 0x00UL;
                    value = bits << 8;
                    return true;
                }

                // Backlight query: ((hotkey << 8) | 0x80001)
                if ((input & 0xFFFF00FFu) == 0x00080001u)
                {
                    var kbType = _owner.Profile.KeyboardBacklightType;
                    if (kbType == SimulatedKeyboardBacklightType.SingleColorWmi)
                    {
                        var timeout = _owner.Profile.KeyboardTimeoutSupported ? _owner.CurrentKeyboardTimeoutSeconds : 0;
                        value = ((ulong)Math.Clamp(_owner.CurrentKeyboardBrightness, 0, 100) << 32)
                              | ((ulong)Math.Clamp(timeout, 0, 255) << 40);
                        return true;
                    }
                    if (kbType == SimulatedKeyboardBacklightType.SingleColorWriteOnly)
                    {
                        // Write-only / readback-blind single-color WMI firmware always reports brightness=0.
                        var timeout = _owner.Profile.KeyboardTimeoutSupported ? _owner.CurrentKeyboardTimeoutSeconds : 0;
                        value = (ulong)Math.Clamp(timeout, 0, 255) << 40;
                        return true;
                    }
                    if (kbType == SimulatedKeyboardBacklightType.FourZoneWmiRgb && _owner.Profile.KeyboardTimeoutSupported)
                    {
                        value = ((ulong)Math.Clamp(_owner.CurrentKeyboardBrightness, 0, 100) << 32)
                              | ((ulong)Math.Clamp(_owner.CurrentKeyboardTimeoutSeconds, 0, 255) << 40);
                        return true;
                    }

                    value = 1UL;
                    return false;
                }

                // Hotkey device state query (e.g. touchpad 0x83 -> 0x00028301)
                if ((input & 0xFFFF00FFu) == 0x00020001u)
                {
                    value = 0x20000UL; // enabled, status 0
                    return true;
                }

                value = 1UL;
                return false;
            }
        }

        public bool TryWriteActionFunction(ulong value)
        {
            lock (_owner._gate)
            {
                if (!_owner.Profile.HasActionClass)
                    return false;

                _owner._commandLog.Add($"[SIM WMI] APGeAction.SetFunction(0x{value:X})");

                // CoolBoost write: 0x07 | (on << 16)
                if ((value & 0xFF) == 0x07)
                {
                    if (_owner.Profile.ApgeAction != AcerActionFunction.CoolBoost)
                        return false;
                    _owner.CoolBoostEnabled = ((value >> 16) & 1UL) != 0;
                    return true;
                }

                // USB charging write: 0x04 | (state << 8) | (floor << 16)
                if ((value & 0xFF) == AcerWmiProtocol.UsbChargingQuery)
                {
                    if (!_owner.Profile.SupportsUsbCharging)
                        return false;
                    var state = (byte)((value >> 8) & 0xFF);
                    var floor = (int)((value >> 16) & 0xFF);
                    _owner.UsbChargingEnabled = state == AcerWmiProtocol.UsbChargingOn;
                    if (AcerWmiProtocol.UsbChargingFloors.Contains(floor))
                        _owner.UsbChargingFloor = floor;
                    return true;
                }

                // Keyboard backlight / auto-off write: low bits 0x00080002 (flags) + (hotkey << 8)
                if ((value & 0xFFFF00FFUL) == 0x00080002UL)
                {
                    var kbType = _owner.Profile.KeyboardBacklightType;
                    if (kbType is SimulatedKeyboardBacklightType.None or SimulatedKeyboardBacklightType.SingleColorEcHid)
                        return false;

                    var level = (int)((value >> 32) & 0xFF);
                    var timeout = (int)((value >> 40) & 0xFF);
                    Interlocked.Increment(ref _owner._backlightWrites);

                    // Honor reduced brightness step hardware (e.g. ANV15-41 [0, 50, 100] silently discards 25 & 75).
                    var steps = _owner.Profile.KeyboardBrightnessSteps;
                    if (steps == null || steps.Length == 0 || steps.Contains(level))
                        _owner.CurrentKeyboardBrightness = Math.Clamp(level, 0, 100);

                    if (_owner.Profile.KeyboardTimeoutSupported)
                        _owner.CurrentKeyboardTimeoutSeconds = Math.Clamp(timeout, 0, 255);

                    return true;
                }

                return false;
            }
        }

        public BatteryWriteResult TrySetBatteryHealthControl(byte batteryNo, byte functionMask, byte functionStatus)
        {
            lock (_owner._gate)
            {
                if (!_owner.Profile.HasBatteryClass)
                    return new BatteryWriteResult(ClassAvailable: false, Invoked: false, ReturnCode: null);

                _owner._commandLog.Add(
                    $"[SIM WMI] SetBatteryHealthControl(bat={batteryNo}, mask=0x{functionMask:X2}, status={functionStatus})");

                if (functionMask == AcerWmiProtocol.BatteryFunctionMask && _owner.Profile.SupportsChargeLimit80)
                {
                    _owner.ChargeLimit80Enabled = functionStatus != 0;
                    return new BatteryWriteResult(true, true, 0u);
                }

                if (functionMask == AcerWmiProtocol.BatteryCalibrationMask && _owner.Profile.SupportsBatteryCalibration)
                {
                    _owner.BatteryCalibrationActive = functionStatus != 0;
                    return new BatteryWriteResult(true, true, 0u);
                }

                return new BatteryWriteResult(true, true, 1u);
            }
        }

        public BatteryCalibrationStatusRaw? GetBatteryHealthControlStatus(byte batteryNo, byte functionQuery)
        {
            lock (_owner._gate)
            {
                if (!_owner.Profile.HasBatteryClass)
                    return null;

                byte fnList = 0;
                if (_owner.Profile.SupportsChargeLimit80) fnList |= 0x01;
                if (_owner.Profile.SupportsBatteryCalibration) fnList |= 0x02;

                var statuses = new byte[]
                {
                    (byte)(_owner.ChargeLimit80Enabled ? 1 : 0),
                    (byte)(_owner.BatteryCalibrationActive ? 1 : 0)
                };
                return new BatteryCalibrationStatusRaw(fnList, statuses);
            }
        }

        public WmiClassInfo ProbeGamingClass() =>
            new(_owner.Profile.HasGamingClass,
                _owner.Profile.HasGamingClass ? @"root\wmi:AcerGamingFunction" : null,
                _owner.Profile.HasGamingClass ? _owner.Profile.GamingMethods : Array.Empty<string>());

        public WmiClassInfo ProbeBatteryClass() =>
            new(_owner.Profile.HasBatteryClass,
                _owner.Profile.HasBatteryClass ? @"root\wmi:BatteryControl" : null,
                _owner.Profile.HasBatteryClass ? _owner.Profile.BatteryMethods : Array.Empty<string>());

        public bool TryGetClassMethods(string className, out string[] methods)
        {
            if (string.Equals(className, AcerWmiProtocol.GamingClass, StringComparison.OrdinalIgnoreCase))
            {
                methods = _owner.Profile.HasGamingClass ? _owner.Profile.GamingMethods : Array.Empty<string>();
                return _owner.Profile.HasGamingClass;
            }
            if (string.Equals(className, AcerWmiProtocol.BatteryClass, StringComparison.OrdinalIgnoreCase))
            {
                methods = _owner.Profile.HasBatteryClass ? _owner.Profile.BatteryMethods : Array.Empty<string>();
                return _owner.Profile.HasBatteryClass;
            }
            if (string.Equals(className, AcerWmiProtocol.ActionClass, StringComparison.OrdinalIgnoreCase))
            {
                methods = _owner.Profile.HasActionClass ? ["GetFunction", "SetFunction"] : Array.Empty<string>();
                return _owner.Profile.HasActionClass;
            }
            methods = Array.Empty<string>();
            return false;
        }

        public bool IsActionClassPresent() => _owner.Profile.HasActionClass;

        public string[] GetClassMethods(string className) =>
            TryGetClassMethods(className, out var methods) ? methods : Array.Empty<string>();
    }

    // =========================================================================
    // 2. SimulatedEcHidTransport : IAcerEcHidTransport
    // =========================================================================

    internal sealed class SimulatedEcHidTransport : IAcerEcHidTransport
    {
        private readonly SimulatedHardwareBackend _owner;

        public SimulatedEcHidTransport(SimulatedHardwareBackend owner)
        {
            _owner = owner;
        }

        public EcHidInfo? Probe()
        {
            lock (_owner._gate)
            {
                var p = _owner.Profile;
                if (!p.HasEcHid) return null;

                var modes = p.EcHidModes is { Length: > 0 }
                    ? p.EcHidModes
                    : [PowerProfile.Eco, PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Performance, PowerProfile.Turbo];

                ushort cap = modes.Length switch
                {
                    >= 5 => 5,
                    4 => 4,
                    3 => 3,
                    _ => (ushort)modes.Length
                };

                var version = !string.IsNullOrWhiteSpace(p.EcHidVersion)
                    ? p.EcHidVersion
                    : (p.EcHidSupportsBacklight ? "0.7" : "0.5");

                return new EcHidInfo(
                    DevicePath: $@"\\?\SIM_ECHID#{p.Id}#1025_174B",
                    VendorId: 0x1025,
                    ProductId: 0x174B,
                    UsagePage: 0xFF05,
                    Usage: 0x0001,
                    FeatureLength: 65,
                    Version: version,
                    Capability: cap,
                    Modes: modes,
                    BatteryBoost: p.EcHidBatteryBoost ?? (ushort)(_owner.IsAcOnline ? 1 : 0),
                    Adapter: p.EcHidAdapter ?? (ushort)(_owner.IsAcOnline ? 1 : 0),
                    OverclockProfiles: null,
                    ModeLimit: p.EcHidModeLimit ?? 0,
                    UsbCAdapter: 0);
            }
        }

        public PowerProfile? GetMode()
        {
            lock (_owner._gate)
            {
                return _owner.Profile.HasEcHid ? _owner.CurrentEcHidPowerMode : null;
            }
        }

        public bool SetMode(PowerProfile profile)
        {
            lock (_owner._gate)
            {
                if (!_owner.Profile.HasEcHid) return false;
                if (!_owner.Profile.EcHidModes.Contains(profile)) return false;

                _owner.CurrentEcHidPowerMode = profile;
                _owner.CurrentWmiPowerMode = profile;
                _owner._commandLog.Add($"[SIM EC] SetMode({profile})");
                Interlocked.Increment(ref _owner._ecWriteCount);
                return true;
            }
        }

        public (int Brightness, int TimeoutSeconds)? GetKeyboardBacklight()
        {
            lock (_owner._gate)
            {
                if (!_owner.Profile.HasEcHid || !_owner.Profile.EcHidSupportsBacklight)
                    return null;

                return (_owner.CurrentKeyboardBrightness, _owner.CurrentKeyboardTimeoutSeconds);
            }
        }

        public bool SetKeyboardBacklight(int brightness, int timeoutSeconds)
        {
            lock (_owner._gate)
            {
                if (!_owner.Profile.HasEcHid || !_owner.Profile.EcHidSupportsBacklight)
                    return false;

                _owner.CurrentKeyboardBrightness = Math.Clamp(brightness, 0, 100);
                _owner.CurrentKeyboardTimeoutSeconds = Math.Max(0, timeoutSeconds);
                _owner._commandLog.Add($"[SIM EC] SetKeyboardBacklight(brightness={_owner.CurrentKeyboardBrightness}%, timeout={_owner.CurrentKeyboardTimeoutSeconds}s)");
                Interlocked.Increment(ref _owner._ecWriteCount);
                Interlocked.Increment(ref _owner._backlightWrites);
                return true;
            }
        }

        public EcHidDynamicPowerStatus? ReadDynamicPowerStatus()
        {
            lock (_owner._gate)
            {
                var p = _owner.Profile;
                if (!p.HasEcHid) return null;

                return new EcHidDynamicPowerStatus(
                    BatteryBoost: p.EcHidBatteryBoost ?? (ushort)(_owner.IsAcOnline ? 1 : 0),
                    Adapter: p.EcHidAdapter ?? (ushort)(_owner.IsAcOnline ? 1 : 0),
                    OverclockProfiles: null,
                    ModeLimit: p.EcHidModeLimit ?? 0,
                    UsbCAdapter: 0);
            }
        }

        public IReadOnlyList<AcerEcHid.HidSummary> ListDiagnosticDevices()
        {
            var list = new List<AcerEcHid.HidSummary>();
            if (_owner.Profile.HasEcHid)
                list.Add(new AcerEcHid.HidSummary(0x1025, 0x174B, 0xFF05, 0x0001, 65));
            if (_owner.Profile.KeyboardBacklightType == SimulatedKeyboardBacklightType.LightingHidRgb)
                list.Add(new AcerEcHid.HidSummary(0x0CF2, 0x0001, 0xFF5A, 0x0001, 64));
            return list;
        }
    }

    // =========================================================================
    // 3. SimulatedPowerSchemeBackend : CpuPowerManager.IPowerSchemeBackend
    // =========================================================================

    internal sealed class SimulatedPowerSchemeBackend : CpuPowerManager.IPowerSchemeBackend
    {
        private readonly SimulatedHardwareBackend _owner;
        private readonly Dictionary<(Guid Scheme, Guid SubGroup, Guid Setting, bool Ac), uint> _values = new();
        private Guid _activeScheme = CpuPowerManager.BalancedSchemeGuid;
        private Guid _activeOverlay = CpuPowerManager.BalancedOverlayGuid;

        public Guid ActiveScheme { get { lock (_owner._gate) return _activeScheme; } }
        public Guid ActiveOverlay { get { lock (_owner._gate) return _activeOverlay; } }

        public SimulatedPowerSchemeBackend(SimulatedHardwareBackend owner)
        {
            _owner = owner;
            SeedDefaults(CpuPowerManager.PowerSaverSchemeGuid, eppAc: 80, eppDc: 90, boostAc: 0, boostDc: 0);
            SeedDefaults(CpuPowerManager.BalancedSchemeGuid, eppAc: 50, eppDc: 60, boostAc: 2, boostDc: 2);
            SeedDefaults(CpuPowerManager.HighPerformanceSchemeGuid, eppAc: 0, eppDc: 30, boostAc: 2, boostDc: 2);
        }

        private void SeedDefaults(Guid scheme, uint eppAc, uint eppDc, uint boostAc, uint boostDc)
        {
            var sub = CpuPowerManager.ProcessorSubgroupGuid;
            _values[(scheme, sub, CpuPowerManager.EppSettingGuid, true)] = eppAc;
            _values[(scheme, sub, CpuPowerManager.EppSettingGuid, false)] = eppDc;
            _values[(scheme, sub, CpuPowerManager.BoostSettingGuid, true)] = boostAc;
            _values[(scheme, sub, CpuPowerManager.BoostSettingGuid, false)] = boostDc;
        }

        public uint GetActiveScheme(out Guid schemeGuid)
        {
            lock (_owner._gate)
            {
                schemeGuid = _activeScheme;
                return 0;
            }
        }

        public uint ReadAcValueIndex(Guid schemeGuid, Guid subGroupGuid, Guid powerSettingGuid, out uint valueIndex) =>
            ReadValue(schemeGuid, subGroupGuid, powerSettingGuid, isAc: true, out valueIndex);

        public uint ReadDcValueIndex(Guid schemeGuid, Guid subGroupGuid, Guid powerSettingGuid, out uint valueIndex) =>
            ReadValue(schemeGuid, subGroupGuid, powerSettingGuid, isAc: false, out valueIndex);

        private uint ReadValue(Guid schemeGuid, Guid subGroupGuid, Guid powerSettingGuid, bool isAc, out uint valueIndex)
        {
            lock (_owner._gate)
            {
                if (_values.TryGetValue((schemeGuid, subGroupGuid, powerSettingGuid, isAc), out valueIndex))
                    return 0;

                // Secondary hetero settings (PERFEPP1 / PERFBOOSTMODE1) are absent on AMD (non-fatal).
                if (_owner.Smu.IsAmdCpu &&
                    (powerSettingGuid == CpuPowerManager.Epp1SettingGuid ||
                     powerSettingGuid == CpuPowerManager.Boost1SettingGuid))
                {
                    valueIndex = 0;
                    return 1168u; // ERROR_NOT_FOUND
                }

                // Default processor min/max state = 5% / 100%
                valueIndex = 100;
                return 0;
            }
        }

        public uint WriteAcValueIndex(Guid schemeGuid, Guid subGroupGuid, Guid powerSettingGuid, uint valueIndex) =>
            WriteValue(schemeGuid, subGroupGuid, powerSettingGuid, isAc: true, valueIndex);

        public uint WriteDcValueIndex(Guid schemeGuid, Guid subGroupGuid, Guid powerSettingGuid, uint valueIndex) =>
            WriteValue(schemeGuid, subGroupGuid, powerSettingGuid, isAc: false, valueIndex);

        private uint WriteValue(Guid schemeGuid, Guid subGroupGuid, Guid powerSettingGuid, bool isAc, uint valueIndex)
        {
            lock (_owner._gate)
            {
                if (_owner.Smu.IsAmdCpu &&
                    (powerSettingGuid == CpuPowerManager.Epp1SettingGuid ||
                     powerSettingGuid == CpuPowerManager.Boost1SettingGuid))
                {
                    return 1168u;
                }

                _values[(schemeGuid, subGroupGuid, powerSettingGuid, isAc)] = valueIndex;
                _owner._commandLog.Add(
                    $"[SIM PowerPlan] Write{(isAc ? "AC" : "DC")}({powerSettingGuid:D}={valueIndex}) on {schemeGuid:D}");
                Interlocked.Increment(ref _owner._powerPlanWriteCount);
                return 0;
            }
        }

        public uint SetActiveScheme(Guid schemeGuid)
        {
            lock (_owner._gate)
            {
                _activeScheme = schemeGuid;
                _owner._commandLog.Add($"[SIM PowerPlan] SetActiveScheme({schemeGuid:D})");
                Interlocked.Increment(ref _owner._powerPlanWriteCount);
                return 0;
            }
        }

        public (int ExitCode, string StdOut, string StdErr) RunPowerCfg(string arguments)
        {
            lock (_owner._gate)
            {
                _owner._commandLog.Add($"[SIM PowerPlan] powercfg {arguments}");
                return (0, $"Power Scheme GUID: {_activeScheme:D}  (Simulated)\r\n", string.Empty);
            }
        }

        public IReadOnlyList<Guid> EnumerateSchemes()
        {
            return _owner.Profile.ModernStandbyPowerPlans
                ? [CpuPowerManager.BalancedSchemeGuid]
                : [
                    CpuPowerManager.PowerSaverSchemeGuid,
                    CpuPowerManager.BalancedSchemeGuid,
                    CpuPowerManager.HighPerformanceSchemeGuid
                  ];
        }

        public uint SetActiveOverlayScheme(Guid overlayGuid)
        {
            lock (_owner._gate)
            {
                _activeOverlay = overlayGuid;
                _owner._commandLog.Add($"[SIM PowerPlan] SetActiveOverlayScheme({overlayGuid:D})");
                Interlocked.Increment(ref _owner._powerPlanWriteCount);
                return 0;
            }
        }

        public uint GetActualOverlayScheme(out Guid overlayGuid)
        {
            lock (_owner._gate)
            {
                overlayGuid = _activeOverlay;
                return 0;
            }
        }

        public uint GetEffectiveOverlayScheme(out Guid overlayGuid)
        {
            lock (_owner._gate)
            {
                overlayGuid = _activeOverlay;
                return 0;
            }
        }

        public string? GetActiveAcOverlayGuidString()
        {
            lock (_owner._gate)
                return _activeOverlay == Guid.Empty ? null : _activeOverlay.ToString("D");
        }
    }

    // =========================================================================
    // 4. SimulatedSmuBackend (PawnIO / AMD Ryzen SMU / Intel MSR & MCHBAR)
    // =========================================================================

    internal sealed class SimulatedSmuBackend
    {
        private readonly SimulatedHardwareBackend _owner;
        private bool _driverRunning = true;
        private uint _mp1Arg0;
        private uint _mp1Rsp = AmdRyzenSmuManager.SmuStatusOk;
        private ulong _intelMsr610;
        private ulong _intelMchbar59A0;

        public bool IsAmdCpu { get; }
        public bool IsIntelCpu { get; }
        public bool IsPawnIoInstalled { get; set; } = true;
        public uint? RyzenPmTableVersion => IsAmdCpu ? 0x004C0008u : null;

        public int StapmWatts { get; private set; } = 45;
        public int SlowPptWatts { get; private set; } = 54;
        public int FastPptWatts { get; private set; } = 65;
        public int TempLimitC { get; private set; } = 95;
        public int AllCoreCoOffset { get; private set; }

        public SimulatedSmuBackend(SimulatedHardwareBackend owner)
        {
            _owner = owner;
            IsAmdCpu = string.Equals(owner.Profile.CpuVendor, "AMD", StringComparison.OrdinalIgnoreCase);
            IsIntelCpu = string.Equals(owner.Profile.CpuVendor, "Intel", StringComparison.OrdinalIgnoreCase);

            // Seed Intel PL1=45W / PL2=95W in 1/8 W units with enable bits 15 & 47
            _intelMchbar59A0 = EncodeIntelPowerLimit(45, 95);
            _intelMsr610 = _intelMchbar59A0;
        }

        private static ulong EncodeIntelPowerLimit(int pl1Watts, int pl2Watts) =>
            (((ulong)pl1Watts * 8) & 0x7FFFUL)
            | (1UL << 15)
            | ((((ulong)pl2Watts * 8) & 0x7FFFUL) << 32)
            | (1UL << 47);

        public void CloseChannels()
        {
            _owner.RecordCommand("[SIM SMU] CloseAllChannels()");
        }

        public void SetDriverRunning(bool running)
        {
            lock (_owner._gate)
            {
                _driverRunning = running;
                _owner._commandLog.Add($"[SIM SMU] PawnIO driver {(running ? "resumed" : "paused")}");
            }
        }

        public PawnIoDriverState GetPawnIoDriverState(bool isAntiCheatPaused)
        {
            lock (_owner._gate)
            {
                if (!IsPawnIoInstalled) return PawnIoDriverState.NotInstalled;
                if (isAntiCheatPaused)
                    return _driverRunning ? PawnIoDriverState.PausedHandlesOnly : PawnIoDriverState.PausedForAntiCheat;
                return _driverRunning ? PawnIoDriverState.Running : PawnIoDriverState.Stopped;
            }
        }

        public ulong? ReadMsr(uint register)
        {
            lock (_owner._gate)
            {
                if (!IsIntelCpu || !IsPawnIoInstalled || !_driverRunning) return null;
                if (register == CpuPowerLimits.PackagePowerLimit)
                    return _intelMsr610;
                return 0UL;
            }
        }

        public bool WriteMsr(uint register, ulong value)
        {
            lock (_owner._gate)
            {
                if (!IsIntelCpu || !IsPawnIoInstalled || !_driverRunning) return false;
                if (register == CpuPowerLimits.PackagePowerLimit)
                    _intelMsr610 = value;
                _owner._commandLog.Add($"[SIM SMU] WriteMsr(0x{register:X}, 0x{value:X16})");
                Interlocked.Increment(ref _owner._smuWriteCount);
                return true;
            }
        }

        public ulong? ReadMchbar(ulong offset)
        {
            lock (_owner._gate)
            {
                if (!IsIntelCpu || !IsPawnIoInstalled || !_driverRunning) return null;
                if (offset == CpuPowerLimits.FirmwarePowerLimit)
                    return _intelMchbar59A0;
                return 0UL;
            }
        }

        public ulong? ReadAmdMsr(uint register)
        {
            lock (_owner._gate)
            {
                if (!IsAmdCpu || !IsPawnIoInstalled || !_driverRunning) return null;
                // SVI3 HW_PSTATE_STATUS VID=140 -> ~1.085V
                return 140UL << 14;
            }
        }

        public uint? ReadAmdSmn(uint offset)
        {
            lock (_owner._gate)
            {
                if (!IsAmdCpu || !IsPawnIoInstalled || !_driverRunning) return null;
                // Encode CpuTempC in THM_TCON_CUR_TMP (bits 31:21 = temp * 8)
                uint encoded = (uint)Math.Clamp(_owner.CpuTempC * 8, 0, 0x7FF) << 21;
                return encoded;
            }
        }

        public int? GetRyzenCodeName() =>
            IsAmdCpu && IsPawnIoInstalled && _driverRunning ? 23 : null; // Phoenix/HawkPoint

        public uint? GetRyzenSmuVersion() =>
            IsAmdCpu && IsPawnIoInstalled && _driverRunning ? 0x004C4F00u : null;

        public uint? ReadRyzenSmuRegister(uint address)
        {
            lock (_owner._gate)
            {
                if (!IsAmdCpu || !IsPawnIoInstalled || !_driverRunning) return null;
                if (address == AmdRyzenSmuManager.Mp1AddrRspDefault ||
                    address == AmdRyzenSmuManager.Mp1AddrRspRenoirCezanne)
                {
                    return _mp1Rsp;
                }
                return _mp1Arg0;
            }
        }

        public bool WriteRyzenSmuRegister(uint address, uint value)
        {
            lock (_owner._gate)
            {
                if (!IsAmdCpu || !IsPawnIoInstalled || !_driverRunning) return false;

                if (address == AmdRyzenSmuManager.Mp1AddrRspDefault ||
                    address == AmdRyzenSmuManager.Mp1AddrRspRenoirCezanne)
                {
                    _mp1Rsp = value;
                    return true;
                }

                if (address == AmdRyzenSmuManager.Mp1AddrArg0)
                {
                    _mp1Arg0 = value;
                    return true;
                }

                if (address == AmdRyzenSmuManager.Mp1AddrMsg)
                {
                    HandleMp1CommandLocked(value, _mp1Arg0);
                    _mp1Rsp = AmdRyzenSmuManager.SmuStatusOk;
                    return true;
                }

                return true;
            }
        }

        private void HandleMp1CommandLocked(uint command, uint arg0)
        {
            switch (command)
            {
                case AmdRyzenSmuManager.Mp1CmdSetStapmLimit:
                    StapmWatts = (int)(arg0 / 1000u);
                    break;
                case AmdRyzenSmuManager.Mp1CmdSetSlowLimit:
                    SlowPptWatts = (int)(arg0 / 1000u);
                    break;
                case AmdRyzenSmuManager.Mp1CmdSetFastLimit:
                    FastPptWatts = (int)(arg0 / 1000u);
                    break;
                case AmdRyzenSmuManager.Mp1CmdSetTctlTemp:
                    TempLimitC = (int)arg0;
                    break;
                case AmdRyzenSmuManager.Mp1CmdSetAllCoreCoDefault:
                case AmdRyzenSmuManager.Mp1CmdSetAllCoreCoCezanne:
                    AllCoreCoOffset = unchecked((int)arg0);
                    break;
            }

            _owner._commandLog.Add($"[SIM SMU] MP1 cmd=0x{command:X2} arg0=0x{arg0:X}");
            Interlocked.Increment(ref _owner._smuWriteCount);
        }

        public ulong[]? SendRyzenRsmuCommand(
            uint cmd, ulong arg0, ulong arg1, ulong arg2, ulong arg3, ulong arg4, ulong arg5)
        {
            lock (_owner._gate)
            {
                if (!IsAmdCpu || !IsPawnIoInstalled || !_driverRunning) return null;
                if (cmd == AmdRyzenSmuManager.PsmuCmdSetStapmFallback)
                    StapmWatts = (int)(arg0 / 1000UL);
                _owner._commandLog.Add($"[SIM SMU] RSMU cmd=0x{cmd:X2} arg0=0x{arg0:X}");
                Interlocked.Increment(ref _owner._smuWriteCount);
                return [1UL, arg0, arg1, arg2, arg3, arg4];
            }
        }

        public float[]? ReadRyzenPmTable(int maxFloats)
        {
            lock (_owner._gate)
            {
                if (!IsAmdCpu || !IsPawnIoInstalled || !_driverRunning) return null;
                var count = Math.Max(16, maxFloats);
                var table = new float[count];
                table[0] = StapmWatts;
                table[1] = Math.Min(StapmWatts, 18.5f);
                table[2] = FastPptWatts;
                table[3] = Math.Min(FastPptWatts, 21.0f);
                table[4] = SlowPptWatts;
                table[5] = Math.Min(SlowPptWatts, 19.5f);
                if (table.Length > 10)
                    table[10] = TempLimitC;
                return table;
            }
        }
    }

    // =========================================================================
    // 5. SimulatedLightingHidBackend : ILightingHidSimulationBackend
    // =========================================================================

    internal sealed class SimulatedLightingHidBackend : ILightingHidSimulationBackend
    {
        private readonly SimulatedHardwareBackend _owner;

        public SimulatedLightingHidBackend(SimulatedHardwareBackend owner)
        {
            _owner = owner;
        }

        public AcerKeyboard.CachedDeviceInfo? ProbeDevice()
        {
            var p = _owner.Profile;
            if (p.KeyboardBacklightType != SimulatedKeyboardBacklightType.LightingHidRgb)
                return null;

            return new AcerKeyboard.CachedDeviceInfo(
                Path: $@"\\?\SIM_LIGHTINGHID#{p.Id}#0CF2_FF5A",
                VendorId: 0x0CF2,
                ProductId: 0x0001,
                ReportLength: 64,
                ZoneCount: Math.Clamp(p.LightingHidZones, 1, AcerKeyboard.MaxZoneCount),
                HasLidDevice: p.LightingHidHasLid);
        }

        public bool SendFeature(byte[] packet, string operation)
        {
            ArgumentNullException.ThrowIfNull(packet);
            lock (_owner._gate)
            {
                if (_owner.Profile.KeyboardBacklightType != SimulatedKeyboardBacklightType.LightingHidRgb)
                    return false;

                var len = Math.Min(_owner._lastLightingHidPacket.Length, packet.Length);
                Array.Copy(packet, _owner._lastLightingHidPacket, len);
                _owner._commandLog.Add($"[SIM EC] [LightingHID] {operation} ({packet.Length}B)");
                Interlocked.Increment(ref _owner._ecWriteCount);
                Interlocked.Increment(ref _owner._rgbWrites);
                return true;
            }
        }
    }
}
