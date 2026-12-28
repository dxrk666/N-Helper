using NHelper.Enums;

namespace NHelper.Managers;

/// <summary>
/// The undocumented Acer EC/WMI contract. Keeping the magic addresses and payloads in one
/// place makes it possible to add per-model support without hunting through call sites.
/// </summary>
internal static class AcerWmiProtocol
{
    public const string WmiNamespace = @"root\wmi";
    public const string GamingClass = "AcerGamingFunction";
    public const string BatteryClass = "BatteryControl";

    public const string GetGamingMiscSetting = "GetGamingMiscSetting";
    public const string SetGamingMiscSetting = "SetGamingMiscSetting";
    public const string GetGamingFanBehavior = "GetGamingFanBehavior";
    public const string SetGamingFanBehavior = "SetGamingFanBehavior";
    public const string SetGamingFanSpeed = "SetGamingFanSpeed";
    public const string GetGamingSysInfo = "GetGamingSysInfo";
    public const string SetBatteryHealthControl = "SetBatteryHealthControl";
    public const string GetBatteryHealthControlStatus = "GetBatteryHealthControlStatus";

    // GetGamingSysInfo addresses. 0x0901 is GPU2 Fan RPM in AcerAgentService; GPU1/GPU2 temps are 0x0A01/0x0B01.
    public const uint FanTopologyQuery = 0x00;
    public const uint SysInfoBatteryBoost = 0x02;
    public const uint CpuTemperature = 0x0101;
    public const uint CpuFanRpm = 0x0201;
    public const uint GpuFanRpm = 0x0601;
    public const uint Gpu2FanRpm = 0x0901;
    public const uint GpuTemperaturePrimary = 0x0A01;
    public const uint GpuTemperatureFallbackB = 0x0B01;

    public const ulong ByteMask = 0xFF;
    public const ulong WordMask = 0xFFFF;

    // GetGamingMiscSetting(0x0A) returns the supported-profiles bitmap.
    public const uint SupportedProfilesSetting = 0x0A;

    // GetGamingMiscSetting(0x09) is the GPU MUX mask (1 hybrid, 2 discrete, 4 automatic) and
    // (0x02) the stored mode (1/2/3). SetGamingMiscSetting(0x02 | mode << 8) stores it for the
    // next boot; status 0 or 8 both mean stored. Same contract as OpenSense and Nitro-Hub.
    public const uint GpuMuxSetting = 0x02;
    public const uint GpuMuxSupportSetting = 0x09;

    public static ulong GpuMuxPayload(byte mode) => GpuMuxSetting | ((ulong)mode << 8);

    // Get/SetGamingMiscSetting(0x06): POST Animation & Boot Sound.
    // Legacy (SMBIOS < 2.96): 0 = off, 1 = on.
    // 2-bit (SMBIOS >= 2.96): 0 = anim OFF + muted, 1 = anim ON + unmuted, 2 = anim ON + muted, 3 = anim OFF + unmuted.
    public const uint BootSoundSetting = 0x06;
    private static readonly ulong[] BootSound296EncodeTable = { 3UL, 0UL, 1UL, 2UL };

    /// <summary>
    /// Decodes <c>GetGamingMiscSetting(0x06)</c> into POST animation and boot sound mute flags.
    /// Requires status low byte <c>(output &amp; 0xFF) == 0</c> and <c>(output &gt;&gt; 8) &lt; 4</c>.
    /// </summary>
    public static bool TryDecodeBootSound(
        ulong output,
        bool supportsMute,
        out bool animationEnabled,
        out bool soundMuted)
    {
        if ((output & ByteMask) != 0)
        {
            animationEnabled = false;
            soundMuted = false;
            return false;
        }

        var val = output >> 8;
        if (val >= 4)
        {
            animationEnabled = false;
            soundMuted = false;
            return false;
        }

        if (!supportsMute)
        {
            animationEnabled = val == 1;
            soundMuted = !animationEnabled;
            return true;
        }

        animationEnabled = val is 1 or 2;
        soundMuted = val is 0 or 2;
        return true;
    }

    /// <summary>
    /// Encodes POST animation and boot sound mute flags into a <c>SetGamingMiscSetting(0x06)</c> payload.
    /// </summary>
    public static ulong BootSoundPayload(bool animationEnabled, bool soundMuted, bool supportsMute)
    {
        ulong val = supportsMute
            ? BootSound296EncodeTable[(animationEnabled ? 2 : 0) + (soundMuted ? 1 : 0)]
            : (animationEnabled ? 1UL : 0UL);
        return ((val & 3UL) << 8) | BootSoundSetting;
    }

