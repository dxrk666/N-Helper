using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NHelper.Diagnostics;
using NHelper.Engine;
using NHelper.Enums;
using NHelper.Hooks;
using NHelper.Managers;
using NHelper.Managers.Acer;
using NHelper.Managers.Lighting;
using Xunit;

namespace NHelper.Tests;

[Collection("AppEventsStatic")]
public class LightingHardeningTests
{
    // -------------------------------------------------------------------------
    // 1. SetKeyboardAutoOff passes null brightness -> preserves live EC level
    // -------------------------------------------------------------------------

    [Fact]
    public void SetKeyboardAutoOff_PassesNullBrightness_PreservesLiveEcLevel()
    {
        using var settingsScope = SettingsManager.UseInMemoryStoreForTest();

        // Simulate live EC HID brightness = 100% (different from engine's cached 50/75%)
        (int Brightness, int TimeoutSeconds)? hidState = (100, 0);
        var hidWrites = new List<(int Brightness, int Timeout)>();
        var backlightService = new AcerKeyboardBacklightService(
            new FakeWmiTransport(),
            sleep: _ => { },
            ecHidReadTimeout: () => hidState,
            ecHidWriteTimeout: (level, seconds) =>
            {
                hidWrites.Add((level, seconds));
                hidState = (level, seconds);
                return true;
            },
            ecHidVersionProvider: () => "0.6");

        var passedBrightnessArgs = new List<int?>();

        using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.IntelNitroRgbRed);
        engine.SkipHostSideEffectsForTest = true;
        engine.GetKeyboardBacklightStateOverrideForTest = () => hidState;
        engine.SetKeyboardAutoOffOverrideForTest = (enable, brightnessArg) =>
        {
            passedBrightnessArgs.Add(brightnessArg);
            return backlightService.SetKeyboardAutoOffDetailed(enable, brightnessArg);
        };

        // Cached KeyboardBrightness in IntelNitroRgbRed preview is 75, NOT 100.
        Assert.Equal(75, engine.KeyboardBrightness);

        Assert.True(engine.SetKeyboardAutoOff(true));
        Assert.Equal(new int?[] { null }, passedBrightnessArgs);
        Assert.Equal(new[] { (100, 30) }, hidWrites);
        Assert.Equal(100, engine.KeyboardBrightness);
        Assert.True(engine.KeyboardAutoOff);

