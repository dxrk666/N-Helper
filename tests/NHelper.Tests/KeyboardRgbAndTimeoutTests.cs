using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using NHelper.Engine;
using NHelper.Localization;
using NHelper.Managers;
using NHelper.Managers.Acer;
using NHelper.Managers.Lighting;
using NHelper.Ui;
using NHelper.Ui.Controls;
using Xunit;

namespace NHelper.Tests;

[Collection("AppEventsStatic")]
public class KeyboardRgbAndTimeoutTests
{
    private const int TestHotkey = 132;
    private const uint TestKeyboardReadInput = (TestHotkey << 8) | 0x80001u;

    // -------------------------------------------------------------------------
    // 1. WmiKeyboard 4-zone scalar writes
    // -------------------------------------------------------------------------

    [Fact]
    public void WmiKeyboard_WriteZonesForTest_WritesFourDistinctZonePayloads()
    {
        var calls = new List<(string Method, ulong Payload)>();
        WmiKeyboard.WriteGamingScalarOverride = (method, payload) =>
        {
            calls.Add((method, payload));
            return true;
        };

        try
        {
            var colors = new[]
            {
                new KeyboardColor(0xFF, 0x11, 0x22),
                new KeyboardColor(0x33, 0xCC, 0x44),
                new KeyboardColor(0x55, 0x66, 0xDD),
                new KeyboardColor(0xEE, 0xAA, 0x00)
            };

            Assert.True(WmiKeyboard.WriteZonesForTest(colors, zoneCountOverride: 4));
            Assert.Equal(4, calls.Count);

            for (int z = 1; z <= 4; z++)
            {
                var c = colors[z - 1];
                Assert.Equal(AcerWmiProtocol.SetGamingRgbKb, calls[z - 1].Method);
                Assert.Equal(AcerWmiProtocol.KeyboardZoneColor(z, c.R, c.G, c.B), calls[z - 1].Payload);
            }

            // Partial zone count override (e.g., 3-zone WMI board) writes only zones 1..3
            calls.Clear();
            Assert.True(WmiKeyboard.WriteZonesForTest(colors, zoneCountOverride: 3));
            Assert.Equal(3, calls.Count);
            Assert.Equal(AcerWmiProtocol.KeyboardZoneColor(3, colors[2].R, colors[2].G, colors[2].B), calls[2].Payload);

            // Any single zone write failure causes WriteZonesForTest to return false
            calls.Clear();
            WmiKeyboard.WriteGamingScalarOverride = (method, payload) =>
            {
                calls.Add((method, payload));
                return (payload & 0x0Fu) != 0x04UL; // fail zone 3
            };
            Assert.False(WmiKeyboard.WriteZonesForTest(colors, zoneCountOverride: 4));
            Assert.Equal(4, calls.Count);
        }
        finally
        {
            WmiKeyboard.WriteGamingScalarOverride = null;
        }
    }

    // -------------------------------------------------------------------------
    // 2. LightingPresetRestorer 4-zone persistence & dispatch
    // -------------------------------------------------------------------------