    // CoolBoost, where APGeAction function 7 is it (marker 1): sub-function 2 reads the state from
    // byte 1, and a set carries it in byte 2.
    public const uint CoolBoostRead = 0x0207;

    public static ulong CoolBoostWrite(bool on) => 0x07UL | ((on ? 1UL : 0UL) << 16);
    public const int TurboProfileBit = 5;

    // SetGamingFanBehavior legacy payloads (used when fan topology is unavailable or rejected).
    public const ulong FanBehaviorAuto = 0x41000F;
    public const ulong FanBehaviorMax = 0x82000F;
    public const ulong FanBehaviorCustom = 0xC3000F;

    // Fan selector bitmasks for SetGamingFanBehavior / GetGamingFanBehavior:
    //   bit 0 (0x01) = CPU  (Set shift 16, Get shift 8)
    //   bit 1 (0x02) = SYS1 (Set shift 18, Get shift 10)
    //   bit 2 (0x04) = SYS2 (Set shift 20, Get shift 12)
    //   bit 3 (0x08) = GPU1 (Set shift 22, Get shift 14)
    //   bit 4 (0x10) = GPU2 (Set shift 24, Get shift 16)
    public const uint FanMaskCpu = 0x01;
    public const uint FanMaskSys1 = 0x02;
    public const uint FanMaskSys2 = 0x04;
    public const uint FanMaskGpu1 = 0x08;
    public const uint FanMaskGpu2 = 0x10;
    public const uint FanMaskControllable = FanMaskCpu | FanMaskGpu1 | FanMaskGpu2;
    public const uint FanMaskAllKnown = FanMaskCpu | FanMaskSys1 | FanMaskSys2 | FanMaskGpu1 | FanMaskGpu2;

    // GetGamingFanBehavior query bitmasks (never pass 0u).
    public const uint FanBehaviorQueryAll = 0x0F;
    public const uint FanBehaviorQueryCpuGpu = FanMaskCpu | FanMaskGpu1; // 0x09
    public const uint FanBehaviorQueryCpu = 0x01;
    public const uint FanBehaviorQueryGpuA = 0x02;
    public const uint FanBehaviorQueryGpuB = 0x04;
    public const uint FanBehaviorQueryGpu1 = 0x08;
    public const uint FanBehaviorQueryGpu2 = 0x10;

    // SetGamingFanSpeed device masks.
    public const ulong CpuFanDevice = 1;
    public const ulong GpuFanDeviceA = 2;
    public const ulong GpuFanDeviceB = 4;
    public const ulong GpuFanDevice2 = 5;

    // GetGamingSysInfo(0) topology bitmap flags (bits 24..39 of gmOutput).
    private const uint FanTopologyBitCpu = 0x02;
    private const uint FanTopologyBitSys1 = 0x08;
    private const uint FanTopologyBitGpu1 = 0x20;
    private const uint FanTopologyBitSys2 = 0x80;
    private const uint FanTopologyBitGpu2 = 0x100;

    /// <summary>
    /// Parses the fan topology bitmap returned by <c>GetGamingSysInfo(0)</c>.
    /// Returns <see langword="false"/> when the call failed, status byte is non-zero,
    /// or no known CPU/GPU/SYS fan bits are advertised.
    /// </summary>
    public static bool TryParseFanTopology(ulong? raw, out AcerFanTopology topology)
    {
        topology = default;
        if (raw is not { } value)
            return false;
        if ((value & ByteMask) != 0)
            return false;

        var bitmap = (uint)((value >> 24) & WordMask);
        var parsed = new AcerFanTopology(
            HasCpu: (bitmap & FanTopologyBitCpu) != 0,
            HasGpu1: (bitmap & FanTopologyBitGpu1) != 0,
            HasGpu2: (bitmap & FanTopologyBitGpu2) != 0,
            HasSys1: (bitmap & FanTopologyBitSys1) != 0,
            HasSys2: (bitmap & FanTopologyBitSys2) != 0);

        if (!parsed.HasAnyFan)
            return false;

        topology = parsed;
        return true;
    }