        // Also verify non-step live EC level (e.g. 60%) is preserved verbatim when brightness is null
        hidState = (60, 30);
        Assert.Equal(KeyboardAutoOffWriteStatus.Applied, backlightService.SetKeyboardAutoOffDetailed(false, null, out var observed));
        Assert.Equal((60, 0), hidWrites[^1]);
        Assert.Equal(60, observed);
    }

    // -------------------------------------------------------------------------
    // 2. RestoreBrightness skips write when no brightness key is saved
    // -------------------------------------------------------------------------

    [Fact]
    public void RestoreBrightness_SkipsWrite_WhenNoBrightnessKeySaved()
    {
        using var settingsScope = SettingsManager.UseInMemoryStoreForTest();

        var writes = new List<(int Level, bool ForceNudge)>();
        bool restored = LightingPresetRestorer.RestoreBrightness(
            forceNudge: true,
            setBrightness: (lvl, nudge) =>
            {
                writes.Add((lvl, nudge));
                return true;
            });

        Assert.False(restored);
        Assert.Empty(writes);
        Assert.Null(LightingPresetRestorer.TryResolveSavedBrightnessLevel(-1, -1));

        // Saving legacy KbBrightLevel restores that saved level (not 100%)
        SettingsManager.Save("KbBrightLevel", 50);
        Assert.True(LightingPresetRestorer.RestoreBrightness(
            forceNudge: false,
            setBrightness: (lvl, nudge) =>
            {
                writes.Add((lvl, nudge));
                return true;
            }));
        Assert.Equal(new[] { (50, false) }, writes);

        // Saving primary KeyboardBrightnessPct (even 0%) takes priority over legacy key
        writes.Clear();
        SettingsManager.Save(NHelperEngine.KeyboardBrightnessKey, 0);
        Assert.True(LightingPresetRestorer.RestoreBrightness(
            forceNudge: true,
            setBrightness: (lvl, nudge) =>
            {
                writes.Add((lvl, nudge));
                return true;
            }));
        Assert.Equal(new[] { (0, true) }, writes);
    }

    // -------------------------------------------------------------------------
    // 3. SchedulePostModeLighting canceled by manual keyboard changes + LastBlinkedMode load
    // -------------------------------------------------------------------------

    [Fact]
    public async Task SchedulePostModeLighting_CanceledByManualKeyboardChange()
    {
        using var settingsScope = SettingsManager.UseInMemoryStoreForTest();
        SettingsManager.Save("LastBlinkedMode", PowerProfile.Performance.ToString());

        using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.IntelNitroRgbRed);
        engine.SkipHostSideEffectsForTest = true;
        engine.LoadSavedPreferencesForTest();

        // Startup LoadSavedPreferences loaded LastBlinkedMode so same mode does not re-flash
        Assert.Equal(PowerProfile.Performance, engine.LastBlinkedModeForTest);

        int reapplyCalls = 0;
        int flashCalls = 0;
        engine.ReapplySavedPresetOverrideForTest = _ => Interlocked.Increment(ref reapplyCalls);
        engine.FlashForModeOverrideForTest = _ => Interlocked.Increment(ref flashCalls);
        engine.PostModeLightingDelayMsForTest = 250;

        // 1) SetKeyboardBrightness cancels pending post-mode reapply
        engine.SchedulePostModeLightingForTest(PowerProfile.Performance);
        var task1 = engine.PendingPostModeLightingTaskForTest!;
        engine.SetKeyboardBrightness(25);
        await task1.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, Volatile.Read(ref reapplyCalls));
        Assert.Equal(0, Volatile.Read(ref flashCalls)); // same as loaded LastBlinkedMode

        // 2) SetRgbKeyboard cancels pending post-mode reapply
        engine.SchedulePostModeLightingForTest(PowerProfile.Performance);
        var task2 = engine.PendingPostModeLightingTaskForTest!;
        engine.SetRgbKeyboard(KeyboardEffect.Breathing, Color.Cyan, 75);
        await task2.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, Volatile.Read(ref reapplyCalls));

        // 3) SetRgbPerZoneMode cancels pending post-mode reapply
        engine.SchedulePostModeLightingForTest(PowerProfile.Performance);
        var task3 = engine.PendingPostModeLightingTaskForTest!;
        engine.SetRgbPerZoneMode(true);
        await task3.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, Volatile.Read(ref reapplyCalls));

        // 4) SetRgbZoneColor cancels pending post-mode reapply
        engine.SchedulePostModeLightingForTest(PowerProfile.Performance);
        var task4 = engine.PendingPostModeLightingTaskForTest!;
        engine.SetRgbZoneColor(0, Color.Lime, 80);
        await task4.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, Volatile.Read(ref reapplyCalls));

        // 5) Without manual cancellation, post-mode reapply DOES run
        engine.PostModeLightingDelayMsForTest = 20;
        engine.SchedulePostModeLightingForTest(PowerProfile.Performance);
        await engine.PendingPostModeLightingTaskForTest!.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, Volatile.Read(ref reapplyCalls));
    }

    // -------------------------------------------------------------------------
    // 4. WmiKeyboard.Record official footer [8]=0x03, [9]=0x01, [10..15]=0 and zero Wave flag
    // -------------------------------------------------------------------------

    [Fact]
    public void WmiKeyboard_Record_UsesOfficialFooterAndZeroWaveFlag()
    {
        var color = new KeyboardColor(0x12, 0x34, 0x56);

        var waveRight = WmiKeyboard.Record(KeyboardEffect.Wave, brightness: 80, speed: 5, leftwards: false, color);
        Assert.Equal(16, waveRight.Length);
        Assert.Equal((byte)3, waveRight[0]);   // Wave
        Assert.Equal((byte)5, waveRight[1]);   // speed
        Assert.Equal((byte)80, waveRight[2]);  // brightness
        Assert.Equal((byte)0, waveRight[3]);   // reserved == 0 (never 0x08!)
        Assert.Equal((byte)1, waveRight[4]);   // right
        Assert.Equal((byte)0, waveRight[5]);   // Wave carries no RGB
        Assert.Equal((byte)0, waveRight[6]);
        Assert.Equal((byte)0, waveRight[7]);
        Assert.Equal((byte)0x03, waveRight[8]);
        Assert.Equal((byte)0x01, waveRight[9]);
        for (int i = 10; i < 16; i++)
            Assert.Equal((byte)0x00, waveRight[i]);

        var waveLeft = WmiKeyboard.Record(KeyboardEffect.Wave, brightness: 50, speed: 7, leftwards: true, color);
        Assert.Equal((byte)0, waveLeft[3]);
        Assert.Equal((byte)2, waveLeft[4]);    // left
        Assert.Equal((byte)0x03, waveLeft[8]);
        Assert.Equal((byte)0x01, waveLeft[9]);

        var effects = new[]
        {
            KeyboardEffect.Static,
            KeyboardEffect.Breathing,
            KeyboardEffect.Neon,
            KeyboardEffect.Shifting,
            KeyboardEffect.Zoom
        };

        foreach (var eff in effects)
        {
            var rec = WmiKeyboard.Record(eff, brightness: 65, speed: 4, leftwards: false, color);
            Assert.Equal(16, rec.Length);
            Assert.Equal((byte)0, rec[3]);
            Assert.Equal((byte)0x03, rec[8]);
            Assert.Equal((byte)0x01, rec[9]);
            for (int i = 10; i < 16; i++)
                Assert.Equal((byte)0x00, rec[i]);
        }

        // Breathing preserves RGB in [5..7]
        var breathing = WmiKeyboard.Record(KeyboardEffect.Breathing, brightness: 100, speed: 5, leftwards: false, color);
        Assert.Equal((byte)0x12, breathing[5]);
        Assert.Equal((byte)0x34, breathing[6]);
        Assert.Equal((byte)0x56, breathing[7]);
    }

    // -------------------------------------------------------------------------
    // 5. WmiKeyboard.SetZoneColors writes SetGamingLED array (12B / 16B) BEFORE Backlight + 30ms per zone
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData((byte)0x56, 12)] // SMBIOS 2.86 -> 12-byte LED array
    [InlineData((byte)0x5B, 16)] // SMBIOS 2.91 -> 16-byte LED array
    [InlineData((byte)0x53, 8)]  // SMBIOS 2.83 -> 8-byte LED array (when WMI accepts array)
    public void WmiKeyboard_SetZoneColors_WritesLedArrayBeforeBacklight_AndSleepsPerZone(
        byte smbiosMinor,
        int expectedLedLength)
    {
        var smbios = new AcerSmbios(
            GamingMajor: 2,
            GamingMinor: smbiosMinor,
            GamingRecords: new[]
            {
                new AcerSmbiosRecord((byte)AcerGamingRecord.KeyboardColor, 2),
                new AcerSmbiosRecord((byte)AcerGamingRecord.KeyboardType, 4)
            },
            HotkeyFunctions: Array.Empty<AcerHotkeyRecord>());
        Assert.Equal(expectedLedLength, smbios.LedArrayLength);

        var caps = CreateCaps(smbios);
        using var capsScope = AcerCapabilitiesProvider.OverrideCachedForTests(caps);

        var events = new List<string>();
        byte[]? capturedLedPayload = null;

        WmiKeyboard.ResetProbeStateForTest();
        WmiKeyboard.IsHardwareSupportedOverride = () => true;
        WmiKeyboard.ReadGamingScalarOverride = (method, _) =>
            method == AcerWmiProtocol.GetGamingRgbKb ? 0x00112233_00UL : null;
        WmiKeyboard.GamingInputIsArrayOverride = _ => true;
        WmiKeyboard.ReadGamingArrayOverride = _ => null;
        WmiKeyboard.WriteGamingArrayOverride = (method, payload) =>
        {
            events.Add($"array:{method}:{payload.Length}");
            if (method == AcerWmiProtocol.SetGamingLED)
                capturedLedPayload = payload.ToArray();
            return true;
        };
        WmiKeyboard.WriteGamingScalarOverride = (method, payload) =>
        {
            events.Add($"scalar:{method}:0x{(payload & 0x0Fu):X}");
            return true;
        };
        WmiKeyboard.SleepOverride = ms => events.Add($"sleep:{ms}");

        try
        {
            // Zone 2 is black (#000000), zones 1, 3, 4 are lit -> zoneMask = 0b1101 = 0x0D
            var colors = new[]
            {
                new KeyboardColor(0xFF, 0x00, 0x00),
                new KeyboardColor(0x00, 0x00, 0x00),
                new KeyboardColor(0x00, 0xFF, 0x00),
                new KeyboardColor(0x00, 0x00, 0xFF)
            };

            Assert.True(WmiKeyboard.SetZoneColors(colors, brightness: 80));

            Assert.NotNull(capturedLedPayload);
            Assert.Equal(expectedLedLength, capturedLedPayload!.Length);
            Assert.Equal((byte)0x08, capturedLedPayload[0]);
            Assert.Equal((byte)0x0D, capturedLedPayload[5]);
            for (int i = 1; i < capturedLedPayload.Length; i++)
            {
                if (i == 5) continue;
                Assert.Equal((byte)0x00, capturedLedPayload[i]);
            }

            // Exact call order & 30 ms sleeps:
            // Modern (>= 2.86): SetGamingLED -> sleep 30 -> SetGamingKBBacklight -> sleep 30 -> 4x (SetGamingRgbKb -> sleep 30)
            // Legacy 3.1 (< 2.86): SetGamingKBBacklight -> sleep 30 -> SetGamingLED -> sleep 30 -> 4x (SetGamingRgbKb -> sleep 30)
            var expectedOrder = smbiosMinor < 0x56
                ? new[]
                {
                    $"array:{AcerWmiProtocol.SetGamingKBBacklight}:16",
                    "sleep:30",
                    $"array:{AcerWmiProtocol.SetGamingLED}:{expectedLedLength}",
                    "sleep:30",
                    $"scalar:{AcerWmiProtocol.SetGamingRgbKb}:0x1",
                    "sleep:30",
                    $"scalar:{AcerWmiProtocol.SetGamingRgbKb}:0x2",
                    "sleep:30",
                    $"scalar:{AcerWmiProtocol.SetGamingRgbKb}:0x4",
                    "sleep:30",
                    $"scalar:{AcerWmiProtocol.SetGamingRgbKb}:0x8",
                    "sleep:30"
                }
                : new[]
                {
                    $"array:{AcerWmiProtocol.SetGamingLED}:{expectedLedLength}",
                    "sleep:30",
                    $"array:{AcerWmiProtocol.SetGamingKBBacklight}:16",
                    "sleep:30",
                    $"scalar:{AcerWmiProtocol.SetGamingRgbKb}:0x1",
                    "sleep:30",
                    $"scalar:{AcerWmiProtocol.SetGamingRgbKb}:0x2",
                    "sleep:30",
                    $"scalar:{AcerWmiProtocol.SetGamingRgbKb}:0x4",
                    "sleep:30",
                    $"scalar:{AcerWmiProtocol.SetGamingRgbKb}:0x8",
                    "sleep:30"
                };
            Assert.Equal(expectedOrder, events);

            // High-FPS streaming (settleMs: 0) with unchanged record/mask skips per-zone sleeps
            events.Clear();
            Assert.True(WmiKeyboard.SetZoneColors(colors, brightness: 80, force: false, settleMs: 0));
            Assert.Equal(
                new[]
                {
                    $"scalar:{AcerWmiProtocol.SetGamingRgbKb}:0x1",
                    $"scalar:{AcerWmiProtocol.SetGamingRgbKb}:0x2",
                    $"scalar:{AcerWmiProtocol.SetGamingRgbKb}:0x4",
                    $"scalar:{AcerWmiProtocol.SetGamingRgbKb}:0x8"
                },
                events);
        }
        finally
        {
            ResetWmiKeyboardOverrides();
        }
    }

    // -------------------------------------------------------------------------
    // 6. WmiKeyboard.Probe rejects non-zero status byte from GetGamingRgbKb(1)
    // -------------------------------------------------------------------------

    [Fact]
    public void WmiKeyboard_Probe_RejectsNonZeroStatusByte()
    {
        var smbios = new AcerSmbios(
            GamingMajor: 2,
            GamingMinor: 0x56,
            GamingRecords: new[]
            {
                new AcerSmbiosRecord((byte)AcerGamingRecord.KeyboardColor, 2),
                new AcerSmbiosRecord((byte)AcerGamingRecord.KeyboardType, 4)
            },
            HotkeyFunctions: Array.Empty<AcerHotkeyRecord>());

        using var capsScope = AcerCapabilitiesProvider.OverrideCachedForTests(CreateCaps(smbios));

        try
        {
            WmiKeyboard.IsHardwareSupportedOverride = () => true;
            WmiKeyboard.GamingInputIsArrayOverride = _ => true;
            WmiKeyboard.ReadGamingArrayOverride = _ => null;

            foreach (ulong badAnswer in new[] { 0x00FF8040_01UL, 0x00FF8040_E5UL, 0x00000000_FFUL })
            {
                WmiKeyboard.ResetProbeStateForTest();
                WmiKeyboard.ReadGamingScalarOverride = (_, _) => badAnswer;
                Assert.False(WmiKeyboard.IsAvailable());
            }

            // Valid zero status byte succeeds
            WmiKeyboard.ResetProbeStateForTest();
            WmiKeyboard.ReadGamingScalarOverride = (_, _) => 0x00FF8040_00UL;
            Assert.True(WmiKeyboard.IsAvailable());
        }
        finally
        {
            ResetWmiKeyboardOverrides();
        }
    }

    // -------------------------------------------------------------------------
    // 7. AcerKeyboard BlinkPacket uses brightness=100, dir=0, full zoneMask + SetZoneColors semantics
    // -------------------------------------------------------------------------

    [Fact]
    public void AcerKeyboard_BlinkPacket_UsesFullBrightnessZeroDirAndZoneMask()
    {
        var modeColor = new KeyboardColor(0x00, 0xAE, 0xC7);

        // 4 zones, standard 11-byte report
        var pkt4 = AcerKeyboard.BuildBlinkPacket(modeColor, zoneCount: 4, reportLength: 11);
        Assert.Equal(11, pkt4.Length);
        Assert.Equal((byte)0xA4, pkt4[0]);
        Assert.Equal((byte)0x21, pkt4[1]);
        Assert.Equal((byte)KeyboardEffect.OperatingMode, pkt4[2]); // 0x06
        Assert.Equal((byte)100, pkt4[3]);                          // full brightness (0x64)
        Assert.Equal((byte)0, pkt4[4]);                            // speed = 0
        Assert.Equal((byte)0, pkt4[5]);                            // direction = 0
        Assert.Equal((byte)0x00, pkt4[6]);
        Assert.Equal((byte)0xAE, pkt4[7]);
        Assert.Equal((byte)0xC7, pkt4[8]);
        Assert.Equal((byte)0x0F, pkt4[9]);                         // (1<<4)-1 LE low
        Assert.Equal((byte)0x00, pkt4[10]);                        // (1<<4)-1 LE high

        // 3 zones, 16-byte report buffer
        var pkt3 = AcerKeyboard.BuildBlinkPacket(modeColor, zoneCount: 3, reportLength: 16);
        Assert.Equal(16, pkt3.Length);
        Assert.Equal((byte)0x07, pkt3[9]);
        Assert.Equal((byte)0x00, pkt3[10]);

        // 12 zones, 64-byte report buffer -> 0x0FFF little-endian
        var pkt12 = AcerKeyboard.BuildBlinkPacket(modeColor, zoneCount: 12, reportLength: 64);
        Assert.Equal(64, pkt12.Length);
        Assert.Equal((byte)0xFF, pkt12[9]);
        Assert.Equal((byte)0x0F, pkt12[10]);

        // Verify FlashForMode sync pause constant is 1550 ms
        Assert.Equal(1550, AcerKeyboardBacklightService.ModeFlashSyncPauseMs);

        // Verify Report 0xA1 parsing (0x21 keyboard + 0x83 lid)
        Assert.Equal((true, true), AcerKeyboard.ParseDeviceAttributeReport(new byte[] { 0xA1, 0x02, 0x21, 0x83 }));
        Assert.Equal((true, false), AcerKeyboard.ParseDeviceAttributeReport(new byte[] { 0xA1, 0x01, 0x21, 0x83 }));
        Assert.Equal((false, true), AcerKeyboard.ParseDeviceAttributeReport(new byte[] { 0xA1, 0x01, 0x83 }));

        // Verify SetZoneColors uses direction=0, 20ms per-zone delay, and AND aggregation
        var sentPackets = new List<byte[]>();
        var sleeps = new List<int>();
        AcerKeyboard.CachedDeviceOverrideForTest = new AcerKeyboard.CachedDeviceInfo(
            Path: "test-hid", VendorId: 0x1234, ProductId: 0x5678, ReportLength: 16, ZoneCount: 3, HasLidDevice: false);
        AcerKeyboard.SleepOverride = ms => sleeps.Add(ms);
        AcerKeyboard.SendFeatureOverrideForTest = packet =>
        {
            sentPackets.Add(packet.ToArray());
            return true;
        };

        try
        {
            var colors = new[]
            {
                new KeyboardColor(0xFF, 0x00, 0x00),
                new KeyboardColor(0x00, 0xFF, 0x00),
                new KeyboardColor(0x00, 0x00, 0xFF)
            };

            Assert.True(AcerKeyboard.SetZoneColors(colors, brightness: 80));
            Assert.Equal(3, sentPackets.Count);
            Assert.All(sentPackets, p =>
            {
                Assert.Equal(16, p.Length);
                Assert.Equal((byte)0, p[5]); // direction = 0
            });
            Assert.Equal((byte)0x01, sentPackets[0][9]);
            Assert.Equal((byte)0x02, sentPackets[1][9]);
            Assert.Equal((byte)0x04, sentPackets[2][9]);
            Assert.Equal(new[] { 20, 20, 20 }, sleeps);

            // Partial failure (zone 2 fails) must return false (allOk &= ..., not |=)
            int callIndex = 0;
            AcerKeyboard.SendFeatureOverrideForTest = _ => ++callIndex != 2;
            Assert.False(AcerKeyboard.SetZoneColors(colors, brightness: 80, interZoneDelayMs: 0));

            // Empty colors list returns false
            Assert.False(AcerKeyboard.SetZoneColors(Array.Empty<KeyboardColor>(), brightness: 80, interZoneDelayMs: 0));
        }
        finally
        {
            AcerKeyboard.CachedDeviceOverrideForTest = null;
            AcerKeyboard.SendFeatureOverrideForTest = null;
            AcerKeyboard.SleepOverride = null;
            AcerKeyboard.InvalidateCache();
        }
    }

    // -------------------------------------------------------------------------
    // 8. AcerKeyboard effect map preserves legacy names and supports extended codes 12..15
    // -------------------------------------------------------------------------

    [Fact]
    public void AcerKeyboard_EffectMap_PreservesLegacyAliasesAndSupportsExtendedCodes()
    {
        // Exact wire codes
        Assert.Equal((byte)8, (byte)KeyboardEffect.Shifting);
        Assert.Equal((byte)10, (byte)KeyboardEffect.Meteor);
        Assert.Equal((byte)11, (byte)KeyboardEffect.Twinkling);
        Assert.Equal((byte)12, (byte)KeyboardEffect.Combo);
        Assert.Equal((byte)13, (byte)KeyboardEffect.Ripple);
        Assert.Equal((byte)14, (byte)KeyboardEffect.Snake);
        Assert.Equal((byte)15, (byte)KeyboardEffect.Disco);

        // Legacy saved config names remain valid
        Assert.Equal(KeyboardEffect.Shifting, AcerKeyboard.ParseEffect("Shifting"));
        Assert.Equal(KeyboardEffect.Meteor, AcerKeyboard.ParseEffect("Meteor"));
        Assert.Equal(KeyboardEffect.Twinkling, AcerKeyboard.ParseEffect("Twinkling"));
        Assert.Equal(KeyboardEffect.Breathing, AcerKeyboard.ParseEffect("breathing"));
        Assert.Equal(KeyboardEffect.Neon, AcerKeyboard.ParseEffect("Neon"));
        Assert.Equal(KeyboardEffect.Wave, AcerKeyboard.ParseEffect("Wave"));
        Assert.Equal(KeyboardEffect.Zoom, AcerKeyboard.ParseEffect("Zoom"));
        Assert.Equal(KeyboardEffect.Static, AcerKeyboard.ParseEffect(null));
        Assert.Equal(KeyboardEffect.Static, AcerKeyboard.ParseEffect("UnknownEffect"));

        // Extended names map to their real wire codes 12..15
        Assert.Equal(KeyboardEffect.Combo, AcerKeyboard.ParseEffect("Combo"));
        Assert.Equal(KeyboardEffect.Ripple, AcerKeyboard.ParseEffect("Ripple"));
        Assert.Equal(KeyboardEffect.Snake, AcerKeyboard.ParseEffect("Snake"));
        Assert.Equal(KeyboardEffect.Disco, AcerKeyboard.ParseEffect("Disco"));

        // Every code 8/10/11/12/13/14/15 encodes into packet[2] accurately
        var expectedCodes = new (KeyboardEffect Effect, byte WireCode)[]
        {
            (KeyboardEffect.Shifting, 8),
            (KeyboardEffect.Meteor, 10),
            (KeyboardEffect.Twinkling, 11),
            (KeyboardEffect.Combo, 12),
            (KeyboardEffect.Ripple, 13),
            (KeyboardEffect.Snake, 14),
            (KeyboardEffect.Disco, 15)
        };

        foreach (var (effect, wireCode) in expectedCodes)
        {
            Assert.Equal(effect, AcerKeyboard.ParseEffect(effect.ToString()));
            var pkt = AcerKeyboard.BuildEffectPacket(effect, brightness: 75, speed: 5, leftwards: false, KeyboardColor.White);
            Assert.Equal(wireCode, pkt[2]);
        }

        // WMI 4-zone only supports Static + Breathing..Zoom (0..5), rejecting extended ENEK codes
        Assert.True(WmiKeyboard.SupportsEffect(KeyboardEffect.Shifting));
        Assert.False(WmiKeyboard.SupportsEffect(KeyboardEffect.Combo));
        Assert.False(WmiKeyboard.SupportsEffect(KeyboardEffect.Ripple));
        Assert.False(WmiKeyboard.SupportsEffect(KeyboardEffect.Snake));
        Assert.False(WmiKeyboard.SupportsEffect(KeyboardEffect.Disco));
    }

    // -------------------------------------------------------------------------
    // 9. HandleResume invalidates WmiKeyboard cache & skips RGB when Windows Dynamic Lighting enabled
    // -------------------------------------------------------------------------

    [Fact]
    public async Task HandleResume_InvalidatesWmiRecordCache_AndSkipsRgbWhenDynamicLightingEnabled()
    {
        using var settingsScope = SettingsManager.UseInMemoryStoreForTest();

        var wmiRecordWrites = 0;
        WmiKeyboard.ResetProbeStateForTest();
        WmiKeyboard.SleepOverride = _ => { };
        WmiKeyboard.WriteGamingArrayOverride = (_, _) =>
        {
            wmiRecordWrites++;
            return true;
        };

        try
        {
            var color = new KeyboardColor(0xFF, 0x6B, 0x00);

            // Seed WmiKeyboard._writtenRecord cache and confirm dedup is active
            Assert.True(WmiKeyboard.WriteRecordForTest(KeyboardEffect.Breathing, 75, 5, leftwards: false, color));
            Assert.Equal(1, wmiRecordWrites);
            Assert.True(WmiKeyboard.HasCachedRecordForTest);
            Assert.True(WmiKeyboard.WriteRecordForTest(KeyboardEffect.Breathing, 75, 5, leftwards: false, color));
            Assert.Equal(1, wmiRecordWrites); // deduped

            int resumeRgbRestores = 0;
            int manualEffectWrites = 0;
            int manualZoneWrites = 0;

            using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.IntelNitroRgbRed);
            engine.SkipHostSideEffectsForTest = true;
            engine.SetPowerModeOverrideForTest = _ => Task.CompletedTask;
            engine.SetFansWithSettleOverrideForTest = (_, _, _) => Task.FromResult(true);
            engine.ClampModeOverrideForTest = (p, _) => p;
            engine.RestoreLightingOnResumeOverrideForTest = _ => resumeRgbRestores++;
            engine.SetRgbEffectOverrideForTest = (_, _, _, _, _) =>
            {
                manualEffectWrites++;
                return true;
            };
            engine.SetRgbZoneColorsOverrideForTest = (_, _) =>
            {
                manualZoneWrites++;
                return true;
            };

            // Case A: Windows 11 Dynamic Lighting ENABLED -> cache invalidated, auto-restore SKIPPED, manual still works
            using (WindowsDynamicLighting.OverrideForTest(true))
            {
                await engine.HandleResumeForTestAsync();

                Assert.False(WmiKeyboard.HasCachedRecordForTest);
                Assert.False(AcerKeyboard.IsCachePopulatedForTest);
                Assert.Equal(0, resumeRgbRestores);

                // Next identical WMI write is no longer deduped because resume invalidated the cache
                Assert.True(WmiKeyboard.WriteRecordForTest(KeyboardEffect.Breathing, 75, 5, leftwards: false, color));
                Assert.Equal(2, wmiRecordWrites);

                // Manual user calls MUST NOT be blocked by Windows Dynamic Lighting
                Assert.True(engine.SetRgbKeyboard(KeyboardEffect.Breathing, Color.Orange, 100));
                Assert.Equal(1, manualEffectWrites);
                Assert.True(engine.SetRgbZoneColor(0, Color.Cyan, 80));
                Assert.Equal(1, manualZoneWrites);
            }

            // Case B: Windows 11 Dynamic Lighting DISABLED -> cache invalidated AND auto-restore EXECUTES
            Assert.True(WmiKeyboard.HasCachedRecordForTest);
            using (WindowsDynamicLighting.OverrideForTest(false))
            {
                await engine.HandleResumeForTestAsync();

                Assert.False(WmiKeyboard.HasCachedRecordForTest);
                Assert.Equal(1, resumeRgbRestores);
            }

            // Case B2: Single-color (non-RGB) laptop MUST NOT skip resume restore even when Windows Dynamic Lighting is active
            int singleColorResumeRestores = 0;
            using (var singleColorEngine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange))
            using (WindowsDynamicLighting.OverrideForTest(true))
            {
                singleColorEngine.SkipHostSideEffectsForTest = true;
                singleColorEngine.SetPowerModeOverrideForTest = _ => Task.CompletedTask;
                singleColorEngine.SetFansWithSettleOverrideForTest = (_, _, _) => Task.FromResult(true);
                singleColorEngine.ClampModeOverrideForTest = (p, _) => p;
                singleColorEngine.RestoreLightingOnResumeOverrideForTest = _ => singleColorResumeRestores++;

                Assert.False(singleColorEngine.IsRgbKeyboard);
                await singleColorEngine.HandleResumeForTestAsync();
                Assert.Equal(1, singleColorResumeRestores);
            }

            // Case C: EC HID timer resync after LightingHID restore (>= 0.6 resyncs, < 0.6 skips)
            var resyncWrites = new List<(int Brightness, int Timeout)>();
            var resyncSleeps = new List<int>();
            int readAttempts = 0;
            var service06 = new AcerKeyboardBacklightService(
                new FakeWmiTransport(),
                sleep: ms => resyncSleeps.Add(ms),
                ecHidReadTimeout: () => ++readAttempts < 2 ? null : (50, 30),
                ecHidWriteTimeout: (b, t) => { resyncWrites.Add((b, t)); return true; },
                ecHidVersionProvider: () => "0.6");

            Assert.True(service06.ResyncEcHidBacklightTimer(activeBrightness: 85));
            Assert.Equal(new[] { 5 }, resyncSleeps);
            Assert.Equal(new[] { (85, 30) }, resyncWrites);

            var service05 = new AcerKeyboardBacklightService(
                new FakeWmiTransport(),
                sleep: _ => { },
                ecHidReadTimeout: () => (50, 30),
                ecHidWriteTimeout: (b, t) => { resyncWrites.Add((b, t)); return true; },
                ecHidVersionProvider: () => "0.5");
            Assert.False(service05.ResyncEcHidBacklightTimer(activeBrightness: 85));
            Assert.Single(resyncWrites);
        }
        finally
        {
            ResetWmiKeyboardOverrides();
        }
    }

    // -------------------------------------------------------------------------
    // 10. NitroKeyHook parses Raw Input 0x88 backlight brightness & 30s auto-off reports
    // -------------------------------------------------------------------------

    [Fact]
    public void NitroKeyHook_ParsesBacklightBrightnessAnd30sRawHidReports()
    {
        // Backlight Fn reports (3-byte with leading report ID and 2-byte bare)
        Assert.Equal(AcerRawHidEventKind.BacklightBrightnessUp, NitroKeyHook.ParseAcerGamingHidReport(new byte[] { 0x04, 0x7C, 0xFF }));
        Assert.Equal(AcerRawHidEventKind.BacklightBrightnessUp, NitroKeyHook.ParseAcerGamingHidReport(new byte[] { 0x00, 0x7C, 0xFF }));
        Assert.Equal(AcerRawHidEventKind.BacklightBrightnessUp, NitroKeyHook.ParseAcerGamingHidReport(new byte[] { 0x7C, 0xFF }));

        Assert.Equal(AcerRawHidEventKind.BacklightBrightnessDown, NitroKeyHook.ParseAcerGamingHidReport(new byte[] { 0x04, 0x7D, 0xFF }));
        Assert.Equal(AcerRawHidEventKind.BacklightBrightnessDown, NitroKeyHook.ParseAcerGamingHidReport(new byte[] { 0x7D, 0xFF }));

        Assert.Equal(AcerRawHidEventKind.BacklightAutoOffDisabled, NitroKeyHook.ParseAcerGamingHidReport(new byte[] { 0x04, 0x89, 0xFF }));
        Assert.Equal(AcerRawHidEventKind.BacklightAutoOffDisabled, NitroKeyHook.ParseAcerGamingHidReport(new byte[] { 0x89, 0xFF }));

        Assert.Equal(AcerRawHidEventKind.BacklightAutoOffEnabled, NitroKeyHook.ParseAcerGamingHidReport(new byte[] { 0x04, 0x8A, 0xFF }));
        Assert.Equal(AcerRawHidEventKind.BacklightAutoOffEnabled, NitroKeyHook.ParseAcerGamingHidReport(new byte[] { 0x8A, 0xFF }));

        // Zero false positives on existing Nitro (0x81 0xFF) and Mode (0x04 0x85 0xFF) reports
        Assert.Equal(AcerRawHidEventKind.NitroKey, NitroKeyHook.ParseAcerGamingHidReport(new byte[] { 0x04, 0x81, 0xFF }));
        Assert.Equal(AcerRawHidEventKind.NitroKey, NitroKeyHook.ParseAcerGamingHidReport(new byte[] { 0x00, 0x81, 0xFF }));
        Assert.Equal(AcerRawHidEventKind.ModeKey, NitroKeyHook.ParseAcerGamingHidReport(new byte[] { 0x04, 0x85, 0xFF }));

        // Unrecognized / malformed payloads return None
        Assert.Equal(AcerRawHidEventKind.None, NitroKeyHook.ParseAcerGamingHidReport(new byte[] { 0x03, 0x85, 0xFF }));
        Assert.Equal(AcerRawHidEventKind.None, NitroKeyHook.ParseAcerGamingHidReport(new byte[] { 0x04, 0x7C, 0x00 }));
        Assert.Equal(AcerRawHidEventKind.None, NitroKeyHook.ParseAcerGamingHidReport(new byte[] { 0x04, 0x7D, 0xFE }));
        Assert.Equal(AcerRawHidEventKind.None, NitroKeyHook.ParseAcerGamingHidReport(new byte[] { 0x04, 0x00, 0xFF }));
        Assert.Equal(AcerRawHidEventKind.None, NitroKeyHook.ParseAcerGamingHidReport(new byte[] { 0x7C }));
        Assert.Equal(AcerRawHidEventKind.None, NitroKeyHook.ParseAcerGamingHidReport(ReadOnlySpan<byte>.Empty));

        // Verify read-only backlight sync updates cached state without writing back to hardware
        using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange);
        engine.SkipHostSideEffectsForTest = true;
        int writeAttempts = 0;
        int stateChangedCount = 0;
        engine.StateChanged += () => stateChangedCount++;
        engine.SetKeyboardAutoOffOverrideForTest = (_, _) =>
        {
            writeAttempts++;
            return KeyboardAutoOffWriteStatus.Applied;
        };
        engine.GetKeyboardBacklightStateOverrideForTest = () => (25, 0);

        engine.RefreshBacklightStateReadOnly(nameof(AcerRawHidEventKind.BacklightBrightnessDown));
        Assert.Equal(25, engine.KeyboardBrightness);
        Assert.False(engine.KeyboardAutoOff);
        Assert.Equal(1, stateChangedCount);
        Assert.Equal(0, writeAttempts);

        // Verify Item 6 helpers: model profile brightness levels fallback & EcProbe status byte check
        using var settingsScope = SettingsManager.UseInMemoryStoreForTest();
        var anv15Service = new AcerKeyboardBacklightService(
            new FakeWmiTransport(),
            modelProvider: () => "Nitro ANV15-41");
        Assert.Equal(new[] { 0, 50, 100 }, anv15Service.LoadKeyboardBrightnessLevels());

        var genericService = new AcerKeyboardBacklightService(
            new FakeWmiTransport(),
            modelProvider: () => "Nitro ANV16-41");
        Assert.Equal(new[] { 0, 25, 50, 75, 100 }, genericService.LoadKeyboardBrightnessLevels());

        Assert.Equal((0x86, "smbios"), EcProbe.ResolveAcerHotkeyNumber(smbiosHotkey: 0x86, registryHotkey: 0x84));
        Assert.Equal((0x85, "registry"), EcProbe.ResolveAcerHotkeyNumber(smbiosHotkey: null, registryHotkey: 0x85));
        Assert.Equal((132, "fallback"), EcProbe.ResolveAcerHotkeyNumber(smbiosHotkey: null, registryHotkey: null));

        Assert.Equal(true, EcProbe.DecodeKeyboardAutoOff30s((0x1EUL << 40) | (100UL << 32)));
        Assert.Equal(false, EcProbe.DecodeKeyboardAutoOff30s(100UL << 32));
        Assert.Null(EcProbe.DecodeKeyboardAutoOff30s((0x1EUL << 40) | 0x01UL));
    }

    // -------------------------------------------------------------------------
    // Stage 6 Test #6: WmiKeyboard probe on legacy AN515-57 (write-only 4-zone RGB)
    // -------------------------------------------------------------------------

    [Fact]
    public void WmiKeyboard_Probe_LegacyAN515_57_SucceedsAsWriteOnlyWithoutGetGamingRgbKb()
    {
        try
        {
            // Case A: KeyboardColor == 2, KeyboardType == null (or 5), GetGamingRgbKb absent in MOF
            var smbiosColor2 = new AcerSmbios(
                GamingMajor: 2,
                GamingMinor: 0x53, // 2.83
                GamingRecords: new[]
                {
                    new AcerSmbiosRecord((byte)AcerGamingRecord.KeyboardColor, 2),
                    new AcerSmbiosRecord((byte)AcerGamingRecord.KeyboardType, 5)
                },
                HotkeyFunctions: Array.Empty<AcerHotkeyRecord>(),
                LegacyRgbKeyboard: false);

            var legacyWriteOnlyWmi = new AcerWmiSurface(
                GamingClassPresent: true,
                ActionClassPresent: true,
                GamingMethods: new[]
                {
                    AcerWmiProtocol.SetGamingRgbKb,
                    AcerWmiProtocol.SetGamingKBBacklight,
                    AcerWmiProtocol.SetGamingLED
                },
                SupportedProfiles: Array.Empty<PowerProfile>(),
                ActionFunction: AcerActionFunction.CoolBoost);

            var capsA = new AcerCapabilities("Acer", "Nitro AN515-57", "V1.20", smbiosColor2, legacyWriteOnlyWmi, null, AcerModelProfile.Unknown);
            using (AcerCapabilitiesProvider.OverrideCachedForTests(capsA))
            {
                WmiKeyboard.ResetProbeStateForTest();
                WmiKeyboard.IsHardwareSupportedOverride = () => true;
                WmiKeyboard.GamingInputIsArrayOverride = m => m == AcerWmiProtocol.SetGamingKBBacklight;

                Assert.True(WmiKeyboard.IsAvailable());
                Assert.True(WmiKeyboard.IsLegacyWriteOnly);
                Assert.True(WmiKeyboard.IsLegacy31Protocol);
                Assert.True(WmiKeyboard.EffectWritable);
                Assert.Equal(4, WmiKeyboard.ZoneCount);

                // Verify SetBrightness sends SetGamingKBBacklight directly and waking from 0% re-applies KBBacklight -> LED -> 4x RgbKb
                var calls = new List<string>();
                WmiKeyboard.WriteGamingArrayOverride = (m, p) => { calls.Add($"arr:{m}:{p[2]}"); return true; };
                WmiKeyboard.WriteGamingScalarOverride = (m, p) => { calls.Add($"sca:{m}:0x{(p & 0xFF):X}"); return true; };
                WmiKeyboard.SleepOverride = ms => calls.Add($"sleep:{ms}");

                var zones = Enumerable.Repeat(new KeyboardColor(0xFF, 0x00, 0x00), 4).ToArray();
                Assert.True(WmiKeyboard.SetBrightness(0, KeyboardEffect.Static, zones, zones[0]));
                Assert.Equal(new[] { $"arr:{AcerWmiProtocol.SetGamingKBBacklight}:0", "sleep:30" }, calls);

                calls.Clear();
                Assert.True(WmiKeyboard.SetBrightness(75, KeyboardEffect.Static, zones, zones[0]));
                Assert.Equal(
                    new[]
                    {
                        $"arr:{AcerWmiProtocol.SetGamingKBBacklight}:75",
                        "sleep:30",
                        $"sca:{AcerWmiProtocol.SetGamingLED}:0x8",
                        "sleep:30",
                        $"sca:{AcerWmiProtocol.SetGamingRgbKb}:0x1",
                        "sleep:30",
                        $"sca:{AcerWmiProtocol.SetGamingRgbKb}:0x2",
                        "sleep:30",
                        $"sca:{AcerWmiProtocol.SetGamingRgbKb}:0x4",
                        "sleep:30",
                        $"sca:{AcerWmiProtocol.SetGamingRgbKb}:0x8",
                        "sleep:30"
                    },
                    calls);
            }

            // Case B: SMBIOS Type 0xAB (LegacyRgbKeyboard == true) with missing KeyboardColor,
            // GetGamingRgbKb present in MOF but returns non-zero status on 2.83 legacy BIOS
            var smbiosAbOnly = new AcerSmbios(
                GamingMajor: 2,
                GamingMinor: 0x53,
                GamingRecords: Array.Empty<AcerSmbiosRecord>(),
                HotkeyFunctions: Array.Empty<AcerHotkeyRecord>(),
                LegacyRgbKeyboard: true);

            var legacyWithFailingGet = new AcerWmiSurface(
                GamingClassPresent: true,
                ActionClassPresent: true,
                GamingMethods: new[]
                {
                    AcerWmiProtocol.GetGamingRgbKb,
                    AcerWmiProtocol.SetGamingRgbKb,
                    AcerWmiProtocol.SetGamingKBBacklight
                },
                SupportedProfiles: Array.Empty<PowerProfile>(),
                ActionFunction: AcerActionFunction.CoolBoost);

            var capsB = new AcerCapabilities("Acer", "Nitro AN515-57", "V1.20", smbiosAbOnly, legacyWithFailingGet, null, AcerModelProfile.Unknown);
            using (AcerCapabilitiesProvider.OverrideCachedForTests(capsB))
            {
                WmiKeyboard.ResetProbeStateForTest();
                WmiKeyboard.IsHardwareSupportedOverride = () => true;
                WmiKeyboard.ReadGamingScalarOverride = (_, _) => 0x01UL; // non-zero error status
                WmiKeyboard.GamingInputIsArrayOverride = m => m == AcerWmiProtocol.SetGamingKBBacklight;

                Assert.True(WmiKeyboard.IsAvailable());
                Assert.True(WmiKeyboard.IsLegacyWriteOnly);
                Assert.True(WmiKeyboard.IsLegacy31Protocol);
                Assert.Equal(4, WmiKeyboard.ZoneCount);
            }
        }
        finally
        {
            ResetWmiKeyboardOverrides();
        }
    }

    // -------------------------------------------------------------------------
    // Stage 6 Test #7: Single-color 2023+ guard (ANV16-41 KeyboardColor == 1)
    // -------------------------------------------------------------------------

    [Fact]
    public void WmiKeyboard_Probe_SingleColor2023PlusGuard_ANV16_41_ReturnsFalse()
    {
        try
        {
            // ANV16-41: KeyboardColor == 1, SetGamingRgbKb/SetGamingKBBacklight/GetGamingRgbKb present in MOF,
            // even if LegacyRgbKeyboard (0xAB) were true -> MUST NEVER misdetect as RGB!
            var smbiosAnv16 = new AcerSmbios(
                GamingMajor: 2,
                GamingMinor: 0x60, // 2.96
                GamingRecords: new[]
                {
                    new AcerSmbiosRecord((byte)AcerGamingRecord.KeyboardColor, 1),
                    new AcerSmbiosRecord((byte)AcerGamingRecord.KeyboardType, 4)
                },
                HotkeyFunctions: Array.Empty<AcerHotkeyRecord>(),
                LegacyRgbKeyboard: true);

            var wmiWithRgbMethods = new AcerWmiSurface(
                GamingClassPresent: true,
                ActionClassPresent: true,
                GamingMethods: new[]
                {
                    AcerWmiProtocol.GetGamingRgbKb,
                    AcerWmiProtocol.SetGamingRgbKb,
                    AcerWmiProtocol.SetGamingKBBacklight
                },
                SupportedProfiles: new[] { PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Performance, PowerProfile.Turbo },
                ActionFunction: AcerActionFunction.CoolBoost);

            var caps = new AcerCapabilities("Acer", "Nitro ANV16-41", "V1.10", smbiosAnv16, wmiWithRgbMethods, null, AcerModelProfile.Unknown);
            using var scope = AcerCapabilitiesProvider.OverrideCachedForTests(caps);

            WmiKeyboard.ResetProbeStateForTest();
            WmiKeyboard.IsHardwareSupportedOverride = () => true;
            WmiKeyboard.ReadGamingScalarOverride = (_, _) => 0x00FF8040_00UL;
            WmiKeyboard.GamingInputIsArrayOverride = _ => true;

            Assert.False(WmiKeyboard.IsAvailable());
            Assert.False(WmiKeyboard.IsLegacyWriteOnly);

            // Per-key USB keyboard guard: KeyboardType == 0 MUST return false even when
            // KeyboardColor == 2 and LegacyRgbKeyboard == true (per-key USB is handled by AcerKeyboard, not WMI).
            var smbiosPerKeyUsb = new AcerSmbios(
                GamingMajor: 2,
                GamingMinor: 0x53,
                GamingRecords: new[]
                {
                    new AcerSmbiosRecord((byte)AcerGamingRecord.KeyboardColor, 2),
                    new AcerSmbiosRecord((byte)AcerGamingRecord.KeyboardType, 0)
                },
                HotkeyFunctions: Array.Empty<AcerHotkeyRecord>(),
                LegacyRgbKeyboard: true);

            var perKeyCaps = new AcerCapabilities("Acer", "Predator PT515", "V1.05", smbiosPerKeyUsb, wmiWithRgbMethods, null, AcerModelProfile.Unknown);
            using (AcerCapabilitiesProvider.OverrideCachedForTests(perKeyCaps))
            {
                WmiKeyboard.ResetProbeStateForTest();
                WmiKeyboard.IsHardwareSupportedOverride = () => true;
                WmiKeyboard.ReadGamingScalarOverride = (_, _) => 0x00FF8040_00UL;
                WmiKeyboard.GamingInputIsArrayOverride = _ => true;

                Assert.False(WmiKeyboard.IsAvailable());
            }
        }
        finally
        {
            ResetWmiKeyboardOverrides();
        }
    }

    // -------------------------------------------------------------------------
    // Stage 6 Test #8: WmiKeyboard.BuildRecord legacy 3.1 vs modern (>= 2.86 + GetGamingRgbKb)
    // -------------------------------------------------------------------------

    [Fact]
    public void WmiKeyboard_BuildRecord_Legacy31VsModern_EncodesWaveFlagAndTailAccurately()
    {
        var color = new KeyboardColor(0xAA, 0xBB, 0xCC);

        // Legacy 3.1 Wave: [3] == 0x08, [8] == 0x03 (== [0]), [9] == 0x01, [10..15] == [2..7]
        var legacyWave = WmiKeyboard.BuildRecord(
            KeyboardEffect.Wave, brightness: 75, speed: 5, leftwards: true, color, isLegacy31Protocol: true);
        Assert.Equal(16, legacyWave.Length);
        Assert.Equal((byte)0x03, legacyWave[0]);
        Assert.Equal((byte)5, legacyWave[1]);
        Assert.Equal((byte)75, legacyWave[2]);
        Assert.Equal((byte)0x08, legacyWave[3]);
        Assert.Equal((byte)2, legacyWave[4]);
        Assert.Equal((byte)0x03, legacyWave[8]);
        Assert.Equal((byte)0x01, legacyWave[9]);
        for (int i = 0; i < 6; i++)
            Assert.Equal(legacyWave[2 + i], legacyWave[10 + i]);

        // Legacy 3.1 Breathing: [8] == [0] (0x01), [9] == 0x01, [10..15] == [2..7] (including RGB)
        var legacyBreathing = WmiKeyboard.BuildRecord(
            KeyboardEffect.Breathing, brightness: 100, speed: 4, leftwards: false, color, isLegacy31Protocol: true);
        Assert.Equal((byte)0x01, legacyBreathing[0]);
        Assert.Equal((byte)0x00, legacyBreathing[3]);
        Assert.Equal((byte)0x01, legacyBreathing[8]);
        Assert.Equal((byte)0x01, legacyBreathing[9]);
        for (int i = 0; i < 6; i++)
            Assert.Equal(legacyBreathing[2 + i], legacyBreathing[10 + i]);

        // Legacy 3.1 Static: [0] == 0x00, [2] == pct, [8] == 0x00, [9] == 0x01, [10] == pct, [11..15] == 0x00
        var legacyStatic = WmiKeyboard.BuildRecord(
            KeyboardEffect.Static, brightness: 50, speed: 0, leftwards: false, default, isLegacy31Protocol: true);
        Assert.Equal((byte)0x00, legacyStatic[0]);
        Assert.Equal((byte)50, legacyStatic[2]);
        Assert.Equal((byte)0x00, legacyStatic[8]);
        Assert.Equal((byte)0x01, legacyStatic[9]);
        Assert.Equal((byte)50, legacyStatic[10]);

        // Modern (>= 2.86 && hasGetGamingRgbKb) Wave: [3] == 0x00, [8] == 0x03, [9] == 0x01, [10..15] == 0x00
        var modernWave = WmiKeyboard.BuildRecord(
            KeyboardEffect.Wave, brightness: 75, speed: 5, leftwards: true, color, isLegacy31Protocol: false);
        Assert.Equal((byte)0x03, modernWave[0]);
        Assert.Equal((byte)0x00, modernWave[3]);
        Assert.Equal((byte)0x03, modernWave[8]);
        Assert.Equal((byte)0x01, modernWave[9]);
        for (int i = 10; i < 16; i++)
            Assert.Equal((byte)0x00, modernWave[i]);
    }

    // -------------------------------------------------------------------------
    // Stage 6 Test #9: ResolveKeyboardAutoOffHotkey falls back to NitroSense 3.1 registry
    // -------------------------------------------------------------------------

    [Fact]
    public void ResolveKeyboardAutoOffHotkey_FallsBackToNitroSense3Registry_WhenSmbiosAndAcerAgentAbsent()
    {
        // Priority 1: SMBIOS 0xAA wins over both registries
        Assert.Equal(0x82, AcerKeyboardBacklightService.ResolveBacklightHotkeyPriority(
            smbiosHotkey: 0x82,
            acerAgentRegistryHotkey: 0x83,
            nitroSense3RegistryHotkey: 0x85,
            probeFallback0x84: _ => (true, 0UL),
            out _));

        // Priority 2: AcerAgentService wins over NitroSense 3.1 when SMBIOS is absent
        Assert.Equal(0x83, AcerKeyboardBacklightService.ResolveBacklightHotkeyPriority(
            smbiosHotkey: null,
            acerAgentRegistryHotkey: 0x83,
            nitroSense3RegistryHotkey: 0x85,
            probeFallback0x84: _ => (true, 0UL),
            out _));

        // Priority 3: HKLM\SOFTWARE\OEM\NitroSense\BK_Hotkey_Number when SMBIOS 0xAA & AcerAgentService absent
        var svcNitro3 = new AcerKeyboardBacklightService(
            new FakeWmiTransport(),
            smbiosHotkeyProvider: () => null,
            registryHotkeyProvider: () => null,
            nitroSense3RegistryHotkeyProvider: () => 0x85);
        Assert.Equal(0x85, svcNitro3.ResolveKeyboardAutoOffHotkey());

        // Priority 4: Probes 0x84 only when all three sources are absent
        Assert.Equal(0x84, AcerKeyboardBacklightService.ResolveBacklightHotkeyPriority(
            smbiosHotkey: null,
            acerAgentRegistryHotkey: null,
            nitroSense3RegistryHotkey: null,
            probeFallback0x84: _ => (true, (100UL << 32)),
            out var probed));
        Assert.Equal(100UL << 32, probed);

        // EcProbe.ResolveAcerHotkeyNumber also supports NitroSense 3.1 fallback
        Assert.Equal((0x85, "registry:nitroSense3"), EcProbe.ResolveAcerHotkeyNumber(null, null, 0x85));
    }

    // -------------------------------------------------------------------------
    // Stage 2 Item 2: WmiKeyboard.ReadBrightness + Non-polling Backlight Sync + SetRgbBrightness
    // -------------------------------------------------------------------------

    [Fact]
    public void WmiKeyboard_ReadBrightness_ReturnsByte2OnReadableRgb_AndNullOnLegacyWriteOnly()
    {
        try
        {
            // 1) Modern readable 4-zone WMI RGB -> returns record[2] clamped 0..100, null if short/missing
            var modernSmbios = new AcerSmbios(
                GamingMajor: 2,
                GamingMinor: 0x56,
                GamingRecords: new[]
                {
                    new AcerSmbiosRecord((byte)AcerGamingRecord.KeyboardColor, 2),
                    new AcerSmbiosRecord((byte)AcerGamingRecord.KeyboardType, 4)
                },
                HotkeyFunctions: Array.Empty<AcerHotkeyRecord>());
            var modernWmi = new AcerWmiSurface(
                GamingClassPresent: true,
                ActionClassPresent: true,
                GamingMethods: new[]
                {
                    AcerWmiProtocol.GetGamingRgbKb,
                    AcerWmiProtocol.SetGamingRgbKb,
                    AcerWmiProtocol.GetGamingKBBacklight,
                    AcerWmiProtocol.SetGamingKBBacklight,
                    AcerWmiProtocol.SetGamingLED
                },
                SupportedProfiles: new[] { PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Performance },
                ActionFunction: AcerActionFunction.CoolBoost);
            var modernCaps = new AcerCapabilities("Acer", "Nitro AN515-58", "V2.10", modernSmbios, modernWmi, null, AcerModelProfile.Unknown);

            using (AcerCapabilitiesProvider.OverrideCachedForTests(modernCaps))
            {
                byte[]? liveRecord = new byte[16];
                liveRecord[2] = 75;

                WmiKeyboard.ResetProbeStateForTest();
                WmiKeyboard.IsHardwareSupportedOverride = () => true;
                WmiKeyboard.ReadGamingScalarOverride = (_, _) => 0x00FF6B00_00UL;
                WmiKeyboard.GamingInputIsArrayOverride = _ => true;
                WmiKeyboard.ReadGamingArrayOverride = _ => liveRecord;

                Assert.True(WmiKeyboard.IsAvailable());
                Assert.False(WmiKeyboard.IsLegacyWriteOnly);
                Assert.Equal(75, WmiKeyboard.ReadBrightness());

                liveRecord[2] = 0;
                Assert.Equal(0, WmiKeyboard.ReadBrightness());

                liveRecord[2] = 120; // clamped to 100
                Assert.Equal(100, WmiKeyboard.ReadBrightness());

                liveRecord = new byte[] { 0x00, 0x05 }; // too short (< 3 bytes)
                Assert.Null(WmiKeyboard.ReadBrightness());

                liveRecord = null;
                Assert.Null(WmiKeyboard.ReadBrightness());
            }

            // 2) Legacy write-only 4-zone WMI RGB -> returns null without invoking ReadRecord
            var legacySmbios = new AcerSmbios(
                GamingMajor: 2,
                GamingMinor: 0x53,
                GamingRecords: new[]
                {
                    new AcerSmbiosRecord((byte)AcerGamingRecord.KeyboardColor, 2),
                    new AcerSmbiosRecord((byte)AcerGamingRecord.KeyboardType, 4)
                },
                HotkeyFunctions: Array.Empty<AcerHotkeyRecord>());
            var legacyWmi = new AcerWmiSurface(
                GamingClassPresent: true,
                ActionClassPresent: true,
                GamingMethods: new[]
                {
                    AcerWmiProtocol.SetGamingRgbKb,
                    AcerWmiProtocol.SetGamingKBBacklight,
                    AcerWmiProtocol.SetGamingLED
                },
                SupportedProfiles: Array.Empty<PowerProfile>(),
                ActionFunction: AcerActionFunction.CoolBoost);
            var legacyCaps = new AcerCapabilities("Acer", "Nitro AN515-57", "V1.20", legacySmbios, legacyWmi, null, AcerModelProfile.Unknown);

            using (AcerCapabilitiesProvider.OverrideCachedForTests(legacyCaps))
            {
                int readRecordCalls = 0;
                WmiKeyboard.ResetProbeStateForTest();
                WmiKeyboard.IsHardwareSupportedOverride = () => true;
                WmiKeyboard.GamingInputIsArrayOverride = m => m == AcerWmiProtocol.SetGamingKBBacklight;
                WmiKeyboard.ReadGamingArrayOverride = _ => { readRecordCalls++; return new byte[16]; };

                Assert.True(WmiKeyboard.IsAvailable());
                Assert.True(WmiKeyboard.IsLegacyWriteOnly);
                Assert.Null(WmiKeyboard.ReadBrightness());
                Assert.Equal(0, readRecordCalls);
            }
        }
        finally
        {
            ResetWmiKeyboardOverrides();
        }
    }

    [Fact]
    public async Task Engine_BacklightReadOnlySync_AndSetRgbBrightness_PreservesPerZoneColorsWithoutPolling()
    {
        // 1) Readable WMI RGB non-polling sync updates RgbBrightness + KeyboardBrightness with 0 writes
        int liveWmiBrightness = 50;
        var brightnessWrites = new List<(int Pct, KeyboardEffect Effect, KeyboardColor[] Zones, KeyboardColor EffectColor)>();
        int stateChangedCount = 0;

        using var rgbEngine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.IntelNitroRgbRed)
        {
            SkipHostSideEffectsForTest = true,
            GetWmiRgbBrightnessOverrideForTest = () => liveWmiBrightness,
            SetWmiRgbBrightnessOverrideForTest = (pct, effect, zones, effectColor) =>
            {
                brightnessWrites.Add((pct, effect, zones.ToArray(), effectColor));
                return true;
            }
        };
        rgbEngine.StateChanged += () => Interlocked.Increment(ref stateChangedCount);

        Assert.True(rgbEngine.IsRgbKeyboard);
        Assert.True(rgbEngine.IsWmiRgbKeyboard);

        rgbEngine.RefreshBacklightStateReadOnly("popup-open");
        Assert.Equal(50, rgbEngine.RgbBrightness);
        Assert.Equal(50, rgbEngine.KeyboardBrightness);
        Assert.Empty(brightnessWrites);
        Assert.Equal(1, Volatile.Read(ref stateChangedCount));

        // Popup-open sync helper also refreshes readable WMI RGB brightness off-thread with 0 writes
        liveWmiBrightness = 25;
        rgbEngine.RefreshHardwareUiStateOnPopupOpen();
        await rgbEngine.PendingPopupUiSyncTaskForTest!.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(25, rgbEngine.RgbBrightness);
        Assert.Equal(25, rgbEngine.KeyboardBrightness);
        Assert.Empty(brightnessWrites);

        // 2) SetRgbBrightness updates brightness cleanly WITHOUT resetting RgbPerZoneMode or CurrentRgbZoneColors
        var distinctZones = new[]
        {
            Color.FromArgb(0xE5, 0x1A, 0x2E),
            Color.FromArgb(0xFF, 0x6B, 0x00),
            Color.FromArgb(0x06, 0xB4, 0x8A),
            Color.FromArgb(0x00, 0xA8, 0xFF)
        };
        for (int i = 0; i < 4; i++)
            rgbEngine.SetRgbZoneColor(i, distinctZones[i], 100);
        Assert.True(rgbEngine.RgbPerZoneMode);
        Assert.Equal(KeyboardEffect.Static, rgbEngine.CurrentRgbEffect);

        brightnessWrites.Clear();
        rgbEngine.SetRgbBrightness(50);
        Assert.Equal(50, rgbEngine.RgbBrightness);
        Assert.Equal(50, rgbEngine.KeyboardBrightness);
        Assert.True(rgbEngine.RgbPerZoneMode);
        Assert.Equal(distinctZones, rgbEngine.CurrentRgbZoneColors);
        Assert.Single(brightnessWrites);
        Assert.Equal(50, brightnessWrites[0].Pct);
        Assert.Equal(KeyboardEffect.Static, brightnessWrites[0].Effect);
        for (int i = 0; i < 4; i++)
        {
            Assert.Equal(distinctZones[i].R, brightnessWrites[0].Zones[i].R);
            Assert.Equal(distinctZones[i].G, brightnessWrites[0].Zones[i].G);
            Assert.Equal(distinctZones[i].B, brightnessWrites[0].Zones[i].B);
        }

        // 0% -> 75% still preserves all 4 per-zone colors
        rgbEngine.SetRgbBrightness(0);
        rgbEngine.SetRgbBrightness(75);
        Assert.Equal(75, rgbEngine.RgbBrightness);
        Assert.True(rgbEngine.RgbPerZoneMode);
        Assert.Equal(distinctZones, rgbEngine.CurrentRgbZoneColors);
        Assert.Equal(3, brightnessWrites.Count);
        Assert.Equal(75, brightnessWrites[2].Pct);

        // 3) Single-color popup-open sync updates KeyboardBrightness with 0 writes
        using var singleEngine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange)
        {
            SkipHostSideEffectsForTest = true,
            GetKeyboardBacklightStateOverrideForTest = () => (25, 30)
        };
        singleEngine.RefreshHardwareUiStateOnPopupOpen();
        await singleEngine.PendingPopupUiSyncTaskForTest!.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(25, singleEngine.KeyboardBrightness);
        Assert.True(singleEngine.KeyboardAutoOff);
    }

    [Fact]
    public void WmiKeyboard_ReadBrightness_MissingMofMethodOrFailure_LatchesUnavailableWithZeroSpam()
    {
        try
        {
            var modernSmbios = new AcerSmbios(
                GamingMajor: 2,
                GamingMinor: 0x56,
                GamingRecords: new[]
                {
                    new AcerSmbiosRecord((byte)AcerGamingRecord.KeyboardColor, 2),
                    new AcerSmbiosRecord((byte)AcerGamingRecord.KeyboardType, 4)
                },
                HotkeyFunctions: Array.Empty<AcerHotkeyRecord>());

            // Case A: GetGamingRgbKb present (!IsLegacyWriteOnly), but GetGamingKBBacklight absent from MOF -> 0 WMI read invocations.
            var wmiMissingGetBacklight = new AcerWmiSurface(
                GamingClassPresent: true,
                ActionClassPresent: true,
                GamingMethods: new[]
                {
                    AcerWmiProtocol.GetGamingRgbKb,
                    AcerWmiProtocol.SetGamingRgbKb,
                    AcerWmiProtocol.SetGamingKBBacklight,
                    AcerWmiProtocol.SetGamingLED
                },
                SupportedProfiles: new[] { PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Performance },
                ActionFunction: AcerActionFunction.CoolBoost);

            using (AcerCapabilitiesProvider.OverrideCachedForTests(
                new AcerCapabilities("Acer", "Nitro AN515-58", "V2.10", modernSmbios, wmiMissingGetBacklight, null, AcerModelProfile.Unknown)))
            {
                int readCalls = 0;
                WmiKeyboard.ResetProbeStateForTest();
                WmiKeyboard.IsHardwareSupportedOverride = () => true;
                WmiKeyboard.ReadGamingScalarOverride = (_, _) => 0x00FF6B00_00UL;
                WmiKeyboard.GamingInputIsArrayOverride = _ => true;
                WmiKeyboard.ReadGamingArrayOverride = _ => { readCalls++; return new byte[16]; };

                Assert.True(WmiKeyboard.IsAvailable());
                Assert.False(WmiKeyboard.IsLegacyWriteOnly);
                Assert.Null(WmiKeyboard.ReadBrightness());
                Assert.Null(WmiKeyboard.ReadBrightness());
                Assert.Equal(0, readCalls);
            }

            // Case B: GetGamingKBBacklight present and readable on Probe, then throws on popup open -> latches unavailable, 0 subsequent calls.
            var wmiWithGetBacklight = new AcerWmiSurface(
                GamingClassPresent: true,
                ActionClassPresent: true,
                GamingMethods: new[]
                {
                    AcerWmiProtocol.GetGamingRgbKb,
                    AcerWmiProtocol.SetGamingRgbKb,
                    AcerWmiProtocol.GetGamingKBBacklight,
                    AcerWmiProtocol.SetGamingKBBacklight,
                    AcerWmiProtocol.SetGamingLED
                },
                SupportedProfiles: new[] { PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Performance },
                ActionFunction: AcerActionFunction.CoolBoost);

            using (AcerCapabilitiesProvider.OverrideCachedForTests(
                new AcerCapabilities("Acer", "Nitro AN515-58", "V2.10", modernSmbios, wmiWithGetBacklight, null, AcerModelProfile.Unknown)))
            {
                int readCalls = 0;
                bool shouldThrow = false;
                var validRecord = new byte[16];
                validRecord[2] = 75;

                WmiKeyboard.ResetProbeStateForTest();
                WmiKeyboard.IsHardwareSupportedOverride = () => true;
                WmiKeyboard.ReadGamingScalarOverride = (_, _) => 0x00FF6B00_00UL;
                WmiKeyboard.GamingInputIsArrayOverride = _ => true;
                WmiKeyboard.ReadGamingArrayOverride = _ =>
                {
                    readCalls++;
                    if (shouldThrow)
                        throw new InvalidOperationException("Simulated WMI firmware fault");
                    return validRecord;
                };

                Assert.True(WmiKeyboard.IsAvailable());
                Assert.Equal(75, WmiKeyboard.ReadBrightness());
                int callsBeforeFailure = readCalls;

                shouldThrow = true;
                Assert.Null(WmiKeyboard.ReadBrightness());
                Assert.Equal(callsBeforeFailure + 1, readCalls);

                // Subsequent popup-open calls hit the latched flag -> 0 additional WMI invocations.
                for (int i = 0; i < 5; i++)
                    Assert.Null(WmiKeyboard.ReadBrightness());
                Assert.Equal(callsBeforeFailure + 1, readCalls);
            }
        }
        finally
        {
            ResetWmiKeyboardOverrides();
        }
    }

    [Fact]
    public void WmiKeyboard_SetBrightness_ColdStartResumeAndFnF9Wake_ReappliesPerZoneColors_WhileSteadyStepsSkipZones()
    {
        try
        {
            var modernSmbios = new AcerSmbios(
                GamingMajor: 2,
                GamingMinor: 0x56,
                GamingRecords: new[]
                {
                    new AcerSmbiosRecord((byte)AcerGamingRecord.KeyboardColor, 2),
                    new AcerSmbiosRecord((byte)AcerGamingRecord.KeyboardType, 4)
                },
                HotkeyFunctions: Array.Empty<AcerHotkeyRecord>());
            var modernWmi = new AcerWmiSurface(
                GamingClassPresent: true,
                ActionClassPresent: true,
                GamingMethods: new[]
                {
                    AcerWmiProtocol.GetGamingRgbKb,
                    AcerWmiProtocol.SetGamingRgbKb,
                    AcerWmiProtocol.GetGamingKBBacklight,
                    AcerWmiProtocol.SetGamingKBBacklight,
                    AcerWmiProtocol.SetGamingLED
                },
                SupportedProfiles: new[] { PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Performance },
                ActionFunction: AcerActionFunction.CoolBoost);

            using var scope = AcerCapabilitiesProvider.OverrideCachedForTests(
                new AcerCapabilities("Acer", "Nitro AN515-58", "V2.10", modernSmbios, modernWmi, null, AcerModelProfile.Unknown));

            var calls = new List<string>();
            var writtenZonePayloads = new List<ulong>();
            WmiKeyboard.ResetProbeStateForTest();
            WmiKeyboard.IsHardwareSupportedOverride = () => true;
            WmiKeyboard.ReadGamingScalarOverride = (_, _) => 0x00FF6B00_00UL;
            WmiKeyboard.GamingInputIsArrayOverride = _ => true;
            WmiKeyboard.ReadGamingArrayOverride = _ => new byte[16];
            WmiKeyboard.WriteGamingArrayOverride = (m, p) =>
            {
                calls.Add(m == AcerWmiProtocol.SetGamingKBBacklight ? $"bk:{p[2]}" : $"led:{p.Length}");
                return true;
            };
            WmiKeyboard.WriteGamingScalarOverride = (m, p) =>
            {
                calls.Add($"rgb:{(p & 0x0Fu):X}");
                if (m == AcerWmiProtocol.SetGamingRgbKb)
                    writtenZonePayloads.Add(p);
                return true;
            };
            WmiKeyboard.SleepOverride = _ => { };

            Assert.True(WmiKeyboard.IsAvailable());

            var distinctZones = new[]
            {
                new KeyboardColor(0xE5, 0x1A, 0x2E),
                new KeyboardColor(0xFF, 0x6B, 0x00),
                new KeyboardColor(0x06, 0xB4, 0x8A),
                new KeyboardColor(0x00, 0xA8, 0xFF)
            };

            // 1) Cold-start (_lastBrightness == -1) wake to 50% -> full LED + KBBacklight(50) + all 4 distinct zone colors!
            calls.Clear();
            writtenZonePayloads.Clear();
            Assert.True(WmiKeyboard.SetBrightness(50, KeyboardEffect.Static, distinctZones, distinctZones[0]));
            Assert.Equal(new[] { "led:12", "bk:50", "rgb:1", "rgb:2", "rgb:4", "rgb:8" }, calls);
            Assert.Equal(
                new[]
                {
                    AcerWmiProtocol.KeyboardZoneColor(1, 0xE5, 0x1A, 0x2E),
                    AcerWmiProtocol.KeyboardZoneColor(2, 0xFF, 0x6B, 0x00),
                    AcerWmiProtocol.KeyboardZoneColor(3, 0x06, 0xB4, 0x8A),
                    AcerWmiProtocol.KeyboardZoneColor(4, 0x00, 0xA8, 0xFF)
                },
                writtenZonePayloads);

            // 2) Steady step 50% -> 75% (not waking from 0%) -> writes ONLY SetGamingKBBacklight(75)!
            calls.Clear();
            Assert.True(WmiKeyboard.SetBrightness(75, KeyboardEffect.Static, distinctZones, distinctZones[0]));
            Assert.Equal(new[] { "bk:75" }, calls);

            // 3) Post-resume (InvalidateCache resets _lastBrightness to -1) -> full LED + KBBacklight(50) + 4 zones!
            WmiKeyboard.InvalidateCache();
            calls.Clear();
            Assert.True(WmiKeyboard.SetBrightness(50, KeyboardEffect.Static, distinctZones, distinctZones[0]));
            Assert.Equal(new[] { "led:12", "bk:50", "rgb:1", "rgb:2", "rgb:4", "rgb:8" }, calls);

            // 4) Post-Fn+F9 (previousWasZero: true even though cached _lastBrightness was 50) -> full LED + KBBacklight(50) + 4 zones!
            calls.Clear();
            Assert.True(WmiKeyboard.SetBrightness(50, KeyboardEffect.Static, distinctZones, distinctZones[0], previousWasZero: true));
            Assert.Equal(new[] { "led:12", "bk:50", "rgb:1", "rgb:2", "rgb:4", "rgb:8" }, calls);
        }
        finally
        {
            ResetWmiKeyboardOverrides();
        }
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static AcerCapabilities CreateCaps(AcerSmbios smbios) =>
        new(
            Manufacturer: "Acer",
            Model: "Nitro AN515-58",
            BiosVersion: "V2.10",
            Smbios: smbios,
            Wmi: AcerWmiSurface.Empty,
            EcHid: null,
            Profile: AcerModelProfile.Unknown);

    private static void ResetWmiKeyboardOverrides()
    {
        WmiKeyboard.IsHardwareSupportedOverride = null;
        WmiKeyboard.HasGamingMethodOverride = null;
        WmiKeyboard.ReadGamingScalarOverride = null;
        WmiKeyboard.GamingInputIsArrayOverride = null;
        WmiKeyboard.ReadGamingArrayOverride = null;
        WmiKeyboard.WriteGamingArrayOverride = null;
        WmiKeyboard.WriteGamingScalarOverride = null;
        WmiKeyboard.SleepOverride = null;
        WmiKeyboard.ResetProbeStateForTest();
    }

    private sealed class FakeWmiTransport : IAcerWmiTransport
    {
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
        public bool TryReadActionFunction(uint input, out ulong value) { value = 0; return false; }
        public bool TryWriteActionFunction(ulong value) => false;
        public BatteryWriteResult TrySetBatteryHealthControl(byte batteryNo, byte functionMask, byte functionStatus) =>
            new(false, false, null);
        public BatteryCalibrationStatusRaw? GetBatteryHealthControlStatus(byte batteryNo, byte functionQuery) => null;
        public WmiClassInfo ProbeGamingClass() => new(false, null, Array.Empty<string>());
        public WmiClassInfo ProbeBatteryClass() => new(false, null, Array.Empty<string>());
        public bool TryGetClassMethods(string className, out string[] methods) { methods = Array.Empty<string>(); return false; }
        public bool IsActionClassPresent() => false;
        public string[] GetClassMethods(string className) => Array.Empty<string>();
    }
}