    [Fact]
    public void LightingPresetRestorer_PerZoneStatic_ResolvesAllFourDistinctColors()
    {
        var strValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [NHelperEngine.RgbEffectKey] = "Static",
            [NHelperEngine.RgbColorKey] = "#FF6B00",
            [NHelperEngine.RgbZoneKey(1)] = "#E51A2E",
            [NHelperEngine.RgbZoneKey(2)] = "#FF6B00",
            [NHelperEngine.RgbZoneKey(3)] = "#06B48A",
            [NHelperEngine.RgbZoneKey(4)] = "#00A8FF"
        };
        var intValues = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            [NHelperEngine.RgbBrightnessKey] = 75,
            [NHelperEngine.RgbPerZoneKey] = 1
        };

        var preset = LightingPresetRestorer.TryResolveSavedPreset(
            getValueNames: () => strValues.Keys.Concat(intValues.Keys).ToArray(),
            getString: (k, d) => strValues.TryGetValue(k, out var v) ? v : d,
            getInt: (k, d) => intValues.TryGetValue(k, out var v) ? v : d);

        Assert.NotNull(preset);
        Assert.True(preset!.Value.IsPerZone);
        Assert.Equal(KeyboardEffect.Static, preset.Value.Effect);
        Assert.Equal(75, preset.Value.Brightness);
        Assert.NotNull(preset.Value.ZoneColors);
        Assert.Equal(
            new[]
            {
                new KeyboardColor(0xE5, 0x1A, 0x2E),
                new KeyboardColor(0xFF, 0x6B, 0x00),
                new KeyboardColor(0x06, 0xB4, 0x8A),
                new KeyboardColor(0x00, 0xA8, 0xFF)
            },
            preset.Value.ZoneColors!);

        var payload = LightingPresetRestorer.ResolveRestorePayload(preset.Value, effectsWritable: true);
        Assert.True(payload.UsedPerZone);
        Assert.Equal(KeyboardEffect.Static, payload.Effect);
        Assert.Equal(75, payload.Brightness);
        Assert.Equal(preset.Value.ZoneColors, payload.ZoneColors);
    }

    [Fact]
    public void LightingPresetRestorer_PerZoneMissingIndividualZone_FallsBackToBaseRgbColor()
    {
        var strValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [NHelperEngine.RgbColorKey] = "#224466",
            [NHelperEngine.RgbZoneKey(1)] = "#AA1122",
            [NHelperEngine.RgbZoneKey(3)] = "#33BB44"
        };
        var intValues = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            [NHelperEngine.RgbPerZoneKey] = 1
        };

        var preset = LightingPresetRestorer.TryResolveSavedPreset(
            getValueNames: () => strValues.Keys.Concat(intValues.Keys).ToArray(),
            getString: (k, d) => strValues.TryGetValue(k, out var v) ? v : d,
            getInt: (k, d) => intValues.TryGetValue(k, out var v) ? v : d);

        Assert.NotNull(preset);
        Assert.True(preset!.Value.IsPerZone);
        Assert.Equal(
            new[]
            {
                new KeyboardColor(0xAA, 0x11, 0x22),
                new KeyboardColor(0x22, 0x44, 0x66),
                new KeyboardColor(0x33, 0xBB, 0x44),
                new KeyboardColor(0x22, 0x44, 0x66)
            },
            preset.Value.ZoneColors!);

        var baseColors = LightingPresetRestorer.ResolveBaseColors(
            getString: (k, d) => strValues.TryGetValue(k, out var v) ? v : d,
            getInt: (k, d) => intValues.TryGetValue(k, out var v) ? v : d);
        Assert.Equal(preset.Value.ZoneColors, baseColors);
    }

    [Fact]
    public void LightingPresetRestorer_PerZoneDisabled_RestoresSingleColorAcrossAllFourZones()
    {
        var strValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [NHelperEngine.RgbEffectKey] = "Static",
            [NHelperEngine.RgbColorKey] = "#102030",
            [NHelperEngine.RgbZoneKey(1)] = "#FF0000"
        };
        var intValues = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            [NHelperEngine.RgbBrightnessKey] = 50,
            [NHelperEngine.RgbPerZoneKey] = 0
        };

        var preset = LightingPresetRestorer.TryResolveSavedPreset(
            getValueNames: () => strValues.Keys.Concat(intValues.Keys).ToArray(),
            getString: (k, d) => strValues.TryGetValue(k, out var v) ? v : d,
            getInt: (k, d) => intValues.TryGetValue(k, out var v) ? v : d);

        Assert.NotNull(preset);
        Assert.False(preset!.Value.IsPerZone);
        Assert.Null(preset.Value.ZoneColors);

        var payload = LightingPresetRestorer.ResolveRestorePayload(preset.Value, effectsWritable: true);
        Assert.False(payload.UsedPerZone);
        Assert.Equal(KeyboardEffect.Static, payload.Effect);
        Assert.Equal(50, payload.Brightness);
        Assert.Equal(
            Enumerable.Repeat(new KeyboardColor(0x10, 0x20, 0x30), 4).ToArray(),
            payload.ZoneColors);
    }

    [Theory]
    [InlineData(KeyboardEffect.Breathing)]
    [InlineData(KeyboardEffect.Wave)]
    [InlineData(KeyboardEffect.Zoom)]
    [InlineData(KeyboardEffect.Neon)]
    [InlineData(KeyboardEffect.Shifting)]
    public void LightingPresetRestorer_DynamicEffectWithPerZoneEnabled_DispatchesDynamicEffectWhenWritable(KeyboardEffect dynamicEffect)
    {
        var zones = new[]
        {
            new KeyboardColor(0xFF, 0x00, 0x00),
            new KeyboardColor(0x00, 0xFF, 0x00),
            new KeyboardColor(0x00, 0x00, 0xFF),
            new KeyboardColor(0xFF, 0xFF, 0x00)
        };
        var preset = new SavedRgbPreset(
            Effect: dynamicEffect,
            Color: new KeyboardColor(0xFF, 0x6B, 0x00),
            Brightness: 100,
            Speed: 5,
            LidStep: 3,
            IsLegacyArea: false,
            IsPerZone: true,
            ZoneColors: zones);

        // When effects are writable, dynamic effect runs SetEffect (NOT per-zone static)
        var dynamicPayload = LightingPresetRestorer.ResolveRestorePayload(preset, effectsWritable: true);
        Assert.False(dynamicPayload.UsedPerZone);
        Assert.Null(dynamicPayload.ZoneColors);
        Assert.Equal(dynamicEffect, dynamicPayload.Effect);
        Assert.Equal(100, dynamicPayload.Brightness);

        // When effects are NOT writable (colour-only WMI BIOS), falls back to per-zone static colours
        var fallbackPayload = LightingPresetRestorer.ResolveRestorePayload(preset, effectsWritable: false);
        Assert.True(fallbackPayload.UsedPerZone);
        Assert.Equal(zones, fallbackPayload.ZoneColors);
        Assert.Equal(KeyboardEffect.Static, fallbackPayload.Effect);
    }

    // -------------------------------------------------------------------------
    // 3. AcerKeyboardBacklightService unified 30s timeout & refusal semantics
    // -------------------------------------------------------------------------

    [Fact]
    public void KeyboardBacklight_EcHid_GetAndSetAutoOff_AppliedWhenReadbackMatches()
    {
        var transport = new FakeBacklightWmiTransport { ActionClassPresent = false };
        (int Brightness, int Timeout)? hidState = (75, 0);
        var hidWrites = new List<(int Brightness, int Timeout)>();

        var service = new AcerKeyboardBacklightService(
            transport,
            sleep: _ => { },
            hotkeyProvider: () => TestHotkey,
            ecHidReadTimeout: () => hidState,
            ecHidWriteTimeout: (level, seconds) =>
            {
                hidWrites.Add((level, seconds));
                hidState = (level, seconds);
                return true;
            });

        Assert.Equal(false, service.GetKeyboardAutoOff());
        Assert.Equal(KeyboardAutoOffWriteStatus.Applied, service.SetKeyboardAutoOffDetailed(true));
        Assert.Equal(true, service.GetKeyboardAutoOff());
        Assert.Equal(new[] { (75, 30) }, hidWrites);

        Assert.Equal(KeyboardAutoOffWriteStatus.Applied, service.SetKeyboardAutoOffDetailed(false, brightness: 50));
        Assert.Equal(false, service.GetKeyboardAutoOff());
        Assert.Equal(new[] { (75, 30), (50, 0) }, hidWrites);
        Assert.Empty(transport.ActionWrites);
    }

    [Fact]
    public void KeyboardBacklight_EcHid_SetAutoOff_WriteRejectedOrUnchangedReadback_ReturnsFirmwareRefused()
    {
        var transport = new FakeBacklightWmiTransport();

        // Subcase 1: write returns false
        var serviceWriteFalse = new AcerKeyboardBacklightService(
            transport,
            sleep: _ => { },
            ecHidReadTimeout: () => (75, 0),
            ecHidWriteTimeout: (_, _) => false);
        Assert.Equal(KeyboardAutoOffWriteStatus.FirmwareRefused, serviceWriteFalse.SetKeyboardAutoOffDetailed(true));

        // Subcase 2: write returns true but firmware keeps timeout = 0 on readback
        var serviceUnchanged = new AcerKeyboardBacklightService(
            transport,
            sleep: _ => { },
            ecHidReadTimeout: () => (75, 0),
            ecHidWriteTimeout: (_, _) => true);
        Assert.Equal(KeyboardAutoOffWriteStatus.FirmwareRefused, serviceUnchanged.SetKeyboardAutoOffDetailed(true));
        Assert.False(serviceUnchanged.SetKeyboardAutoOff(true));
    }

    [Fact]
    public void KeyboardBacklight_EcHid_SetAutoOff_NullReadbackAfterWrite_ReturnsTransportUnavailable()
    {
        var transport = new FakeBacklightWmiTransport();
        int readCalls = 0;

        var service = new AcerKeyboardBacklightService(
            transport,
            sleep: _ => { },
            ecHidReadTimeout: () => ++readCalls == 1 ? (75, 0) : null,
            ecHidWriteTimeout: (_, _) => true);

        Assert.Equal(KeyboardAutoOffWriteStatus.TransportUnavailable, service.SetKeyboardAutoOffDetailed(true));
    }

    [Fact]
    public void KeyboardBacklight_Wmi_SetAutoOff_AppliedUpdatesAndInvalidatesTimeoutCache()
    {
        var brightness = 75;
        var timeout = 0;
        var transport = new FakeBacklightWmiTransport
        {
            ActionClassPresent = true,
            ActionReader = input => input == TestKeyboardReadInput
                ? ((ulong)brightness << 32) | ((ulong)timeout << 40)
                : null,
            ActionWriter = cmd =>
            {
                brightness = (int)((cmd >> 32) & 0xFF);
                timeout = (int)((cmd >> 40) & 0xFF);
                return true;
            }
        };

        var service = new AcerKeyboardBacklightService(
            transport,
            sleep: _ => { },
            hotkeyProvider: () => TestHotkey,
            ecHidReadTimeout: () => null);

        Assert.Equal(false, service.GetKeyboardAutoOff());

        // Populate _backlightTimeoutCache with timeout = 0 via a brightness write
        Assert.True(service.SetWmiKeyboardBrightness(75, verify: false));
        Assert.Equal(0, (int)((transport.ActionWrites[^1] >> 40) & 0xFF));

        // Enable 30s auto-off -> Applied and cache updated to 30
        Assert.Equal(KeyboardAutoOffWriteStatus.Applied, service.SetKeyboardAutoOffDetailed(true));
        Assert.Equal(true, service.GetKeyboardAutoOff());
        Assert.Equal(30, (int)((transport.ActionWrites[^1] >> 40) & 0xFF));
        Assert.Equal(75, (int)((transport.ActionWrites[^1] >> 32) & 0xFF));

        // Next brightness write must carry the newly updated 30s timeout (not stale cached 0)
        Assert.True(service.SetWmiKeyboardBrightness(50, verify: false));
        Assert.Equal(30, (int)((transport.ActionWrites[^1] >> 40) & 0xFF));
        Assert.Equal(50, (int)((transport.ActionWrites[^1] >> 32) & 0xFF));

        // Disable auto-off -> Applied and timeout = 0
        Assert.Equal(KeyboardAutoOffWriteStatus.Applied, service.SetKeyboardAutoOffDetailed(false));
        Assert.Equal(false, service.GetKeyboardAutoOff());
        Assert.Equal(0, (int)((transport.ActionWrites[^1] >> 40) & 0xFF));
    }

    [Fact]
    public void KeyboardBacklight_Wmi_SetAutoOff_UnchangedReadbackOrRejectedWrite_ReturnsFirmwareRefused()
    {
        // Subcase 1: write accepted, readback still shows 0s
        var transportUnchanged = new FakeBacklightWmiTransport
        {
            ActionClassPresent = true,
            ActionReader = input => input == TestKeyboardReadInput ? (75UL << 32) : null,
            ActionWriter = _ => true
        };
        var serviceUnchanged = new AcerKeyboardBacklightService(
            transportUnchanged,
            sleep: _ => { },
            hotkeyProvider: () => TestHotkey,
            ecHidReadTimeout: () => null);
        Assert.Equal(KeyboardAutoOffWriteStatus.FirmwareRefused, serviceUnchanged.SetKeyboardAutoOffDetailed(true));

        // Subcase 2: initial read succeeded, write explicitly rejected
        var transportRejected = new FakeBacklightWmiTransport
        {
            ActionClassPresent = true,
            ActionReader = input => input == TestKeyboardReadInput ? (75UL << 32) : null,
            ActionWriter = _ => false
        };
        var serviceRejected = new AcerKeyboardBacklightService(
            transportRejected,
            sleep: _ => { },
            hotkeyProvider: () => TestHotkey,
            ecHidReadTimeout: () => null);
        Assert.Equal(KeyboardAutoOffWriteStatus.FirmwareRefused, serviceRejected.SetKeyboardAutoOffDetailed(true));
    }

    [Fact]
    public void KeyboardBacklight_Wmi_SetAutoOff_AbsentClassOrUnreadableReadback_ReturnsTransportUnavailable()
    {
        // Subcase 1: APGeAction class absent -> TransportUnavailable, zero writes, never FirmwareRefused
        var transportAbsent = new FakeBacklightWmiTransport
        {
            ActionClassPresent = false,
            ActionReader = _ => null
        };
        var serviceAbsent = new AcerKeyboardBacklightService(
            transportAbsent,
            sleep: _ => { },
            hotkeyProvider: () => TestHotkey,
            ecHidReadTimeout: () => null);
        Assert.Equal(KeyboardAutoOffWriteStatus.TransportUnavailable, serviceAbsent.SetKeyboardAutoOffDetailed(true));
        Assert.Empty(transportAbsent.ActionWrites);

        // Subcase 2: APGeAction class present, initial read succeeds, write succeeds, readback returns null -> TransportUnavailable
        int readCount = 0;
        var transportBlind = new FakeBacklightWmiTransport
        {
            ActionClassPresent = true,
            ActionReader = input => input == TestKeyboardReadInput && ++readCount == 1 ? (75UL << 32) : null,
            ActionWriter = _ => true
        };
        var serviceBlind = new AcerKeyboardBacklightService(
            transportBlind,
            sleep: _ => { },
            hotkeyProvider: () => TestHotkey,
            ecHidReadTimeout: () => null);
        Assert.Equal(KeyboardAutoOffWriteStatus.TransportUnavailable, serviceBlind.SetKeyboardAutoOffDetailed(true));
    }

    [Fact]
    public void KeyboardBacklight_Wmi_UsesSmbiosBacklightHotkeyBeforeFallback()
    {
        const int smbiosHotkey = 0x86;
        uint expectedReadInput = (smbiosHotkey << 8) | 0x80001u;
        int currentTimeout = 0;

        var transport = new FakeBacklightWmiTransport
        {
            ActionClassPresent = true,
            ActionReader = input => input == expectedReadInput
                ? (100UL << 32) | ((ulong)currentTimeout << 40)
                : null,
            ActionWriter = cmd =>
            {
                Assert.Equal(smbiosHotkey, (int)((cmd >> 8) & 0xFF));
                currentTimeout = (int)((cmd >> 40) & 0xFF);
                return true;
            }
        };

        var service = new AcerKeyboardBacklightService(
            transport,
            sleep: _ => { },
            ecHidReadTimeout: () => null,
            smbiosHotkeyProvider: () => smbiosHotkey);

        Assert.Equal(false, service.GetKeyboardAutoOff());
        Assert.Equal(KeyboardAutoOffWriteStatus.Applied, service.SetKeyboardAutoOffDetailed(true));
        Assert.Equal(true, service.GetKeyboardAutoOff());
        Assert.All(transport.ActionReads, r => Assert.Equal(expectedReadInput, r));
    }

    [Theory]
    [InlineData("0.5")]
    [InlineData(null)]
    [InlineData("invalid")]
    public void KeyboardAutoOff_EcHidBelow06_FallsBackToApGeActionWmi(string? ecHidVersion)
    {
        Assert.False(AcerEcHid.SupportsBacklightControl(ecHidVersion));
        Assert.True(AcerEcHid.SupportsBacklightControl("0.6"));
        Assert.True(AcerEcHid.SupportsBacklightControl("1.0"));

        int ecHidReadCalls = 0;
        int ecHidWriteCalls = 0;
        int wmiBrightness = 75;
        int wmiTimeout = 0;

        var transport = new FakeBacklightWmiTransport
        {
            ActionClassPresent = true,
            ActionReader = input => input == TestKeyboardReadInput
                ? ((ulong)wmiBrightness << 32) | ((ulong)wmiTimeout << 40)
                : null,
            ActionWriter = cmd =>
            {
                wmiBrightness = (int)((cmd >> 32) & 0xFF);
                wmiTimeout = (int)((cmd >> 40) & 0xFF);
                return true;
            }
        };

        var service = new AcerKeyboardBacklightService(
            transport,
            sleep: _ => { },
            hotkeyProvider: () => TestHotkey,
            ecHidReadTimeout: () =>
            {
                ecHidReadCalls++;
                return (100, 30);
            },
            ecHidWriteTimeout: (_, _) =>
            {
                ecHidWriteCalls++;
                return true;
            },
            ecHidVersionProvider: () => ecHidVersion);

        // EC HID below 0.6 (or missing) must NEVER be invoked; all reads/writes route through APGeAction WMI.
        Assert.Equal(AcerWmiManager.KeyboardBacklightPath.Wmi, service.GetKeyboardBacklightPath());
        Assert.Equal(false, service.GetKeyboardAutoOff());
        Assert.Equal(KeyboardAutoOffWriteStatus.Applied, service.SetKeyboardAutoOffDetailed(true));
        Assert.Equal(true, service.GetKeyboardAutoOff());
        Assert.Equal(KeyboardAutoOffWriteStatus.Applied, service.SetKeyboardAutoOffDetailed(false));
        Assert.Equal(false, service.GetKeyboardAutoOff());
        Assert.Equal(0, ecHidReadCalls);
        Assert.Equal(0, ecHidWriteCalls);
        Assert.NotEmpty(transport.ActionReads);
        Assert.Equal(2, transport.ActionWrites.Count);

        // Non-zero WMI status byte must be rejected (and must not accept guessed 0x84 fallback when SMBIOS/registry lack hotkey).
        var badStatusTransport = new FakeBacklightWmiTransport
        {
            ActionClassPresent = true,
            ActionReader = input => input == TestKeyboardReadInput
                ? (100UL << 32) | (30UL << 40) | 0x01UL // status byte = 1 (error)
                : null
        };
        var fallbackService = new AcerKeyboardBacklightService(
            badStatusTransport,
            sleep: _ => { },
            ecHidReadTimeout: () => null,
            smbiosHotkeyProvider: () => null,
            ecHidVersionProvider: () => ecHidVersion,
            registryHotkeyProvider: () => null);

        Assert.Null(fallbackService.GetWmiKeyboardBacklight());
        Assert.Null(fallbackService.GetKeyboardAutoOff());
        Assert.Equal(KeyboardAutoOffWriteStatus.TransportUnavailable, fallbackService.SetKeyboardAutoOffDetailed(true));
        Assert.Empty(badStatusTransport.ActionWrites);
    }

    // -------------------------------------------------------------------------
    // 4. NHelperEngine 4-zone RGB & KbTimeoutRefused latching semantics
    // -------------------------------------------------------------------------

    [Fact]
    public void NHelperEngine_RgbPerZone_AppliesDistinctColorsPreservesAcrossDynamicAndResetsOnSinglePick()
    {
        using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.IntelNitroRgbRed);
        engine.SkipHostSideEffectsForTest = true;

        var zoneWrites = new List<(KeyboardColor[] Colors, int Brightness)>();
        var effectWrites = new List<(KeyboardEffect Effect, int Brightness, KeyboardColor Color)>();
        engine.SetRgbZoneColorsOverrideForTest = (colors, brightness) =>
        {
            zoneWrites.Add((colors.ToArray(), brightness));
            return true;
        };
        engine.SetRgbEffectOverrideForTest = (effect, brightness, _, _, color) =>
        {
            effectWrites.Add((effect, brightness, color));
            return true;
        };

        // Invalid zone indices are rejected cleanly
        Assert.False(engine.SetRgbZoneColor(-1, Color.Red));
        Assert.False(engine.SetRgbZoneColor(4, Color.Red));
        Assert.Empty(zoneWrites);

        // Set 4 distinct zone colors
        var zColors = new[]
        {
            Color.FromArgb(0xFF, 0x10, 0x20),
            Color.FromArgb(0x20, 0xEE, 0x30),
            Color.FromArgb(0x30, 0x40, 0xDD),
            Color.FromArgb(0xCC, 0xAA, 0x10)
        };
        for (int i = 0; i < 4; i++)
            Assert.True(engine.SetRgbZoneColor(i, zColors[i], brightness: 75));

        Assert.True(engine.RgbPerZoneMode);
        Assert.Equal(KeyboardEffect.Static, engine.CurrentRgbEffect);
        Assert.Equal(75, engine.RgbBrightness);
        Assert.Equal(
            zColors.Select(c => new KeyboardColor(c.R, c.G, c.B)).ToArray(),
            zoneWrites[^1].Colors);
        Assert.Equal(75, zoneWrites[^1].Brightness);

        // Switch to dynamic Breathing with preservePerZone: true -> runs SetEffect, preserves zone colors
        zoneWrites.Clear();
        effectWrites.Clear();
        Assert.True(engine.SetRgbKeyboard(KeyboardEffect.Breathing, Color.Cyan, 75, preservePerZone: true));
        Assert.Single(effectWrites);
        Assert.Equal(KeyboardEffect.Breathing, effectWrites[0].Effect);
        Assert.Empty(zoneWrites);
        Assert.True(engine.RgbPerZoneMode);
        Assert.Equal(zColors, engine.CurrentRgbZoneColors);

        // Switch back to Static with preservePerZone: true -> reapplies all 4 preserved distinct colors
        Assert.True(engine.SetRgbKeyboard(KeyboardEffect.Static, Color.Cyan, 50, preservePerZone: true));
        Assert.Single(zoneWrites);
        Assert.Equal(50, zoneWrites[0].Brightness);
        Assert.Equal(
            zColors.Select(c => new KeyboardColor(c.R, c.G, c.B)).ToArray(),
            zoneWrites[0].Colors);
        Assert.True(engine.RgbPerZoneMode);

        // Pick a single uniform color (preservePerZone: false) -> turns off RgbPerZoneMode and broadcasts 4x
        zoneWrites.Clear();
        Assert.True(engine.SetRgbKeyboard(KeyboardEffect.Static, Color.FromArgb(0x11, 0x22, 0x33), 100, preservePerZone: false));
        Assert.False(engine.RgbPerZoneMode);
        Assert.Single(zoneWrites);
        Assert.Equal(
            Enumerable.Repeat(new KeyboardColor(0x11, 0x22, 0x33), 4).ToArray(),
            zoneWrites[0].Colors);

        // Turning 4-Zone mode back ON from Wave forces Static and reapplies preserved 4 zone colors
        Assert.True(engine.SetRgbKeyboard(KeyboardEffect.Wave, Color.FromArgb(0x11, 0x22, 0x33), 100, preservePerZone: true));
        zoneWrites.Clear();
        Assert.True(engine.SetRgbPerZoneMode(true));
        Assert.True(engine.RgbPerZoneMode);
        Assert.Equal(KeyboardEffect.Static, engine.CurrentRgbEffect);
        Assert.Single(zoneWrites);
        Assert.Equal(
            zColors.Select(c => new KeyboardColor(c.R, c.G, c.B)).ToArray(),
            zoneWrites[0].Colors);
    }

    [Fact]
    public void NHelperEngine_SetKeyboardAutoOff_AppliedUnavailableAndFirmwareRefusedLatchSemantics()
    {
        var persisted = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.IntelNitroRgbRed);
        engine.SaveSettingOverrideForTest = (key, value) => persisted[key] = value;

        int overrideCalls = 0;

        // 1) Applied: updates KeyboardAutoOff, saves KeyboardAutoOffKey, does NOT latch KbTimeoutRefused
        engine.SetKeyboardAutoOffOverrideForTest = (_, _) =>
        {
            overrideCalls++;
            return KeyboardAutoOffWriteStatus.Applied;
        };
        Assert.True(engine.IsKeyboardAutoOffAvailable);
        Assert.True(engine.SetKeyboardAutoOff(false));
        Assert.False(engine.KeyboardAutoOff);
        Assert.False(engine.KeyboardAutoOffRefused);
        Assert.True(engine.IsKeyboardAutoOffAvailable);
        Assert.Equal(0, persisted[NHelperEngine.KeyboardAutoOffKey]);
        Assert.False(persisted.ContainsKey(NHelperEngine.KeyboardTimeoutRefusedKey));

        // 2) TransportUnavailable: reverts KeyboardAutoOff and MUST NOT latch KbTimeoutRefused
        engine.SetKeyboardAutoOffOverrideForTest = (_, _) =>
        {
            overrideCalls++;
            return KeyboardAutoOffWriteStatus.TransportUnavailable;
        };
        Assert.False(engine.SetKeyboardAutoOff(true));
        Assert.False(engine.KeyboardAutoOff);
        Assert.False(engine.KeyboardAutoOffRefused);
        Assert.True(engine.IsKeyboardAutoOffAvailable);
        Assert.False(persisted.ContainsKey(NHelperEngine.KeyboardTimeoutRefusedKey));

        // 3) FirmwareRefused: reverts KeyboardAutoOff, latches KeyboardAutoOffRefused + KbTimeoutRefused=1
        engine.SetKeyboardAutoOffOverrideForTest = (_, _) =>
        {
            overrideCalls++;
            return KeyboardAutoOffWriteStatus.FirmwareRefused;
        };
        Assert.False(engine.SetKeyboardAutoOff(true));
        Assert.False(engine.KeyboardAutoOff);
        Assert.True(engine.KeyboardAutoOffRefused);
        Assert.False(engine.IsKeyboardAutoOffAvailable);
        Assert.True(persisted.TryGetValue(NHelperEngine.KeyboardTimeoutRefusedKey, out var latched));
        Assert.Equal(1, latched);

        // 4) Once latched, subsequent attempts return false immediately without calling hardware
        int callsBefore = overrideCalls;
        Assert.False(engine.SetKeyboardAutoOff(true));
        Assert.Equal(callsBefore, overrideCalls);

        // 5) When HKCU registry is writable on the host, verify real SettingsManager persistence as well
        using var regGuard = new RegistryValueGuard(
            NHelperEngine.KeyboardAutoOffKey,
            NHelperEngine.KeyboardTimeoutRefusedKey);
        if (SettingsManager.TrySave(NHelperEngine.KeyboardTimeoutRefusedKey, 0))
        {
            using var realStoreEngine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.IntelNitroRgbRed);
            realStoreEngine.SetKeyboardAutoOffOverrideForTest = (_, _) => KeyboardAutoOffWriteStatus.FirmwareRefused;
            Assert.False(realStoreEngine.SetKeyboardAutoOff(false));
            Assert.True(realStoreEngine.KeyboardAutoOffRefused);
            Assert.Equal(1, SettingsManager.Get(NHelperEngine.KeyboardTimeoutRefusedKey, 0));
        }
    }

    // -------------------------------------------------------------------------
    // 5. MainPopupForm STA UI tests (4-Zone RGB gating + Single-color safety)
    // -------------------------------------------------------------------------

    [Fact]
    public void MainPopupForm_Rgb4Zone_GatingOnStaticVsDynamicEffects_AndAutoOffHiding()
    {
        Loc.SetCaptureOverride(Loc.English);
        try
        {
            RunOnSta(() =>
            {
                using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.IntelNitroRgbRed);
                engine.SkipHostSideEffectsForTest = true;
                using var popup = new MainPopupForm(engine, () => { }, () => { }, () => { }, () => false);
                ShowOffscreen(popup);

                var btnColor = GetPrivateField<NTileButton>(popup, "_btnRgbColor");
                var btnPerZone = GetPrivateField<NTileButton>(popup, "_btnRgbPerZone");
                var lblZones = GetPrivateField<Label>(popup, "_lblRgbZones");
                var zoneBtns = GetPrivateField<NTileButton[]>(popup, "_btnRgbZones");
                var lblAutoOff = GetPrivateField<Label>(popup, "_lblRgbAutoOff");
                var btnAutoOff = GetPrivateField<NTileButton>(popup, "_btnAutoOff");

                Assert.Equal(4, zoneBtns.Length);
                Assert.True(btnPerZone.Visible);
                Assert.True(btnPerZone.Enabled);
                Assert.False(btnPerZone.Active);
                Assert.True(btnColor.Active);

                // Initial profile is Breathing + RgbPerZoneMode=false -> Z1..Z4 hidden & disabled
                Assert.False(lblZones.Visible);
                foreach (var btn in zoneBtns)
                {
                    Assert.False(btn.Visible);
                    Assert.False(btn.Enabled);
                }

                // RGB Auto-Off row visible & enabled initially
                Assert.True(lblAutoOff.Visible);
                Assert.True(btnAutoOff.Visible);
                Assert.True(btnAutoOff.Enabled);
                Assert.True(btnAutoOff.Active);

                int heightWithoutZones = popup.ClientSize.Height;

                // Simple Static (RgbPerZoneMode=false) -> Z1..Z4 STILL hidden & disabled, Color active
                engine.SetRgbKeyboard(KeyboardEffect.Static, Color.Orange, 100, preservePerZone: true);
                Assert.True(btnColor.Active);
                Assert.False(btnPerZone.Active);
                Assert.False(lblZones.Visible);
                foreach (var btn in zoneBtns)
                {
                    Assert.False(btn.Visible);
                    Assert.False(btn.Enabled);
                }

                // Enable 4 Zones + Static -> all 4 Z1..Z4 buttons visible, enabled, non-overlapping, matching colors; Color inactive
                var distinctColors = new[]
                {
                    Color.FromArgb(0xE5, 0x1A, 0x2E),
                    Color.FromArgb(0xFF, 0x6B, 0x00),
                    Color.FromArgb(0x06, 0xB4, 0x8A),
                    Color.FromArgb(0x00, 0xA8, 0xFF)
                };
                for (int i = 0; i < 4; i++)
                    engine.SetRgbZoneColor(i, distinctColors[i], 100);

                Assert.True(btnPerZone.Active);
                Assert.False(btnColor.Active);
                Assert.True(lblZones.Visible);
                Assert.True(popup.ClientSize.Height > heightWithoutZones);
                for (int i = 0; i < 4; i++)
                {
                    Assert.True(zoneBtns[i].Visible, $"Zone button {i + 1} should be visible in Static + 4-Zone");
                    Assert.True(zoneBtns[i].Enabled, $"Zone button {i + 1} should be enabled in Static + 4-Zone");
                    Assert.True(zoneBtns[i].Active);
                    Assert.Equal(distinctColors[i], zoneBtns[i].ActiveColor);
                    if (i > 0)
                        Assert.True(zoneBtns[i - 1].Right <= zoneBtns[i].Left, $"Zone button {i} overlaps {i + 1}");
                }

                // EVERY dynamic effect MUST hide AND disable all 4 Z1..Z4 buttons
                KeyboardEffect[] dynamicEffects =
                {
                    KeyboardEffect.Breathing,
                    KeyboardEffect.Wave,
                    KeyboardEffect.Zoom,
                    KeyboardEffect.Neon,
                    KeyboardEffect.Shifting
                };
                foreach (var dyn in dynamicEffects)
                {
                    engine.SetRgbKeyboard(dyn, engine.CurrentRgbColor, 100, preservePerZone: true);
                    Assert.True(btnColor.Active, $"Color button must be active on {dyn}");
                    Assert.False(btnPerZone.Active, $"4 Zones button must be inactive on {dyn}");
                    Assert.False(lblZones.Visible, $"Zones label must be hidden on {dyn}");
                    foreach (var btn in zoneBtns)
                    {
                        Assert.False(btn.Visible, $"Zone button must be hidden on {dyn}");
                        Assert.False(btn.Enabled, $"Zone button must be disabled on {dyn}");
                    }
                    Assert.Equal(heightWithoutZones, popup.ClientSize.Height);
                }

                // Switching back to Static shows & re-enables all 4 Z1..Z4 buttons with preserved colors
                engine.SetRgbKeyboard(KeyboardEffect.Static, engine.CurrentRgbColor, 100, preservePerZone: true);
                Assert.False(btnColor.Active);
                Assert.True(btnPerZone.Active);
                Assert.True(lblZones.Visible);
                for (int i = 0; i < 4; i++)
                {
                    Assert.True(zoneBtns[i].Visible);
                    Assert.True(zoneBtns[i].Enabled);
                    Assert.Equal(distinctColors[i], zoneBtns[i].ActiveColor);
                }

                // When !RgbEffectsWritable (colour-only WMI BIOS), 4-zone swatches stay shown & enabled even on non-Static effect
                var effectsWritableProp = typeof(NHelperEngine).GetProperty(
                    nameof(NHelperEngine.RgbEffectsWritable),
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                Assert.NotNull(effectsWritableProp);
                effectsWritableProp!.SetValue(engine, false);
                engine.SetRgbKeyboard(KeyboardEffect.Breathing, engine.CurrentRgbColor, 100, preservePerZone: true);
                Assert.True(lblZones.Visible);
                foreach (var btn in zoneBtns)
                {
                    Assert.True(btn.Visible);
                    Assert.True(btn.Enabled);
                }
                effectsWritableProp.SetValue(engine, true);
                engine.SetRgbKeyboard(KeyboardEffect.Static, engine.CurrentRgbColor, 100, preservePerZone: true);

                // Russian localization check
                Loc.SetCaptureOverride(Loc.Russian);
                popup.ApplyLocalization();
                Assert.Equal("4 зоны", btnPerZone.Text);
                Assert.Equal("Зоны", lblZones.Text);
                Assert.Equal(new[] { "З1", "З2", "З3", "З4" }, zoneBtns.Select(b => b.Text).ToArray());
                Assert.Equal("Таймаут", lblAutoOff.Text);
                Assert.Equal("Автоотключение подсветки (30 сек)", btnAutoOff.Text);

                // Firmware refusal hides & disables RGB Auto-Off row and shrinks popup cleanly
                int heightWithAutoOff = popup.ClientSize.Height;
                engine.SetKeyboardAutoOffStateForTest(supported: true, refused: true, enabled: false);
                Assert.False(lblAutoOff.Visible);
                Assert.False(btnAutoOff.Visible);
                Assert.False(btnAutoOff.Enabled);
                Assert.True(popup.ClientSize.Height < heightWithAutoOff);

                // Unsupported also hides & disables RGB Auto-Off row
                engine.SetKeyboardAutoOffStateForTest(supported: false, refused: false, enabled: false);
                Assert.False(lblAutoOff.Visible);
                Assert.False(btnAutoOff.Visible);
                Assert.False(btnAutoOff.Enabled);
            });
        }
        finally
        {
            Loc.SetCaptureOverride(null);
        }
    }

    [Fact]
    public void MainPopupForm_SingleColor_ZeroRgbControlsCreated_AndStepsExpandWhenAutoOffHidden()
    {
        Loc.SetCaptureOverride(Loc.English);
        try
        {
            RunOnSta(() =>
            {
                using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange);
                engine.SkipHostSideEffectsForTest = true;
                using var popup = new MainPopupForm(engine, () => { }, () => { }, () => { }, () => false);
                ShowOffscreen(popup);

                // Zero RGB controls created on single-color ANV16-41
                Assert.Null(GetPrivateFieldRaw(popup, "_cmbRgbEffect"));
                Assert.Null(GetPrivateFieldRaw(popup, "_btnRgbColor"));
                Assert.Null(GetPrivateFieldRaw(popup, "_btnRgbPerZone"));
                Assert.Null(GetPrivateFieldRaw(popup, "_btnRgbLevel"));
                Assert.Null(GetPrivateFieldRaw(popup, "_lblRgbBrightness"));
                Assert.Empty(GetPrivateField<NTileButton[]>(popup, "_rgbBrightnessSteps"));
                Assert.Null(GetPrivateFieldRaw(popup, "_lblRgbZones"));
                Assert.Null(GetPrivateFieldRaw(popup, "_lblRgbAutoOff"));
                Assert.Empty(GetPrivateField<NTileButton[]>(popup, "_btnRgbZones"));

                var kbdSteps = GetPrivateField<NTileButton[]>(popup, "_kbdSteps");
                var btnAutoOff = GetPrivateField<NTileButton>(popup, "_btnAutoOff");

                Assert.Equal(5, kbdSteps.Length);
                Assert.True(btnAutoOff.Visible);
                Assert.True(btnAutoOff.Enabled);
                for (int i = 0; i < kbdSteps.Length; i++)
                {
                    Assert.True(kbdSteps[i].Visible);
                    Assert.True(kbdSteps[i].Enabled);
                    if (i > 0)
                        Assert.True(kbdSteps[i - 1].Right <= kbdSteps[i].Left);
                }
                Assert.True(kbdSteps[^1].Right <= btnAutoOff.Left);
                int stepsRightWithAutoOff = kbdSteps[^1].Right;

                // Firmware refusal hides & disables Auto-Off and expands brightness steps cleanly without overlap
                engine.SetKeyboardAutoOffStateForTest(supported: true, refused: true, enabled: true);
                Assert.False(btnAutoOff.Visible);
                Assert.False(btnAutoOff.Enabled);
                for (int i = 0; i < kbdSteps.Length; i++)
                {
                    Assert.True(kbdSteps[i].Visible);
                    Assert.True(kbdSteps[i].Enabled);
                    if (i > 0)
                        Assert.True(kbdSteps[i - 1].Right <= kbdSteps[i].Left, $"Step {i - 1} overlaps {i} when expanded");
                }
                Assert.True(kbdSteps[^1].Right > stepsRightWithAutoOff);

                // Unsupported also keeps Auto-Off hidden & disabled
                engine.SetKeyboardAutoOffStateForTest(supported: false, refused: false, enabled: false);
                Assert.False(btnAutoOff.Visible);
                Assert.False(btnAutoOff.Enabled);

                // Restoring availability restores Auto-Off cleanly without overlap
                engine.SetKeyboardAutoOffStateForTest(supported: true, refused: false, enabled: true);
                Assert.True(btnAutoOff.Visible);
                Assert.True(btnAutoOff.Enabled);
                Assert.True(kbdSteps[^1].Right <= btnAutoOff.Left);
            });
        }
        finally
        {
            Loc.SetCaptureOverride(null);
        }
    }

    [Theory]
    [InlineData(ThemePreference.Dark)]
    [InlineData(ThemePreference.Light)]
    public void MainPopupForm_WmiRgb4Zone_QuickBrightnessSteps_VisibleClickablePreserveZonesAndZeroOverlap(ThemePreference theme)
    {
        Loc.SetCaptureOverride(Loc.English);
        NTheme.SetCaptureOverride(theme);
        try
        {
            RunOnSta(() =>
            {
                static void AssertVisibleSectionsStackedWithoutOverlapOrClipping(MainPopupForm popup)
                {
                    var header = GetPrivateField<Panel>(popup, "_headerPanel");
                    Panel[] orderedSections =
                    {
                        GetPrivateField<Panel>(popup, "_secPerf"),
                        GetPrivateField<Panel>(popup, "_secGpu"),
                        GetPrivateField<Panel>(popup, "_secScreen"),
                        GetPrivateField<Panel>(popup, "_secKbdAudio"),
                        GetPrivateField<Panel>(popup, "_secBattery"),
                        GetPrivateField<Panel>(popup, "_secFooter")
                    };

                    int prevBottom = header.Bottom;
                    foreach (var sec in orderedSections)
                    {
                        if (!sec.Visible) continue;
                        Assert.True(sec.Top >= prevBottom, $"Section overlaps previous (top={sec.Top}, prevBottom={prevBottom}).");
                        Assert.True(sec.Bottom <= popup.ClientSize.Height, $"Section clipped (bottom={sec.Bottom}, clientH={popup.ClientSize.Height}).");
                        prevBottom = sec.Bottom;
                    }
                }

                static void InvokeTileClick(NTileButton btn)
                {
                    var onClick = typeof(NTileButton).GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic);
                    Assert.NotNull(onClick);
                    onClick!.Invoke(btn, new object[] { EventArgs.Empty });
                }

                // 1) 4-Zone WMI RGB (IntelNitroRgbRed): 5 quick brightness steps visible, clickable, zero overlap/clipping
                using (var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.IntelNitroRgbRed))
                {
                    engine.SkipHostSideEffectsForTest = true;
                    using var popup = new MainPopupForm(engine, () => { }, () => { }, () => { }, () => false);
                    ShowOffscreen(popup);

                    var secKbdAudio = GetPrivateField<Panel>(popup, "_secKbdAudio");
                    var cmbEffect = GetPrivateField<NComboBox>(popup, "_cmbRgbEffect");
                    var btnColor = GetPrivateField<NTileButton>(popup, "_btnRgbColor");
                    var btnPerZone = GetPrivateField<NTileButton>(popup, "_btnRgbPerZone");
                    var btnRgbLevel = GetPrivateField<NTileButton>(popup, "_btnRgbLevel");
                    var lblBrightness = GetPrivateField<Label>(popup, "_lblRgbBrightness");
                    var steps = GetPrivateField<NTileButton[]>(popup, "_rgbBrightnessSteps");
                    var zoneBtns = GetPrivateField<NTileButton[]>(popup, "_btnRgbZones");
                    var btnAutoOff = GetPrivateField<NTileButton>(popup, "_btnAutoOff");
                    var cmbDts = GetPrivateField<NComboBox>(popup, "_cmbDts");

                    Assert.True(engine.IsWmiRgbKeyboard);
                    Assert.False(btnRgbLevel.Visible);
                    Assert.True(lblBrightness.Visible);
                    Assert.Equal("Brightness", lblBrightness.Text);
                    Assert.Equal(NTheme.Current.TextSecondary, lblBrightness.ForeColor);
                    Assert.Equal(5, steps.Length);
                    Assert.Equal(new[] { "0%", "25", "50", "75", "100" }, steps.Select(b => b.Text).ToArray());

                    // Row A1 non-overlapping and expanded cleanly inside _secKbdAudio
                    Assert.True(cmbEffect.Right <= btnColor.Left);
                    Assert.True(btnColor.Right <= btnPerZone.Left);
                    Assert.True(btnPerZone.Right <= secKbdAudio.Width);

                    // Row A1b quick steps non-overlapping, below Row A1, above Row A3 Auto-Off
                    for (int i = 0; i < steps.Length; i++)
                    {
                        Assert.True(steps[i].Visible);
                        Assert.True(steps[i].Enabled);
                        Assert.True(steps[i].Top >= cmbEffect.Bottom);
                        Assert.True(steps[i].Bottom <= btnAutoOff.Top);
                        Assert.True(steps[i].Right <= secKbdAudio.Width);
                        if (i > 0)
                            Assert.True(steps[i - 1].Right <= steps[i].Left, $"Quick step {i - 1} overlaps {i}.");
                    }
                    Assert.True(steps[4].Active); // Initial RgbBrightness == 100
                    AssertVisibleSectionsStackedWithoutOverlapOrClipping(popup);

                    // Enable distinct 4-zone Static colors, then click quick brightness steps -> preserves all 4 zone colors!
                    var distinctColors = new[]
                    {
                        Color.FromArgb(0xE5, 0x1A, 0x2E),
                        Color.FromArgb(0xFF, 0x6B, 0x00),
                        Color.FromArgb(0x06, 0xB4, 0x8A),
                        Color.FromArgb(0x00, 0xA8, 0xFF)
                    };
                    for (int i = 0; i < 4; i++)
                        engine.SetRgbZoneColor(i, distinctColors[i], 100);

                    // Row A2 zones sit cleanly below Row A1b quick steps and above Auto-Off / DTS
                    Assert.True(zoneBtns[0].Visible);
                    Assert.True(zoneBtns[0].Top >= steps[0].Bottom);
                    Assert.True(zoneBtns[0].Bottom <= btnAutoOff.Top);
                    Assert.True(btnAutoOff.Bottom <= cmbDts.Top);
                    Assert.True(cmbDts.Bottom <= secKbdAudio.Height);
                    AssertVisibleSectionsStackedWithoutOverlapOrClipping(popup);

                    // Click 50 -> 0% -> 75 -> 25
                    int[] clickIndices = { 2, 0, 3, 1 };
                    int[] expectedLevels = { 50, 0, 75, 25 };
                    for (int k = 0; k < clickIndices.Length; k++)
                    {
                        InvokeTileClick(steps[clickIndices[k]]);
                        Assert.Equal(expectedLevels[k], engine.RgbBrightness);
                        Assert.True(engine.RgbPerZoneMode);
                        Assert.Equal(distinctColors, engine.CurrentRgbZoneColors);
                        for (int j = 0; j < steps.Length; j++)
                            Assert.Equal(j == clickIndices[k], steps[j].Active);
                    }

                    // Russian localization updates label cleanly
                    Loc.SetCaptureOverride(Loc.Russian);
                    popup.ApplyLocalization();
                    Assert.Equal("Яркость", lblBrightness.Text);

                    // When RgbEffectsWritable == false, quick steps hide and _btnRgbLevel becomes visible (disabled)
                    var effectsWritableProp = typeof(NHelperEngine).GetProperty(
                        nameof(NHelperEngine.RgbEffectsWritable),
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    Assert.NotNull(effectsWritableProp);
                    effectsWritableProp!.SetValue(engine, false);
                    popup.RefreshFromEngine();
                    Assert.False(lblBrightness.Visible);
                    Assert.All(steps, b => { Assert.False(b.Visible); Assert.False(b.Enabled); });
                    Assert.True(btnRgbLevel.Visible);
                    Assert.False(btnRgbLevel.Enabled);
                    AssertVisibleSectionsStackedWithoutOverlapOrClipping(popup);
                }

                // 2) LightingHID RGB (PredatorBlue, IsWmiRgbKeyboard == false): quick steps stay hidden, _btnRgbLevel visible
                using (var predator = new NHelperEngine(previewMode: true, PreviewHardwareProfile.PredatorBlue))
                using (var popupPred = new MainPopupForm(predator, () => { }, () => { }, () => { }, () => false))
                {
                    ShowOffscreen(popupPred);
                    Assert.True(predator.IsRgbKeyboard);
                    Assert.False(predator.IsWmiRgbKeyboard);

                    var btnRgbLevel = GetPrivateField<NTileButton>(popupPred, "_btnRgbLevel");
                    var lblBrightness = GetPrivateField<Label>(popupPred, "_lblRgbBrightness");
                    var steps = GetPrivateField<NTileButton[]>(popupPred, "_rgbBrightnessSteps");

                    Assert.True(btnRgbLevel.Visible);
                    Assert.False(lblBrightness.Visible);
                    Assert.All(steps, b => { Assert.False(b.Visible); Assert.False(b.Enabled); });
                    AssertVisibleSectionsStackedWithoutOverlapOrClipping(popupPred);
                }
            });
        }
        finally
        {
            NTheme.SetCaptureOverride(null);
            Loc.SetCaptureOverride(null);
        }
    }

    [Theory]
    [InlineData(-5, 0)]
    [InlineData(0, 0)]
    [InlineData(12, 0)]
    [InlineData(13, 25)]
    [InlineData(37, 25)]
    [InlineData(38, 50)]
    [InlineData(60, 50)]
    [InlineData(63, 75)]
    [InlineData(87, 75)]
    [InlineData(88, 100)]
    [InlineData(100, 100)]
    [InlineData(125, 100)]
    public void MainPopupForm_NearestRgbQuickStep_SnapsToNearest25PercentStep(int percent, int expected)
    {
        Assert.Equal(expected, MainPopupForm.NearestRgbQuickStep(percent));
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static void RunOnSta(Action action)
    {
        Exception? caught = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                caught = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (caught != null)
            ExceptionDispatchInfo.Capture(caught).Throw();
    }

    private static object? GetPrivateFieldRaw(object instance, string fieldName)
    {
        var field = instance.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        return field!.GetValue(instance);
    }

    private static T GetPrivateField<T>(object instance, string fieldName) where T : class
    {
        return Assert.IsAssignableFrom<T>(GetPrivateFieldRaw(instance, fieldName));
    }

    private static void ShowOffscreen(Form form)
    {
        form.ShowInTaskbar = false;
        form.StartPosition = FormStartPosition.Manual;
        form.Location = new Point(-32000, -32000);
        form.Show();
    }

    private sealed class FakeBacklightWmiTransport : IAcerWmiTransport
    {
        public bool ActionClassPresent { get; set; } = true;
        public Func<uint, ulong?>? ActionReader { get; set; }
        public Func<ulong, bool>? ActionWriter { get; set; }
        public List<uint> ActionReads { get; } = new();
        public List<ulong> ActionWrites { get; } = new();

        public bool IsHardwareSupported() => true;
        public void InvalidateConnections() { }
        public void InvalidateGaming() { }
        public void InvalidateBattery() { }
        public T ExecuteLocked<T>(Func<T> action) => action();
        public bool IsGamingAvailable() => true;
        public bool InvokeGaming(string methodName, ulong input) => false;
        public ulong? InvokeGamingRaw(string methodName, ulong input) => null;
        public bool TryInvokeGamingRaw(string methodName, ulong input, out ulong? output) { output = null; return false; }
        public ulong? ReadGamingMethod(string methodName, uint input, bool logFailure = true) => null;
        public ulong? ReadGamingSensorRaw(uint address) => null;
        public ulong? ReadGamingScalar(string methodName, ulong input) => null;
        public bool WriteGamingScalar(string methodName, ulong input) => false;
        public bool WriteGamingArray(string methodName, byte[] input) => false;
        public byte[]? ReadGamingArray(string methodName) => null;
        public bool GamingInputIsArray(string methodName) => false;
        public string GamingInputShape(string methodName) => string.Empty;

        public bool TryReadActionFunction(uint input, out ulong value)
        {
            ActionReads.Add(input);
            if (ActionReader != null && ActionReader(input) is { } found)
            {
                value = found;
                return true;
            }
            value = 0;
            return false;
        }

        public bool TryWriteActionFunction(ulong value)
        {
            ActionWrites.Add(value);
            return ActionWriter?.Invoke(value) ?? true;
        }

        public BatteryWriteResult TrySetBatteryHealthControl(byte batteryNo, byte functionMask, byte functionStatus) =>
            new(false, false, null);
        public BatteryCalibrationStatusRaw? GetBatteryHealthControlStatus(byte batteryNo, byte functionQuery) => null;
        public WmiClassInfo ProbeGamingClass() => new(false, null, Array.Empty<string>());
        public WmiClassInfo ProbeBatteryClass() => new(false, null, Array.Empty<string>());
        public bool TryGetClassMethods(string className, out string[] methods) { methods = Array.Empty<string>(); return false; }
        public bool IsActionClassPresent() => ActionClassPresent;
        public string[] GetClassMethods(string className) => Array.Empty<string>();
    }

    private sealed class RegistryValueGuard : IDisposable
    {
        private readonly bool _accessible;
        private readonly Dictionary<string, (bool Exists, object? Value, RegistryValueKind Kind)> _saved = new();

        public RegistryValueGuard(params string[] valueNames)
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(AppIdentity.RegPath, writable: false);
                foreach (var name in valueNames)
                {
                    var val = key?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                    if (val != null && key != null)
                        _saved[name] = (true, val, key.GetValueKind(name));
                    else
                        _saved[name] = (false, null, RegistryValueKind.Unknown);
                }
                _accessible = true;
            }
            catch
            {
                _accessible = false;
            }
        }

        public void Dispose()
        {
            if (!_accessible) return;
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(AppIdentity.RegPath, writable: true);
                if (key == null) return;
                foreach (var (name, state) in _saved)
                {
                    if (state.Exists && state.Value != null)
                        key.SetValue(name, state.Value, state.Kind);
                    else
                        key.DeleteValue(name, throwOnMissingValue: false);
                }
            }
            catch { }
        }
    }
}
