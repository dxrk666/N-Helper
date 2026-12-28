using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using NHelper.Enums;
using NHelper.Managers;
using NHelper.Managers.Acer;
using Xunit;

namespace NHelper.Tests;

[Collection("AppEventsStatic")]
public class AcerCapabilitiesTests
{
    private static readonly string[] FullMiscGamingMethods =
    {
        AcerWmiProtocol.GetGamingMiscSetting,
        AcerWmiProtocol.SetGamingMiscSetting,
        AcerWmiProtocol.SetGamingRgbKb,
        AcerWmiProtocol.SetGamingKBBacklight
    };

    // -------------------------------------------------------------------------
    // Test #2: Legacy BIOS (AN515-57: 0x0A error/0, 0x0B error OR dummy 0x0000
    // with GamingVersion < 2.86 & OperatingModesListed == false, CoolBoost)
    // -> PowerModeChannel.WindowsPowerPlan, CanSetPowerMode == true, [Q, B, P]
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(null, null)]             // 0x0A missing, 0x0B missing
    [InlineData(1UL, 1UL)]               // 0x0A error status 1, 0x0B error status 1
    [InlineData(0UL, 0x0000UL)]          // 0x0A empty mask 0, 0x0B dummy 0x0000 on < 2.86 & !OperatingModesListed
    [InlineData(0x01UL, 0x0100UL)]       // 0x0A error, 0x0B returns Balanced(1) on 2.83 without OperatingModesListed
    public async Task LegacyBios_AN515_57_SelectsWindowsPowerPlan_EvenWithDummy0x0B(
        ulong? misc0ARaw,
        ulong? misc0BRaw)
    {
        var transport = new FakeCapabilitiesTransport
        {
            ActionClassPresent = true
        };
        transport.ClassMethods[AcerWmiProtocol.GamingClass] = FullMiscGamingMethods;
        if (misc0ARaw.HasValue)
            transport.GamingMethodReads[(AcerWmiProtocol.GetGamingMiscSetting, AcerWmiProtocol.SupportedProfilesSetting)] = misc0ARaw.Value;
        if (misc0BRaw.HasValue)
            transport.GamingMethodReads[(AcerWmiProtocol.GetGamingMiscSetting, (uint)AcerWmiProtocol.PowerModeOpcode)] = misc0BRaw.Value;
        transport.ActionReadValues[0x0007u] = 1UL << 16; // CoolBoost

        // AN515-57 BIOS 2021: GamingVersion = 2.83 (0x02, 0x53), OperatingModesListed = false
        var smbios = new AcerSmbios(
            GamingMajor: 2,
            GamingMinor: 0x53,
            GamingRecords: new[]
            {
                new AcerSmbiosRecord((byte)AcerGamingRecord.KeyboardColor, 2),
                new AcerSmbiosRecord((byte)AcerGamingRecord.KeyboardType, 4)
            },
            HotkeyFunctions: Array.Empty<AcerHotkeyRecord>(),
            LegacyRgbKeyboard: true);

        var surface = AcerCapabilitiesProvider.ProbeWmi(transport, smbios);
        var caps = new AcerCapabilities(
            Manufacturer: "Acer",
            Model: "Nitro AN515-57",
            BiosVersion: "V1.20",
            Smbios: smbios,
            Wmi: surface,
            EcHid: null,
            Profile: AcerModelProfile.Unknown);

        Assert.Empty(surface.SupportedProfiles);
        Assert.Equal(AcerActionFunction.CoolBoost, surface.ActionFunction);
        Assert.Equal(PowerModeChannel.WindowsPowerPlan, caps.PowerModeChannel);
        Assert.True(caps.CanSetPowerMode);
        Assert.False(caps.SupportsTurbo);
        Assert.False(caps.SupportsEco);
        Assert.False(caps.IsPowerLimitedOnAc);
        Assert.Equal(
            new[] { PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Performance },
            caps.AllowedModes(isOnline: true));
        Assert.Equal(
            new[] { PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Performance },
            caps.AllowedModes(isOnline: false));

        // Verify AcerPowerModeService routes WindowsPowerPlan without touching WMI 0x0B or EC HID
        var appliedPlans = new List<PowerProfile>();
        var service = new AcerPowerModeService(
            transport,
            getCapabilities: () => caps,
            settleSleep: _ => { },
            setPowerModeViaWindowsPlan: p => { appliedPlans.Add(p); return true; },
            getPowerModeViaWindowsPlan: () => PowerProfile.Performance);

        Assert.True(service.CoolBoostSupported);
        Assert.True(await service.SetPowerModeAsync(PowerProfile.Performance));
        Assert.Equal(new[] { PowerProfile.Performance }, appliedPlans);
        Assert.Empty(transport.RawGamingInvocations);
        Assert.Equal(PowerProfile.Performance, service.GetWindowsPowerPlanMode());
    }

    // -------------------------------------------------------------------------
    // Stage 2 Item 3: Legacy Nitro AN515-45 (BIOS V1.08, gaming interface 2.80 /
    // 0x02 0x50, OperatingModesListed == false, CoolBoost, 0x0A unsupported/0)
    // -> PowerModeChannel.WindowsPowerPlan with [Q, B, P] on AC & DC + CoolBoost
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(1UL, 1UL)]          // 0x0A status error + 0x0B status error
    [InlineData(0UL, 0UL)]          // 0x0A bitmap 0 + 0x0B dummy 0UL
    [InlineData(1UL, 0UL)]          // 0x0A status error + 0x0B dummy 0UL
    [InlineData(null, null)]        // 0x0A/0x0B unreadable
    public async Task LegacyBios_AN515_45_BiosV108_SelectsWindowsPowerPlan_WithQuietBalancedPerformanceAndCoolBoost(
        ulong? misc0ARaw,
        ulong? misc0BRaw)
    {
        var transport = new FakeCapabilitiesTransport
        {
            ActionClassPresent = true
        };
        transport.ClassMethods[AcerWmiProtocol.GamingClass] = FullMiscGamingMethods;
        if (misc0ARaw.HasValue)
            transport.GamingMethodReads[(AcerWmiProtocol.GetGamingMiscSetting, AcerWmiProtocol.SupportedProfilesSetting)] = misc0ARaw.Value;
        if (misc0BRaw.HasValue)
            transport.GamingMethodReads[(AcerWmiProtocol.GetGamingMiscSetting, (uint)AcerWmiProtocol.PowerModeOpcode)] = misc0BRaw.Value;
        transport.ActionReadValues[0x0007u] = 1UL << 16; // APGeAction function 7 = CoolBoost

        // Real Nitro AN515-45 (BIOS V1.08): gaming interface 2.80 (2, 0x50), OperatingModesListed == false
        var smbios = new AcerSmbios(
            GamingMajor: 2,
            GamingMinor: 0x50,
            GamingRecords: new[]
            {
                new AcerSmbiosRecord((byte)AcerGamingRecord.KeyboardColor, 2),
                new AcerSmbiosRecord((byte)AcerGamingRecord.KeyboardType, 4)
            },
            HotkeyFunctions: Array.Empty<AcerHotkeyRecord>(),
            LegacyRgbKeyboard: true);

        Assert.Equal(2.80, smbios.GamingVersion);
        Assert.False(smbios.OperatingModesListed);
        Assert.True(smbios.IsLegacyGamingVersion);

        var surface = AcerCapabilitiesProvider.ProbeWmi(transport, smbios);
        var caps = new AcerCapabilities(
            Manufacturer: "Acer",
            Model: "Nitro AN515-45",
            BiosVersion: "V1.08",
            Smbios: smbios,
            Wmi: surface,
            EcHid: null,
            Profile: AcerModelProfile.Unknown);

        Assert.False(surface.ProbeInconclusive);
        Assert.Empty(surface.SupportedProfiles);
        Assert.Equal(AcerActionFunction.CoolBoost, surface.ActionFunction);
        Assert.Equal(PowerModeChannel.WindowsPowerPlan, caps.PowerModeChannel);
        Assert.True(caps.CanSetPowerMode);
        Assert.False(caps.IsPowerLimitedOnAc);
        Assert.False(caps.SupportsTurbo);
        Assert.False(caps.SupportsEco);

        var expectedModes = new[] { PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Performance };
        Assert.Equal(expectedModes, caps.AllowedModes(isOnline: true));
        Assert.Equal(expectedModes, caps.AllowedModes(isOnline: false));

        var appliedPlans = new List<PowerProfile>();
        PowerProfile currentPlan = PowerProfile.Balanced;
        var service = new AcerPowerModeService(
            transport,
            getCapabilities: () => caps,
            settleSleep: _ => { },
            setPowerModeViaWindowsPlan: p =>
            {
                appliedPlans.Add(p);
                currentPlan = p;
                return true;
            },
            getPowerModeViaWindowsPlan: () => currentPlan);

        Assert.True(service.CoolBoostSupported);
        Assert.Equal(expectedModes, service.AllowedProfileChoices(isOnline: true));
        Assert.Equal(expectedModes, service.AllowedProfileChoices(isOnline: false));
        Assert.Equal(PowerProfile.Performance, service.ClampModeForSource(PowerProfile.Performance, isOnline: true));
        Assert.Equal(PowerProfile.Performance, service.ClampModeForSource(PowerProfile.Performance, isOnline: false));

        // Switch through all 3 modes cleanly via Windows Power Plan with ZERO WMI 0x0B writes.
        Assert.True(await service.SetPowerModeAsync(PowerProfile.Quiet));
        Assert.Equal(PowerProfile.Quiet, service.GetWindowsPowerPlanMode());
        Assert.True(await service.SetPowerModeAsync(PowerProfile.Balanced));
        Assert.Equal(PowerProfile.Balanced, service.GetWindowsPowerPlanMode());
        Assert.True(await service.SetPowerModeAsync(PowerProfile.Performance));
        Assert.Equal(PowerProfile.Performance, service.GetWindowsPowerPlanMode());

        Assert.Equal(expectedModes, appliedPlans);
        Assert.Empty(transport.RawGamingInvocations);
    }

    [Fact]
    public async Task LegacyBios_AN515_45_WindowsPowerPlan_SwitchesCleanlyWhenManageCpuPowerIsZero()
    {
        using var settingsScope = SettingsManager.UseInMemoryStoreForTest();
        SettingsManager.Save("ManageCpuPower", 0);

        var powerBackend = new FakeClassicWindowsPowerBackend();
        using var cpuScope = CpuPowerManager.UseBackendForTests(
            powerBackend,
            new CpuPowerManager.InMemoryPowerBackupStore());

        var transport = new FakeCapabilitiesTransport { ActionClassPresent = true };
        transport.ClassMethods[AcerWmiProtocol.GamingClass] = FullMiscGamingMethods;
        transport.GamingMethodReads[(AcerWmiProtocol.GetGamingMiscSetting, AcerWmiProtocol.SupportedProfilesSetting)] = 1UL;
        transport.ActionReadValues[0x0007u] = 1UL << 16; // CoolBoost

        var smbios = new AcerSmbios(2, 0x50, Array.Empty<AcerSmbiosRecord>(), Array.Empty<AcerHotkeyRecord>());
        var surface = AcerCapabilitiesProvider.ProbeWmi(transport, smbios);
        var caps = new AcerCapabilities("Acer", "Nitro AN515-45", "V1.08", smbios, surface, null, AcerModelProfile.Unknown);

        // Use real CpuPowerManager.SetWindowsPowerPlan / GetActiveWindowsPowerPlanProfile wired through AcerPowerModeService.
        var service = new AcerPowerModeService(transport, getCapabilities: () => caps, settleSleep: _ => { });

        Assert.Equal(PowerModeChannel.WindowsPowerPlan, caps.PowerModeChannel);
        Assert.True(await service.SetPowerModeAsync(PowerProfile.Quiet));
        Assert.Equal(CpuPowerManager.PowerSaverSchemeGuid, powerBackend.ActiveScheme);
        Assert.Equal(PowerProfile.Quiet, service.GetWindowsPowerPlanMode());

        // ApplyProfileLimitsAsync with ManageCpuPower == 0 must no-op without interfering with active scheme!
        await CpuPowerManager.ApplyProfileLimitsAsync(PowerProfile.Quiet, isOnline: true);
        Assert.Equal(CpuPowerManager.PowerSaverSchemeGuid, powerBackend.ActiveScheme);

        Assert.True(await service.SetPowerModeAsync(PowerProfile.Performance));
        Assert.Equal(CpuPowerManager.HighPerformanceSchemeGuid, powerBackend.ActiveScheme);
        Assert.Equal(PowerProfile.Performance, service.GetWindowsPowerPlanMode());
        await CpuPowerManager.ApplyProfileLimitsAsync(PowerProfile.Performance, isOnline: true);
        Assert.Equal(CpuPowerManager.HighPerformanceSchemeGuid, powerBackend.ActiveScheme);

        Assert.True(await service.SetPowerModeAsync(PowerProfile.Balanced));
        Assert.Equal(CpuPowerManager.BalancedSchemeGuid, powerBackend.ActiveScheme);
        Assert.Equal(PowerProfile.Balanced, service.GetWindowsPowerPlanMode());
        await CpuPowerManager.ApplyProfileLimitsAsync(PowerProfile.Balanced, isOnline: false);
        Assert.Equal(CpuPowerManager.BalancedSchemeGuid, powerBackend.ActiveScheme);

        Assert.Empty(transport.RawGamingInvocations);
    }

    private sealed class FakeClassicWindowsPowerBackend : CpuPowerManager.IPowerSchemeBackend
    {
        public Guid ActiveScheme { get; private set; } = CpuPowerManager.BalancedSchemeGuid;

        public IReadOnlyList<Guid> EnumerateSchemes() =>
            new[]
            {
                CpuPowerManager.PowerSaverSchemeGuid,
                CpuPowerManager.BalancedSchemeGuid,
                CpuPowerManager.HighPerformanceSchemeGuid
            };

        public uint GetActiveScheme(out Guid schemeGuid)
        {
            schemeGuid = ActiveScheme;
            return 0;
        }

        public uint SetActiveScheme(Guid schemeGuid)
        {
            ActiveScheme = schemeGuid;
            return 0;
        }

        public uint ReadAcValueIndex(Guid schemeGuid, Guid subGroupGuid, Guid powerSettingGuid, out uint valueIndex) { valueIndex = 50; return 0; }
        public uint ReadDcValueIndex(Guid schemeGuid, Guid subGroupGuid, Guid powerSettingGuid, out uint valueIndex) { valueIndex = 50; return 0; }
        public uint WriteAcValueIndex(Guid schemeGuid, Guid subGroupGuid, Guid powerSettingGuid, uint valueIndex) => 0;
        public uint WriteDcValueIndex(Guid schemeGuid, Guid subGroupGuid, Guid powerSettingGuid, uint valueIndex) => 0;
        public (int ExitCode, string StdOut, string StdErr) RunPowerCfg(string arguments) => (1, string.Empty, string.Empty);
    }

    // -------------------------------------------------------------------------
    // Test #3: 2022 Nitro 5 (AN515-58: 0x0A returns 0, (GamingVersion >= 2.86
    // || OperatingModesListed == true) AND valid GetGamingMiscSetting(0x0B))
    // -> stays PowerModeChannel.Wmi; invalid 0x0B or legacy < 2.86 goes to WindowsPowerPlan
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData((byte)0x56, false)] // GamingVersion 2.86 + valid 0x0B -> Wmi
    [InlineData((byte)0x5B, false)] // GamingVersion 2.91 + valid 0x0B -> Wmi
    [InlineData((byte)0x53, true)]  // OperatingModesListed == true + valid 0x0B -> Wmi
    public void Nitro2022_AN515_58_WithValid0x0BAndSmbiosGate_StaysWmi(byte smbiosMinor, bool operatingModesListed)
    {
        var transport = new FakeCapabilitiesTransport
        {
            ActionClassPresent = true
        };
        transport.ClassMethods[AcerWmiProtocol.GamingClass] = FullMiscGamingMethods;
        transport.GamingMethodReads[(AcerWmiProtocol.GetGamingMiscSetting, AcerWmiProtocol.SupportedProfilesSetting)] = 0UL;
        // Status byte 0 == 0, byte 1 == 1 (Balanced)
        transport.GamingMethodReads[(AcerWmiProtocol.GetGamingMiscSetting, (uint)AcerWmiProtocol.PowerModeOpcode)] = 0x0100UL;
        transport.ActionReadValues[0x0007u] = 1UL << 16; // CoolBoost

        var records = new List<AcerSmbiosRecord>();
        if (operatingModesListed)
            records.Add(new AcerSmbiosRecord((byte)AcerGamingRecord.OperatingModes, 1));

        var smbios = new AcerSmbios(2, smbiosMinor, records, Array.Empty<AcerHotkeyRecord>());

        var surface = AcerCapabilitiesProvider.ProbeWmi(transport, smbios);
        var caps = new AcerCapabilities(
            Manufacturer: "Acer",
            Model: "Nitro AN515-58",
            BiosVersion: "V2.10",
            Smbios: smbios,
            Wmi: surface,
            EcHid: null,
            Profile: AcerModelProfile.Unknown);

        Assert.Equal(PowerModeChannel.Wmi, caps.PowerModeChannel);
        Assert.True(caps.CanSetPowerMode);
        Assert.Equal(
            new[] { PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Performance },
            surface.SupportedProfiles);
        Assert.Equal(
            new[] { PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Performance },
            caps.AllowedModes(isOnline: true));
    }

    [Theory]
    [InlineData(0x0101UL)] // non-zero status byte 0
    [InlineData(0x0200UL)] // status 0, invalid mode byte 0x02 (not in 0/1/4/5/6)
    [InlineData(0xFF00UL)] // status 0, invalid mode byte 0xFF
    public void Nitro2022_WithInvalid0x0B_FallsThroughToWindowsPowerPlan(ulong bad0BRaw)
    {
        var transport = new FakeCapabilitiesTransport
        {
            ActionClassPresent = true
        };
        transport.ClassMethods[AcerWmiProtocol.GamingClass] = FullMiscGamingMethods;
        transport.GamingMethodReads[(AcerWmiProtocol.GetGamingMiscSetting, AcerWmiProtocol.SupportedProfilesSetting)] = 0UL;
        transport.GamingMethodReads[(AcerWmiProtocol.GetGamingMiscSetting, (uint)AcerWmiProtocol.PowerModeOpcode)] = bad0BRaw;

        var smbios = new AcerSmbios(
            2, 0x56,
            new[] { new AcerSmbiosRecord((byte)AcerGamingRecord.OperatingModes, 1) },
            Array.Empty<AcerHotkeyRecord>());

        var surface = AcerCapabilitiesProvider.ProbeWmi(transport, smbios);
        var caps = new AcerCapabilities("Acer", "Nitro AN515-58", "V2.10", smbios, surface, null, AcerModelProfile.Unknown);

        Assert.Empty(surface.SupportedProfiles);
        Assert.Equal(PowerModeChannel.WindowsPowerPlan, caps.PowerModeChannel);
    }

    // -------------------------------------------------------------------------
    // Test #4: 2023+ Nitro V (ANV16-41: 0x0A returns status 0 + profile mask)
    // -> stays PowerModeChannel.Wmi (zero regression)
    // -------------------------------------------------------------------------

    [Fact]
    public void Nitro2023Plus_ANV16_41_WithValid0x0AMask_StaysWmi()
    {
        var transport = new FakeCapabilitiesTransport
        {
            ActionClassPresent = true
        };
        transport.ClassMethods[AcerWmiProtocol.GamingClass] = FullMiscGamingMethods;
        // Quiet (bit 0) | Balanced (bit 1) | Performance (bit 4) | Turbo (bit 5) | Eco (bit 6) = 0x73
        transport.GamingMethodReads[(AcerWmiProtocol.GetGamingMiscSetting, AcerWmiProtocol.SupportedProfilesSetting)] = 0x73UL << 8;
        transport.ActionReadValues[0x0007u] = 1UL << 16; // CoolBoost

        var smbios = new AcerSmbios(
            2, 0x60, // 2.96
            new[]
            {
                new AcerSmbiosRecord((byte)AcerGamingRecord.KeyboardColor, 1),
                new AcerSmbiosRecord((byte)AcerGamingRecord.OperatingModes, 1)
            },
            Array.Empty<AcerHotkeyRecord>());

        var surface = AcerCapabilitiesProvider.ProbeWmi(transport, smbios);
        var caps = new AcerCapabilities(
            Manufacturer: "Acer",
            Model: "Nitro ANV16-41",
            BiosVersion: "V1.10",
            Smbios: smbios,
            Wmi: surface,
            EcHid: null,
            Profile: AcerModelProfile.Unknown);

        Assert.Equal(PowerModeChannel.Wmi, caps.PowerModeChannel);
        Assert.True(caps.CanSetPowerMode);
        Assert.True(caps.SupportsTurbo);
        Assert.True(caps.SupportsEco);
        Assert.Equal(
            new[] { PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Performance, PowerProfile.Turbo },
            caps.AllowedModes(isOnline: true));
        Assert.Equal(
            new[] { PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Eco },
            caps.AllowedModes(isOnline: false));
    }

    [Fact]
    public void Priority4_ActionFunction7_StillTakesPrecedenceOverWindowsPowerPlan()
    {
        var transport = new FakeCapabilitiesTransport
        {
            ActionClassPresent = true
        };
        transport.ClassMethods[AcerWmiProtocol.GamingClass] = FullMiscGamingMethods;
        transport.GamingMethodReads[(AcerWmiProtocol.GetGamingMiscSetting, AcerWmiProtocol.SupportedProfilesSetting)] = 1UL;
        transport.ActionReadValues[0x0007u] = 0x06UL << 16; // OperatingMode

        var surface = AcerCapabilitiesProvider.ProbeWmi(transport, AcerSmbios.Empty);
        var caps = new AcerCapabilities("Acer", "Predator PHN16-73", "V1.00", AcerSmbios.Empty, surface, null, AcerModelProfile.Unknown);

        Assert.Equal(PowerModeChannel.ActionFunction7, caps.PowerModeChannel);
        Assert.False(caps.CanSetPowerMode);
    }

    // -------------------------------------------------------------------------
    // Oracle R1 Blocking Fix: transient/unelevated WMI null on >= 2.86 /
    // OperatingModesListed (ANV16-41) -> ProbeInconclusive == true -> None
    // (NOT WindowsPowerPlan), and AcerPowerModeService refreshes to recover Wmi
    // -------------------------------------------------------------------------

    [Fact]
    public async Task TransientWmiNull_OnModern286OrOperatingModesListed_MarksProbeInconclusiveAndRecoversOnRefresh()
    {
        var transport = new FakeCapabilitiesTransport
        {
            ActionClassPresent = true,
            RawGamingInvokeSucceeds = true
        };
        transport.ClassMethods[AcerWmiProtocol.GamingClass] = FullMiscGamingMethods;
        // Both 0x0A and 0x0B return null (transport/access failure, NOT explicit BIOS 0/error)
        transport.ActionReadValues[0x0007u] = 1UL << 16; // CoolBoost

        var smbiosAnv16 = new AcerSmbios(
            GamingMajor: 2,
            GamingMinor: 0x5C, // 2.92
            GamingRecords: new[]
            {
                new AcerSmbiosRecord((byte)AcerGamingRecord.KeyboardColor, 1),
                new AcerSmbiosRecord((byte)AcerGamingRecord.OperatingModes, 1)
            },
            HotkeyFunctions: Array.Empty<AcerHotkeyRecord>());

        var inconclusiveSurface = AcerCapabilitiesProvider.ProbeWmi(transport, smbiosAnv16);
        var inconclusiveCaps = new AcerCapabilities(
            Manufacturer: "Acer",
            Model: "Nitro ANV16-41",
            BiosVersion: "V1.10",
            Smbios: smbiosAnv16,
            Wmi: inconclusiveSurface,
            EcHid: null,
            Profile: AcerModelProfile.Unknown);

        Assert.True(inconclusiveSurface.ProbeInconclusive);
        Assert.Equal(PowerModeChannel.None, inconclusiveCaps.PowerModeChannel);
        Assert.False(inconclusiveCaps.CanSetPowerMode);

        // Now WMI recovers and answers 0x0A with Quiet | Balanced | Performance | Turbo | Eco (0x73)
        transport.GamingMethodReads[(AcerWmiProtocol.GetGamingMiscSetting, AcerWmiProtocol.SupportedProfilesSetting)] = 0x73UL << 8;
        var recoveredSurface = AcerCapabilitiesProvider.ProbeWmi(transport, smbiosAnv16);
        var recoveredCaps = inconclusiveCaps with { Wmi = recoveredSurface };

        Assert.False(recoveredSurface.ProbeInconclusive);
        Assert.Equal(PowerModeChannel.Wmi, recoveredCaps.PowerModeChannel);

        // Verify IsTurboModeSupported, IsEcoModeSupported, and SetPowerModeAsync each refresh once on ProbeInconclusive
        int turboRefreshCount = 0;
        var turboService = new AcerPowerModeService(
            transport,
            getCapabilities: () => inconclusiveCaps,
            refreshCapabilities: () => { turboRefreshCount++; return recoveredCaps; },
            settleSleep: _ => { });
        Assert.True(turboService.IsTurboModeSupported());
        Assert.Equal(1, turboRefreshCount);

        int ecoRefreshCount = 0;
        var ecoService = new AcerPowerModeService(
            transport,
            getCapabilities: () => inconclusiveCaps,
            refreshCapabilities: () => { ecoRefreshCount++; return recoveredCaps; },
            settleSleep: _ => { });
        Assert.True(ecoService.IsEcoModeSupported());
        Assert.Equal(1, ecoRefreshCount);

        int setRefreshCount = 0;
        var setService = new AcerPowerModeService(
            transport,
            getCapabilities: () => inconclusiveCaps,
            refreshCapabilities: () => { setRefreshCount++; return recoveredCaps; },
            settleSleep: _ => { });
        Assert.True(await setService.SetPowerModeAsync(PowerProfile.Performance));
        Assert.Equal(1, setRefreshCount);
        Assert.Contains(
            (AcerWmiProtocol.SetGamingMiscSetting, AcerWmiProtocol.PowerModePayload(PowerProfile.Performance)),
            transport.RawGamingInvocations);

        // Verify AllowedProfileChoices, ClampModeForSource, and CoolBoostSupported also recover on refresh
        int allowedRefreshCount = 0;
        var allowedService = new AcerPowerModeService(
            transport,
            getCapabilities: () => inconclusiveCaps,
            refreshCapabilities: () => { allowedRefreshCount++; return recoveredCaps; },
            settleSleep: _ => { });
        Assert.Equal(
            new[] { PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Performance, PowerProfile.Turbo },
            allowedService.AllowedProfileChoices(isOnline: true));
        Assert.Equal(1, allowedRefreshCount);

        int clampRefreshCount = 0;
        var clampService = new AcerPowerModeService(
            transport,
            getCapabilities: () => inconclusiveCaps,
            refreshCapabilities: () => { clampRefreshCount++; return recoveredCaps; },
            settleSleep: _ => { });
        Assert.Equal(PowerProfile.Performance, clampService.ClampModeForSource(PowerProfile.Performance, isOnline: true));
        Assert.Equal(1, clampRefreshCount);

        // Inconclusive surface without CoolBoost (e.g. ActionClass also failed transiently) recovers CoolBoostSupported on refresh
        var inconclusiveNoCoolBoostCaps = inconclusiveCaps with
        {
            Wmi = inconclusiveSurface with { ActionFunction = AcerActionFunction.Unknown }
        };
        int cbRefreshCount = 0;
        var cbService = new AcerPowerModeService(
            transport,
            getCapabilities: () => inconclusiveNoCoolBoostCaps,
            refreshCapabilities: () => { cbRefreshCount++; return recoveredCaps; },
            settleSleep: _ => { });
        Assert.True(cbService.CoolBoostSupported);
        Assert.Equal(1, cbRefreshCount);

        // Verify 5000ms cooldown throttling when WMI remains inconclusive AND empty-allowed ClampModeForSource preserves profile
        long nowMs = 50_000;
        int persistentRefreshCount = 0;
        var persistentService = new AcerPowerModeService(
            transport,
            getCapabilities: () => inconclusiveCaps,
            refreshCapabilities: () => { persistentRefreshCount++; return inconclusiveCaps; },
            settleSleep: _ => { },
            clockMs: () => nowMs);

        Assert.Empty(persistentService.AllowedProfileChoices(isOnline: true));
        Assert.Equal(1, persistentRefreshCount);

        // Repeated calls within < 5000ms must NOT spam _refreshCapabilities, and ClampModeForSource must NOT clobber Performance -> Quiet!
        nowMs += 1_000;
        Assert.Empty(persistentService.AllowedProfileChoices(isOnline: true));
        Assert.Equal(PowerProfile.Performance, persistentService.ClampModeForSource(PowerProfile.Performance, isOnline: true));
        Assert.Equal(PowerProfile.Turbo, persistentService.ClampModeForSource(PowerProfile.Turbo, isOnline: true));
        _ = persistentService.CoolBoostSupported;
        Assert.Equal(1, persistentRefreshCount);

        // Advancing clock >= 5000ms allows a single retry refresh
        nowMs += AcerPowerModeService.InconclusiveRefreshCooldownMs;
        Assert.Empty(persistentService.AllowedProfileChoices(isOnline: true));
        Assert.Equal(2, persistentRefreshCount);
    }

    private sealed class FakeCapabilitiesTransport : IAcerWmiTransport
    {
        public bool ActionClassPresent { get; set; }
        public bool RawGamingInvokeSucceeds { get; set; }
        public Dictionary<string, string[]> ClassMethods { get; } = new(StringComparer.Ordinal);
        public Dictionary<(string Method, uint Input), ulong> GamingMethodReads { get; } = new();
        public Dictionary<uint, ulong> ActionReadValues { get; } = new();
        public List<(string Method, ulong Input)> RawGamingInvocations { get; } = new();

        public bool IsHardwareSupported() => ClassMethods.ContainsKey(AcerWmiProtocol.GamingClass);
        public void InvalidateConnections() { }
        public void InvalidateGaming() { }
        public void InvalidateBattery() { }
        public T ExecuteLocked<T>(Func<T> action) => action();
        public bool IsGamingAvailable() => IsHardwareSupported();
        public bool InvokeGaming(string methodName, ulong input) => false;
        public ulong? InvokeGamingRaw(string methodName, ulong input) => null;
        public bool TryInvokeGamingRaw(string methodName, ulong input, out ulong? output)
        {
            RawGamingInvocations.Add((methodName, input));
            output = RawGamingInvokeSucceeds ? 0UL : null;
            return RawGamingInvokeSucceeds;
        }
        public ulong? ReadGamingMethod(string methodName, uint input, bool logFailure = true) =>
            GamingMethodReads.TryGetValue((methodName, input), out var value) ? value : null;
        public ulong? ReadGamingSensorRaw(uint address) => null;
        public ulong? ReadGamingScalar(string methodName, ulong input) => null;
        public bool WriteGamingScalar(string methodName, ulong input) => false;
        public bool WriteGamingArray(string methodName, byte[] input) => false;
        public byte[]? ReadGamingArray(string methodName) => null;
        public bool GamingInputIsArray(string methodName) => false;
        public string GamingInputShape(string methodName) => string.Empty;
        public bool TryReadActionFunction(uint input, out ulong value) =>
            ActionReadValues.TryGetValue(input, out value);
        public bool TryWriteActionFunction(ulong value) => false;
        public BatteryWriteResult TrySetBatteryHealthControl(byte batteryNo, byte functionMask, byte functionStatus) =>
            new(false, false, null);
        public BatteryCalibrationStatusRaw? GetBatteryHealthControlStatus(byte batteryNo, byte functionQuery) => null;
        public WmiClassInfo ProbeGamingClass() => new(false, null, Array.Empty<string>());
        public WmiClassInfo ProbeBatteryClass() => new(false, null, Array.Empty<string>());
        public bool TryGetClassMethods(string className, out string[] methods)
        {
            if (ClassMethods.TryGetValue(className, out var found))
            {
                methods = found;
                return true;
            }
            methods = Array.Empty<string>();
            return false;
        }
        public bool IsActionClassPresent() => ActionClassPresent;
        public string[] GetClassMethods(string className) =>
            ClassMethods.TryGetValue(className, out var found) ? found : Array.Empty<string>();
    }
}