    /// <summary>
    /// Builds a <c>SetGamingFanBehavior</c> payload setting <paramref name="mode"/>
    /// for every controllable fan bit (<c>CPU | GPU1 | GPU2</c>) present in <paramref name="fanMask"/>
    /// (excluding <c>SYS1</c>/<c>SYS2</c>, matching official AcerAgentService behavior).
    /// </summary>
    public static ulong BuildFanBehaviorPayload(FanBehaviorMode mode, uint fanMask)
    {
        var mask = fanMask & FanMaskControllable;
        var modeBits = (ulong)mode & 0x03UL;
        ulong payload = mask;

        if ((mask & FanMaskCpu) != 0) payload |= modeBits << 16;
        if ((mask & FanMaskGpu1) != 0) payload |= modeBits << 22;
        if ((mask & FanMaskGpu2) != 0) payload |= modeBits << 24;

        return payload;
    }

    public const ulong PowerModeOpcode = 0x0B;

    // BatteryControl payload.
    public const byte BatteryNumber = 1;
    public const byte BatteryFunctionMask = 1;

    /// <summary>The second function of the same call: the calibration mode the controller runs itself.</summary>
    public const byte BatteryCalibrationMask = 2;

    // SetGamingProfile: the gaming profile settings (Windows key lock, LCD overdrive).
    public const string SetGamingProfile = "SetGamingProfile";
    public const string GetGamingProfile = "GetGamingProfile";
    public const uint ProfileQuery = 0;
    internal const int WinLockProfileByteShift = 24;

    /// <summary>
    /// Decodes hardware Windows-key lock state from <c>GetGamingProfile(0)</c> byte 3.
    /// Inverted polarity verified on Nitro V 16 ANV16-41: byte 3 == 1 means WinLock OFF (unlocked),
    /// byte 3 == 0 means WinLock ON (locked); non-zero status low byte or byte 3 &gt;= 2 returns false.
    /// </summary>
    internal static bool TryDecodeHardwareWinLock(ulong raw, out bool winLocked)
    {
        winLocked = false;
        if ((raw & ByteMask) != 0)
            return false;

        var b3 = (byte)((raw >> WinLockProfileByteShift) & ByteMask);
        if (b3 == 1)
        {
            winLocked = false;
            return true;
        }

        if (b3 == 0)
        {
            winLocked = true;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Builds a <c>SetGamingProfile</c> payload for hardware Windows-key lock (selector bit 1 = <c>0x02</c>,
    /// inverted polarity in byte 3: <c>0</c> = locked / ON, <c>1</c> = unlocked / OFF).
    /// </summary>
    internal static ulong WinLockPayload(bool locked) =>
        0x02UL | ((locked ? 0UL : 1UL) << WinLockProfileByteShift);

    public static ulong LcdOverdrivePayload(bool on) => 0x10UL | ((on ? 1UL : 0UL) << 48);

    /// <summary>1 = on (with zero status byte); anything else = off.</summary>
    public static bool LcdOverdriveOn(ulong output) =>
        (output & ByteMask) == 0 && ((output >> 48) & ByteMask) == 1;

    /// <summary>
    /// Overdrive depends on the panel, not the model: with a zero status byte, the firmware answers
    /// 0 or 1 for panels that have it and 0xFF for the others.
    /// </summary>
    public static bool LcdOverdriveSupported(ulong output) =>
        (output & ByteMask) == 0 && ((output >> 48) & ByteMask) is 0 or 1;

    // Keyboard lighting on the models whose embedded controller owns the LEDs and exposes them
    // through WMI alone - the AN515/AN517 family, with no ENEK HID interface (§23.196). The record
    // is the 16-byte NitroSense layout; a zone colour is a u64 with the zone's bit below R, G, B.
    public const string GetGamingKBBacklight = "GetGamingKBBacklight";
    public const string SetGamingKBBacklight = "SetGamingKBBacklight";
    public const string GetGamingRgbKb = "GetGamingRgbKb";
    public const string SetGamingRgbKb = "SetGamingRgbKb";
    public const string SetGamingLED = "SetGamingLED";

    /// <summary>Zones the WMI interface holds; the SMBIOS keyboard type names the same four.</summary>
    public const int KeyboardZones = 4;

    /// <summary><c>SetGamingRgbKb</c>: zone 1-4 in bits 0-3, then R, G and B in bytes 1-3.</summary>
    public static ulong KeyboardZoneColor(int zone, byte r, byte g, byte b) =>
        (1UL << (zone - 1)) | ((ulong)r << 8) | ((ulong)g << 16) | ((ulong)b << 24);

    /// <summary><c>GetGamingRgbKb</c> takes the zone's bit, as the setter does.</summary>
    public static uint KeyboardZoneQuery(int zone) => 1u << (zone - 1);

    /// <summary>
    /// <c>SetGamingLED</c>: the keyboard's group (<c>0x08</c>) with every zone lit. Bits 40-43 are
    /// the four zone switches - the answer for all four is <c>0xF0000000000</c>.
    /// </summary>
    public const ulong KeyboardAllZonesOn = 0x08 | (0x0FUL << 40);

    /// <summary>The colour in a <c>GetGamingRgbKb</c> answer: R, G and B in bytes 1-3.</summary>
    public static (byte R, byte G, byte B) KeyboardZoneAnswer(ulong output) =>
        ((byte)(output >> 8), (byte)(output >> 16), (byte)(output >> 24));

    // APGeAction: power-off USB charging (function 4) and AC adapter status (function 0x0A).
    public const string ActionClass = "APGeAction";
    public const uint UsbChargingQuery = 0x04;
    public const uint ActionFunctionAcStatus = 0x0A;
    public const byte UsbChargingOn = 0x0F;
    public const byte UsbChargingOff = 0x1F;

    /// <summary>
    /// Decodes <c>APGeAction.GetFunction(0x0A)</c> AC adapter status.
    /// Requires status low byte <c>(raw &amp; 0xFF) == 0</c>. When <paramref name="twoAcSupport"/> is
    /// true, bit 9 (primary full-wattage AC) determines sufficiency; otherwise bit 8 (any AC).
    /// </summary>
    public static bool TryDecodeApGeAcStatus(
        ulong raw,
        bool twoAcSupport,
        out bool acSufficient,
        out byte statusByte)
    {
        if ((raw & ByteMask) != 0)
        {
            acSufficient = false;
            statusByte = 0;
            return false;
        }

        statusByte = (byte)((raw >> 8) & ByteMask);
        acSufficient = twoAcSupport
            ? ((raw >> 9) & 1UL) != 0
            : ((raw >> 8) & 1UL) != 0;
        return true;
    }

    /// <summary>
    /// Decodes <c>AcerGamingFunction.GetGamingSysInfo(0x02)</c> Battery Boost readiness.
    /// Requires status low byte <c>(raw &amp; 0xFF) == 0</c>; byte 5 == 1 means ready.
    /// </summary>
    public static bool TryDecodeBatteryBoost(ulong raw, out bool boostReady)
    {
        if ((raw & ByteMask) != 0)
        {
            boostReady = false;
            return false;
        }

        boostReady = ((raw >> 40) & ByteMask) == 1;
        return true;
    }

    /// <summary>The battery levels the firmware offers for stopping USB charging.</summary>
    public static readonly int[] UsbChargingFloors = { 10, 20, 30 };

    public static ulong UsbChargingPayload(bool on, int floor) =>
        UsbChargingQuery |
        ((ulong)(on ? UsbChargingOn : UsbChargingOff) << 8) |
        ((ulong)floor << 16);

    /// <summary><c>APGeAction.GetFunction</c> query for a hotkey-backed device state (e.g. touchpad 0x83 -> 0x00028301).</summary>
    public static uint DeviceStateQuery(byte function) => ((uint)function << 8) | 0x20001u;

    /// <summary>Decodes bit 17 of a <c>DeviceStateQuery</c> <c>APGeAction.GetFunction</c> response.</summary>
    public static bool DeviceStateEnabled(ulong output) => (output & 0x20000UL) != 0;

    public static ulong PowerModePayload(PowerProfile profile) => ((ulong)profile << 8) | PowerModeOpcode;

    public static ulong FanSpeedPayload(ulong deviceMask, int percent) => deviceMask | ((ulong)percent << 8);
}

internal enum FanBehaviorMode : ulong
{
    Auto = 1,
    Max = 2,
    Custom = 3
}

internal readonly record struct AcerFanTopology(
    bool HasCpu,
    bool HasGpu1,
    bool HasGpu2,
    bool HasSys1,
    bool HasSys2)
{
    /// <summary>
    /// Controllable fan behavior mask (<c>CPU | GPU1 | GPU2</c>). <c>SYS1</c>/<c>SYS2</c> remain
    /// informational topology flags and are excluded from WMI fan behavior calls.
    /// </summary>
    public uint ControlMask =>
        (HasCpu ? AcerWmiProtocol.FanMaskCpu : 0u) |
        (HasGpu1 ? AcerWmiProtocol.FanMaskGpu1 : 0u) |
        (HasGpu2 ? AcerWmiProtocol.FanMaskGpu2 : 0u);

    public uint BehaviorMask => ControlMask;

    public uint CpuGpuMask => ControlMask;

    public bool HasAnyFan => HasCpu || HasGpu1 || HasGpu2 || HasSys1 || HasSys2;

    public bool HasControllableFan => ControlMask != 0;
}
