using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using NHelper.Engine;
using NHelper.Enums;
using NHelper.Localization;
using NHelper.Managers;
using NHelper.Managers.Acer;
using NHelper.Managers.Lighting;
using NHelper.Ui;
using NHelper.Ui.Controls;
using Xunit;

namespace NHelper.Tests;

[Collection("AppEventsStatic")]
public class V121FixesTests
{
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

    private static T GetPrivateField<T>(object instance, string fieldName) where T : class
    {
        var field = instance.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        return Assert.IsAssignableFrom<T>(field!.GetValue(instance));
    }

    private static T GetPrivateValueField<T>(object instance, string fieldName) where T : struct
    {
        var field = instance.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        return Assert.IsType<T>(field!.GetValue(instance));
    }

    private static void SetPrivateProperty(object instance, string propName, object value)
    {
        var prop = instance.GetType().GetProperty(propName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        Assert.NotNull(prop);
        prop!.SetValue(instance, value);
    }

    private static void InvokeClick(Control control)
    {
        var onClick = typeof(Control).GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(onClick);
        onClick!.Invoke(control, new object[] { EventArgs.Empty });
    }

    private static void ShowOffscreen(Form form)
    {
        form.ShowInTaskbar = false;
        form.StartPosition = FormStartPosition.Manual;
        form.Location = new Point(-32000, -32000);
        form.Show();
    }

    // -------------------------------------------------------------------------
    // Block A: WMI Output Selection, Lighting Preset Restorer, WmiKeyboard
    // -------------------------------------------------------------------------

    [Fact]
    public void AcerWmiTransport_SelectByteArrayOutput_SelectsInPriorityOrderAndIgnoresInvalidValues()
    {
        var gm = new byte[] { 1, 2, 3 };
        var ov = new byte[] { 4, 5, 6 };
        var other = new byte[] { 7, 8, 9 };
        var ret = new byte[] { 99 };

        // Prefers gmOutput even if outValue and other appear earlier
        var pickedGm = AcerWmiTransport.SelectByteArrayOutput(new (string, object?)[]
        {
            ("ReturnValue", ret),
            ("otherProp", other),
            ("outValue", ov),
            ("gmOutput", gm)
        });
        Assert.Same(gm, pickedGm);

        // Falls back to outValue when gmOutput is absent (or non-byte[])
        var pickedOut = AcerWmiTransport.SelectByteArrayOutput(new (string, object?)[]
        {
            ("ReturnValue", ret),
            ("gmOutput", 42),
            ("otherProp", other),
            ("outValue", ov)
        });
        Assert.Same(ov, pickedOut);

        // Falls back to first non-ReturnValue byte[] when neither gmOutput nor outValue exists
        var pickedOther = AcerWmiTransport.SelectByteArrayOutput(new (string, object?)[]
        {
            ("ReturnValue", ret),
            ("scalar", "not-bytes"),
            ("oemBytes", other)
        });
        Assert.Same(other, pickedOther);

        // Ignores ReturnValue and non-byte[] properties; returns null when nothing valid remains
        Assert.Null(AcerWmiTransport.SelectByteArrayOutput(new (string, object?)[]
        {
            ("ReturnValue", ret),
            ("gmOutput", null),
            ("outValue", 123),
            ("text", "abc")
        }));
        Assert.Null(AcerWmiTransport.SelectByteArrayOutput(Array.Empty<(string, object?)>()));
    }

    [Fact]
    public void LightingPresetRestorer_TryResolveSavedPreset_ReturnsNullWhenUnconfigured()
    {
        Assert.Null(LightingPresetRestorer.TryResolveSavedPreset(
            getValueNames: () => Array.Empty<string>(),
            getString: (_, d) => d,
            getInt: (_, d) => d));

        Assert.Null(LightingPresetRestorer.TryResolveSavedPreset(
            getValueNames: () => new[] { "UiLanguage", "ThemeMode", "LastPowerProfile" },
            getString: (_, d) => d,
            getInt: (_, d) => d));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(25)]
    [InlineData(50)]
    [InlineData(75)]
    [InlineData(100)]
    public void LightingPresetRestorer_TryResolveSavedPreset_PreservesPrimaryKeysIncludingZeroBrightness(int brightness)
    {
        var strValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [NHelperEngine.RgbEffectKey] = "Breathing",
            [NHelperEngine.RgbColorKey] = "#123456"
        };
        var intValues = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            [NHelperEngine.RgbBrightnessKey] = brightness
        };

        var preset = LightingPresetRestorer.TryResolveSavedPreset(
            getValueNames: () => strValues.Keys.Concat(intValues.Keys).ToArray(),
            getString: (k, d) => strValues.TryGetValue(k, out var v) ? v : d,
            getInt: (k, d) => intValues.TryGetValue(k, out var v) ? v : d);

        Assert.NotNull(preset);
        Assert.Equal(KeyboardEffect.Breathing, preset!.Value.Effect);
        Assert.Equal(new KeyboardColor(0x12, 0x34, 0x56), preset.Value.Color);
        Assert.Equal(brightness, preset.Value.Brightness);
        Assert.False(preset.Value.IsLegacyArea);
    }

    [Fact]
    public void LightingPresetRestorer_TryResolveSavedPreset_FallsBackToLegacyGlobal_AndPrefersPrimary()
    {
        var legacyGlobalStr = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["KbGlobal_Effect"] = "Wave",
            ["KbGlobal_Color"] = "#00AAFF"
        };
        var legacyGlobalInt = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["KbGlobal_Brightness"] = 40,
            ["KbGlobal_Speed"] = 4
        };

        var legacyResolved = LightingPresetRestorer.TryResolveSavedPreset(
            getValueNames: () => legacyGlobalStr.Keys.Concat(legacyGlobalInt.Keys).ToArray(),
            getString: (k, d) => legacyGlobalStr.TryGetValue(k, out var v) ? v : d,
            getInt: (k, d) => legacyGlobalInt.TryGetValue(k, out var v) ? v : d);

        Assert.NotNull(legacyResolved);
        Assert.Equal(KeyboardEffect.Wave, legacyResolved!.Value.Effect);
        Assert.Equal(new KeyboardColor(0x00, 0xAA, 0xFF), legacyResolved.Value.Color);
        Assert.Equal(40, legacyResolved.Value.Brightness);
        Assert.Equal(AcerKeyboard.MinSpeed + 3 * 2, legacyResolved.Value.Speed);
        Assert.Equal(4, legacyResolved.Value.LidStep);
        Assert.False(legacyResolved.Value.IsLegacyArea);

        // When primary KeyboardRgb* exists alongside legacy Global & Area, primary wins
        var combinedStr = new Dictionary<string, string>(legacyGlobalStr, StringComparer.OrdinalIgnoreCase)
        {
            [NHelperEngine.RgbEffectKey] = "Neon",
            [NHelperEngine.RgbColorKey] = "#FF6B00",
            ["KbLightingSource"] = "Area",
            ["KbZone1"] = "#112233"
        };
        var combinedInt = new Dictionary<string, int>(legacyGlobalInt, StringComparer.OrdinalIgnoreCase)
        {
            [NHelperEngine.RgbBrightnessKey] = 0
        };

        var primaryResolved = LightingPresetRestorer.TryResolveSavedPreset(
            getValueNames: () => combinedStr.Keys.Concat(combinedInt.Keys).ToArray(),
            getString: (k, d) => combinedStr.TryGetValue(k, out var v) ? v : d,
            getInt: (k, d) => combinedInt.TryGetValue(k, out var v) ? v : d);

        Assert.NotNull(primaryResolved);
        Assert.Equal(KeyboardEffect.Neon, primaryResolved!.Value.Effect);
        Assert.Equal(new KeyboardColor(0xFF, 0x6B, 0x00), primaryResolved.Value.Color);
        Assert.Equal(0, primaryResolved.Value.Brightness);
        Assert.False(primaryResolved.Value.IsLegacyArea);
    }

    [Fact]
    public void LightingPresetRestorer_TryResolveSavedPreset_ResolvesLegacyArea()
    {
        var strValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["KbLightingSource"] = "Area",
            ["KbStyle"] = "Static",
            ["KbZone1"] = "#33CC77"
        };
        var intValues = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["KbBrightness"] = 60,
            ["KbSpeed"] = 5
        };

        var resolved = LightingPresetRestorer.TryResolveSavedPreset(
            getValueNames: () => strValues.Keys.Concat(intValues.Keys).ToArray(),
            getString: (k, d) => strValues.TryGetValue(k, out var v) ? v : d,
            getInt: (k, d) => intValues.TryGetValue(k, out var v) ? v : d);

        Assert.NotNull(resolved);
        Assert.True(resolved!.Value.IsLegacyArea);
        Assert.Equal(KeyboardEffect.Static, resolved.Value.Effect);
        Assert.Equal(new KeyboardColor(0x33, 0xCC, 0x77), resolved.Value.Color);
        Assert.Equal(60, resolved.Value.Brightness);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(25)]
    [InlineData(50)]
    [InlineData(75)]
    [InlineData(100)]
    public void WmiKeyboard_Record_EncodesBrightnessWithOfficialFooter(int brightness)
    {
        var record = WmiKeyboard.Record(
            KeyboardEffect.Breathing,
            brightness,
            speed: 5,
            leftwards: false,
            color: new KeyboardColor(0xFF, 0x6B, 0x00));

        Assert.Equal(16, record.Length);
        Assert.Equal((byte)brightness, record[2]);
        Assert.Equal((byte)0x03, record[8]);
        Assert.Equal((byte)0x01, record[9]);
        for (int i = 10; i < 16; i++)
            Assert.Equal((byte)0x00, record[i]);
    }

    [Fact]
    public void WmiKeyboard_WriteRecordForTest_DeduplicatesIdenticalWritesUnlessForced()
    {
        var calls = new List<(string Method, byte[] Payload)>();
        WmiKeyboard.ResetRecordCacheForTest();
        WmiKeyboard.SleepOverride = _ => { };
        WmiKeyboard.WriteGamingArrayOverride = (method, payload) =>
        {
            calls.Add((method, payload.ToArray()));
            return true;
        };

        try
        {
            var color = new KeyboardColor(0xF0, 0x28, 0x3C);

            // First write sends 1 call
            Assert.True(WmiKeyboard.WriteRecordForTest(KeyboardEffect.Breathing, 75, 5, leftwards: false, color, force: false));
            Assert.Single(calls);

            // Identical write with force: false is deduped (0 additional calls)
            Assert.True(WmiKeyboard.WriteRecordForTest(KeyboardEffect.Breathing, 75, 5, leftwards: false, color, force: false));
            Assert.Single(calls);

            // Identical write with force: true bypasses cache (1 additional call)
            Assert.True(WmiKeyboard.WriteRecordForTest(KeyboardEffect.Breathing, 75, 5, leftwards: false, color, force: true));
            Assert.Equal(2, calls.Count);
        }
        finally
        {
            WmiKeyboard.WriteGamingArrayOverride = null;
            WmiKeyboard.SleepOverride = null;
            WmiKeyboard.ResetRecordCacheForTest();
        }
    }

    // -------------------------------------------------------------------------
    // Block B: Quiet & Eco Fan Lock Enforcement & Telemetry Reset
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(PowerProfile.Quiet, AppFanMode.Auto, AppFanMode.Auto)]
    [InlineData(PowerProfile.Quiet, AppFanMode.Max, AppFanMode.Auto)]
    [InlineData(PowerProfile.Quiet, AppFanMode.Custom, AppFanMode.Auto)]
    [InlineData(PowerProfile.Eco, AppFanMode.Auto, AppFanMode.Auto)]
    [InlineData(PowerProfile.Eco, AppFanMode.Max, AppFanMode.Auto)]
    [InlineData(PowerProfile.Eco, AppFanMode.Custom, AppFanMode.Auto)]
    [InlineData(PowerProfile.Balanced, AppFanMode.Auto, AppFanMode.Auto)]
    [InlineData(PowerProfile.Balanced, AppFanMode.Max, AppFanMode.Max)]
    [InlineData(PowerProfile.Balanced, AppFanMode.Custom, AppFanMode.Custom)]
    [InlineData(PowerProfile.Performance, AppFanMode.Auto, AppFanMode.Auto)]
    [InlineData(PowerProfile.Performance, AppFanMode.Max, AppFanMode.Max)]
    [InlineData(PowerProfile.Performance, AppFanMode.Custom, AppFanMode.Custom)]
    [InlineData(PowerProfile.Turbo, AppFanMode.Auto, AppFanMode.Auto)]
    [InlineData(PowerProfile.Turbo, AppFanMode.Max, AppFanMode.Max)]
    [InlineData(PowerProfile.Turbo, AppFanMode.Custom, AppFanMode.Custom)]
    public void NHelperEngine_ResolveEffectiveFanMode_LocksQuietAndEcoToAuto(
        PowerProfile profile, AppFanMode preferred, AppFanMode expected)
    {
        Assert.Equal(expected, NHelperEngine.ResolveEffectiveFanMode(profile, preferred));
    }

    [Theory]
    [InlineData(PowerProfile.Quiet, AppFanMode.Custom)]
    [InlineData(PowerProfile.Quiet, AppFanMode.Max)]
    [InlineData(PowerProfile.Eco, AppFanMode.Custom)]
    [InlineData(PowerProfile.Eco, AppFanMode.Max)]
    public async Task NHelperEngine_ApplyEffectiveFanModeForTestAsync_ForcesAutoHardwareWhilePreservingCurrentFanMode(
        PowerProfile lockedProfile, AppFanMode preservedFanMode)
    {
        using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange);
        SetPrivateProperty(engine, nameof(NHelperEngine.CurrentFanMode), preservedFanMode);

        var fanCalls = new List<FanProfile>();
        int customCalls = 0;
        engine.SetFansOverrideForTest = p => { fanCalls.Add(p); return Task.FromResult(true); };
        engine.SetCustomFansOverrideForTest = (_, _) => { customCalls++; return Task.FromResult(true); };

        await engine.ApplyEffectiveFanModeForTestAsync(lockedProfile);

        Assert.Equal(new[] { FanProfile.Auto }, fanCalls);
        Assert.Equal(0, customCalls);
        Assert.Equal(preservedFanMode, engine.CurrentFanMode);
    }

    [Theory]
    [InlineData(PowerProfile.Quiet)]
    [InlineData(PowerProfile.Eco)]
    public async Task NHelperEngine_HandleTelemetrySnapshotForTestAsync_InLockedModes_ResetsOverrideOnceAndRespectsGate(
        PowerProfile lockedProfile)
    {
        using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange);
        SetPrivateProperty(engine, nameof(NHelperEngine.CurrentProfile), lockedProfile);
        SetPrivateProperty(engine, nameof(NHelperEngine.CurrentFanMode), AppFanMode.Auto);

        var fanCalls = new List<FanProfile>();
        int customCalls = 0;
        engine.SetFansOverrideForTest = p => { fanCalls.Add(p); return Task.FromResult(true); };
        engine.SetCustomFansOverrideForTest = (_, _) => { customCalls++; return Task.FromResult(true); };

        // 1) Steady-state tick emits 0 SetFansAsync calls
        await engine.HandleTelemetrySnapshotForTestAsync(engine.Telemetry);
        Assert.Empty(fanCalls);
        Assert.Equal(0, customCalls);

        // 2) Active anti-throttle override resets once (true -> false) and next tick emits 0 calls
        engine.SetAntiThrottleOverrideForTest(true);
        await engine.HandleTelemetrySnapshotForTestAsync(engine.Telemetry);
        Assert.Equal(new[] { FanProfile.Auto }, fanCalls);
        Assert.False(engine.IsAntiThrottleOverridingAuto);

        await engine.HandleTelemetrySnapshotForTestAsync(engine.Telemetry);
        Assert.Single(fanCalls);

        // 3) Contended _powerGate defers reset and keeps _antiThrottleOverridingAuto == true until released
        engine.SetAntiThrottleOverrideForTest(true);
        await engine.PowerGateForTest.WaitAsync();
        try
        {
            await engine.HandleTelemetrySnapshotForTestAsync(engine.Telemetry);
            Assert.Single(fanCalls);
            Assert.True(engine.IsAntiThrottleOverridingAuto);
        }
        finally
        {
            engine.PowerGateForTest.Release();
        }

        // Next uncontended tick completes the single FanProfile.Auto reset
        await engine.HandleTelemetrySnapshotForTestAsync(engine.Telemetry);
        Assert.Equal(new[] { FanProfile.Auto, FanProfile.Auto }, fanCalls);
        Assert.False(engine.IsAntiThrottleOverridingAuto);
        Assert.Equal(0, customCalls);
    }

    [Theory]
    [InlineData(PreviewHardwareProfile.AmdNitroOrange, PowerProfile.Quiet)]
    [InlineData(PreviewHardwareProfile.IgpuOnly, PowerProfile.Eco)]
    public void FansPowerForm_LockedMode_FiltersCurveProfilesClampsToBalancedShowsHintAndLocksButtons(
        PreviewHardwareProfile hardware, PowerProfile lockedProfile)
    {
        Loc.SetCaptureOverride(Loc.English);
        try
        {
            RunOnSta(() =>
            {
                using var engine = new NHelperEngine(previewMode: true, hardware);
                engine.SetPowerModeAsync(lockedProfile, showOsd: false).GetAwaiter().GetResult();
                Assert.Equal(lockedProfile, engine.CurrentProfile);

                using var form = new FansPowerForm(engine);
                ShowOffscreen(form);

                var profileItems = GetPrivateField<PowerProfile[]>(form, "_profileItems");
                var editingProfile = GetPrivateValueField<PowerProfile>(form, "_editingProfile");
                var cmbCurveProfile = GetPrivateField<NComboBox>(form, "_cmbCurveProfile");
                var lblHint = GetPrivateField<Label>(form, "_lblFansLockedHint");
                var btnAuto = GetPrivateField<NTileButton>(form, "_btnFanAuto");
                var btnMax = GetPrivateField<NTileButton>(form, "_btnFanMax");
                var btnCustom = GetPrivateField<NTileButton>(form, "_btnFanCustom");

                Assert.DoesNotContain(PowerProfile.Quiet, profileItems);
                Assert.DoesNotContain(PowerProfile.Eco, profileItems);
                Assert.Equal(profileItems.Length, cmbCurveProfile.Items.Count);
                Assert.Equal(PowerProfile.Balanced, editingProfile);

                Assert.True(lblHint.Visible);
                Assert.Equal(Loc.Get("Loc_QuietFansLockedHint"), lblHint.Text);
                Assert.True(btnAuto.Active);
                Assert.False(btnMax.Enabled);
                Assert.False(btnCustom.Enabled);
            });
        }
        finally
        {
            Loc.SetCaptureOverride(null);
        }
    }

    // -------------------------------------------------------------------------
    // Block C: PawnIO Open Failure Deduplication & Recovery Logging
    // -------------------------------------------------------------------------

    [Fact]
    public void PawnIo_RecordOpenOutcomeForTest_DeduplicatesFailuresAndClearsOnlyOnRecoveryOrCacheReset()
    {
        const int statusNotFound = unchecked((int)0xC0000034);
        const int statusAccessDenied = unchecked((int)0xC0000022);

        PawnIo.ResetInstalledCache();
        try
        {
            // First failure logs once
            var first = PawnIo.RecordOpenOutcomeForTest(statusNotFound, opened: false);
            Assert.Equal((true, false), first);
            Assert.Equal(statusNotFound, PawnIo.LastOpenFailureStatusForTest);

            // Duplicate same status is suppressed
            var dup = PawnIo.RecordOpenOutcomeForTest(statusNotFound, opened: false);
            Assert.Equal((false, false), dup);

            // Distinct failure status logs once
            var distinct = PawnIo.RecordOpenOutcomeForTest(statusAccessDenied, opened: false);
            Assert.Equal((true, false), distinct);
            Assert.Equal(statusAccessDenied, PawnIo.LastOpenFailureStatusForTest);

            // Recovery logs once and clears status; subsequent success is silent
            var recovered = PawnIo.RecordOpenOutcomeForTest(0, opened: true);
            Assert.Equal((false, true), recovered);
            Assert.Null(PawnIo.LastOpenFailureStatusForTest);

            var steadyOk = PawnIo.RecordOpenOutcomeForTest(0, opened: true);
            Assert.Equal((false, false), steadyOk);

            // CloseAllChannels must NOT clear LastOpenFailureStatusForTest
            Assert.Equal((true, false), PawnIo.RecordOpenOutcomeForTest(statusNotFound, opened: false));
            PawnIo.CloseAllChannels();
            Assert.Equal(statusNotFound, PawnIo.LastOpenFailureStatusForTest);
            Assert.Equal((false, false), PawnIo.RecordOpenOutcomeForTest(statusNotFound, opened: false));

            // ResetInstalledCache DOES clear LastOpenFailureStatusForTest so next failure logs again
            PawnIo.ResetInstalledCache();
            Assert.Null(PawnIo.LastOpenFailureStatusForTest);
            Assert.Equal((true, false), PawnIo.RecordOpenOutcomeForTest(statusNotFound, opened: false));
        }
        finally
        {
            PawnIo.ResetInstalledCache();
        }
    }

    // -------------------------------------------------------------------------
    // Block D: MainPopupForm, FansPowerForm, ExtraForm UI & Localization
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(0, 25)]
    [InlineData(10, 25)]
    [InlineData(25, 50)]
    [InlineData(40, 50)]
    [InlineData(50, 75)]
    [InlineData(60, 75)]
    [InlineData(75, 100)]
    [InlineData(90, 100)]
    [InlineData(100, 0)]
    public void MainPopupForm_NextRgbBrightnessStep_AdvancesThroughExpectedSteps(int current, int expected)
    {
        Assert.Equal(expected, MainPopupForm.NextRgbBrightnessStep(current));
    }

    [Fact]
    public void MainPopupForm_BannerVisibilityClickDismiss_AndProfileControlsWork()
    {
        Loc.SetCaptureOverride(Loc.English);
        try
        {
            RunOnSta(() =>
            {
                int zeroBannerHeight;
                int zeroBannerPerfHeight;

                // 1) Nitro ANV16-41 without running Acer services: banner hidden, single-color kbd intact
                using (var engineNoBanner = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange, previewAcerServices: false))
                using (var popupNoBanner = new MainPopupForm(engineNoBanner, () => { }, () => { }, () => { }, () => false))
                {
                    ShowOffscreen(popupNoBanner);
                    var banner = GetPrivateField<Panel>(popupNoBanner, "_bannerAcerServices");
                    var secPerf = GetPrivateField<Panel>(popupNoBanner, "_secPerf");
                    var kbdSteps = GetPrivateField<NTileButton[]>(popupNoBanner, "_kbdSteps");
                    var rgbField = typeof(MainPopupForm).GetField("_btnRgbLevel", BindingFlags.Instance | BindingFlags.NonPublic);
                    Assert.NotNull(rgbField);

                    Assert.False(banner.Visible);
                    Assert.Equal(5, kbdSteps.Length);
                    Assert.Null(rgbField!.GetValue(popupNoBanner));

                    zeroBannerHeight = popupNoBanner.ClientSize.Height;
                    zeroBannerPerfHeight = secPerf.Height;
                }

                // 2) Nitro ANV16-41 with running Acer services: banner visible, click -> tab 3, dismiss -> restores exact height
                var openedTabs = new List<int>();
                using (var engineBanner = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange, previewAcerServices: true))
                using (var popupBanner = new MainPopupForm(
                    engineBanner,
                    () => { },
                    () => { },
                    () => { },
                    () => false,
                    openExtraAtTab: tab => openedTabs.Add(tab)))
                {
                    ShowOffscreen(popupBanner);
                    var banner = GetPrivateField<Panel>(popupBanner, "_bannerAcerServices");
                    var lblBanner = GetPrivateField<Label>(popupBanner, "_lblAcerBanner");
                    var btnDismiss = GetPrivateField<Label>(popupBanner, "_btnDismissAcerBanner");
                    var secPerf = GetPrivateField<Panel>(popupBanner, "_secPerf");

                    Assert.True(banner.Visible);
                    Assert.True(popupBanner.ClientSize.Height > zeroBannerHeight);
                    Assert.Equal(zeroBannerPerfHeight, secPerf.Height);

                    InvokeClick(banner);
                    InvokeClick(lblBanner);
                    Assert.Equal(new[] { 3, 3 }, openedTabs);

                    InvokeClick(btnDismiss);
                    Assert.False(banner.Visible);
                    Assert.Equal(zeroBannerHeight, popupBanner.ClientSize.Height);
                }

                // 3) IntelNitroRgbRed: CoolBoost inside _secPerf with InfoBlue, RGB level button tracks RgbEffectsWritable
                using (var engineIntel = new NHelperEngine(previewMode: true, PreviewHardwareProfile.IntelNitroRgbRed))
                using (var popupIntel = new MainPopupForm(engineIntel, () => { }, () => { }, () => { }, () => false))
                {
                    ShowOffscreen(popupIntel);
                    var secPerf = GetPrivateField<Panel>(popupIntel, "_secPerf");
                    var btnCoolBoost = GetPrivateField<NTileButton>(popupIntel, "_btnCoolBoost");
                    var btnRgbLevel = GetPrivateField<NTileButton>(popupIntel, "_btnRgbLevel");

                    Assert.Same(secPerf, btnCoolBoost.Parent);
                    Assert.Equal(NTheme.InfoBlue, btnCoolBoost.ActiveColor);
                    Assert.Equal(engineIntel.RgbEffectsWritable, btnRgbLevel.Enabled);

                    SetPrivateProperty(engineIntel, nameof(NHelperEngine.RgbEffectsWritable), false);
                    popupIntel.RefreshFromEngine();
                    Assert.False(btnRgbLevel.Enabled);
                }
            });
        }
        finally
        {
            Loc.SetCaptureOverride(null);
        }
    }

    [Fact]
    public void FansPowerForm_SmuButtonsContextHeaderAndOptionFormatters_WorkInRussianAndEnglish()
    {
        try
        {
            // Formatter unit assertions across RU and EN
            Loc.SetCaptureOverride(Loc.Russian);
            Assert.Equal("0% — Макс. произв.", FansPowerForm.FormatEppOptionLabel(0));
            Assert.Equal("33% — Производительность", FansPowerForm.FormatEppOptionLabel(33));
            Assert.Equal("50% — Баланс", FansPowerForm.FormatEppOptionLabel(50));
            Assert.Equal("80% — Энергосбережение", FansPowerForm.FormatEppOptionLabel(80));
            Assert.Equal("100% — Макс. экономия", FansPowerForm.FormatEppOptionLabel(100));
            Assert.Equal("60% — Текущий (Windows)", FansPowerForm.FormatEppOptionLabel(60));

            Assert.Equal("Выкл (0)", FansPowerForm.FormatBoostOptionLabel(0));
            Assert.Equal("Вкл (1)", FansPowerForm.FormatBoostOptionLabel(1));
            Assert.Equal("Агрессивный (2)", FansPowerForm.FormatBoostOptionLabel(2));
            Assert.Equal("Эффект. вкл (3)", FansPowerForm.FormatBoostOptionLabel(3));
            Assert.Equal("Эффект. агрессивный (4)", FansPowerForm.FormatBoostOptionLabel(4));
            Assert.Equal("Агрессивный (баз.) (5)", FansPowerForm.FormatBoostOptionLabel(5));
            Assert.Equal("Эффект. агрессивный (баз.) (6)", FansPowerForm.FormatBoostOptionLabel(6));
            Assert.Equal("Режим 7 (7)", FansPowerForm.FormatBoostOptionLabel(7));

            Loc.SetCaptureOverride(Loc.English);
            Assert.Equal("0% — Max Performance", FansPowerForm.FormatEppOptionLabel(0));
            Assert.Equal("33% — Performance", FansPowerForm.FormatEppOptionLabel(33));
            Assert.Equal("50% — Balanced", FansPowerForm.FormatEppOptionLabel(50));
            Assert.Equal("80% — Power Saver", FansPowerForm.FormatEppOptionLabel(80));
            Assert.Equal("100% — Maximum Power Saving", FansPowerForm.FormatEppOptionLabel(100));
            Assert.Equal("60% — Current (Windows)", FansPowerForm.FormatEppOptionLabel(60));

            Assert.Equal("Disabled (0)", FansPowerForm.FormatBoostOptionLabel(0));
            Assert.Equal("Enabled (1)", FansPowerForm.FormatBoostOptionLabel(1));
            Assert.Equal("Aggressive (2)", FansPowerForm.FormatBoostOptionLabel(2));
            Assert.Equal("Efficient Enabled (3)", FansPowerForm.FormatBoostOptionLabel(3));
            Assert.Equal("Efficient Aggressive (4)", FansPowerForm.FormatBoostOptionLabel(4));
            Assert.Equal("Aggressive At Guaranteed (5)", FansPowerForm.FormatBoostOptionLabel(5));
            Assert.Equal("Efficient Aggressive At Guaranteed (6)", FansPowerForm.FormatBoostOptionLabel(6));
            Assert.Equal("Mode 7 (7)", FansPowerForm.FormatBoostOptionLabel(7));

            // STA FansPowerForm checks in EN and RU
            RunOnSta(() =>
            {
                using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange);
                using var form = new FansPowerForm(engine);

                var btns = GetPrivateField<NTileButton?[]>(form, "_smuPresetBtns");
                var lblHeader = GetPrivateField<Label>(form, "_lblSmuPresets");
                Assert.Equal(5, btns.Length);

                // Verify English labels, SubText, non-overlapping bounds, and AC/DC header
                string[] expectedEn = { "Cool", "Low", "Medium", "High", "Limit" };
                for (int i = 0; i < 5; i++)
                {
                    Assert.NotNull(btns[i]);
                    Assert.Equal(expectedEn[i], btns[i]!.Text);
                    Assert.False(string.IsNullOrWhiteSpace(btns[i]!.SubText));
                    if (i > 0)
                        Assert.True(btns[i - 1]!.Right <= btns[i]!.Left, $"Preset button {i - 1} overlaps {i}");
                }
                Assert.Contains(Loc.Get("NH_ModePerformance"), lblHeader.Text);
                Assert.Contains(Loc.Get("NH_PowerSourceAc"), lblHeader.Text);

                SetPrivateProperty(engine, nameof(NHelperEngine.IsAcPower), false);
                form.LoadStateFromEngine();
                Assert.Contains(Loc.Get("NH_PowerSourceDc"), lblHeader.Text);

                // Switch to Russian and verify localized preset labels & header
                Loc.SetCaptureOverride(Loc.Russian);
                form.ApplyLocalization();
                string[] expectedRu = { "Холод", "Низкий", "Средний", "Высокий", "Предел" };
                for (int i = 0; i < 5; i++)
                {
                    Assert.Equal(expectedRu[i], btns[i]!.Text);
                    Assert.False(string.IsNullOrWhiteSpace(btns[i]!.SubText));
                    if (i > 0)
                        Assert.True(btns[i - 1]!.Right <= btns[i]!.Left, $"Preset button {i - 1} overlaps {i} under RU");
                }
                Assert.Contains(Loc.Get("NH_ModePerformance"), lblHeader.Text);
                Assert.Contains(Loc.Get("NH_PowerSourceDc"), lblHeader.Text);
            });
        }
        finally
        {
            Loc.SetCaptureOverride(null);
        }
    }

    [Theory]
    [InlineData("en")]
    [InlineData("ru")]
    public void ExtraForm_PreviewAcerServicesAndCornerDropdown_UseExpectedStatusAndLocalization(string lang)
    {
        Loc.SetCaptureOverride(lang);
        try
        {
            RunOnSta(() =>
            {
                using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange, previewAcerServices: true);
                using var extra = new ExtraForm(engine, () => { });

                var lblAcerStatus = GetPrivateField<Label>(extra, "_lblAcerStatus");
                var cmbCorner = GetPrivateField<NComboBox>(extra, "_cmbCorner");

                Assert.Contains("PSSvc", lblAcerStatus.Text);
                Assert.Equal(NTheme.WarningOnSurface(NTheme.Current), lblAcerStatus.ForeColor);
                Assert.True(NTheme.GetContrastRatio(lblAcerStatus.ForeColor, NTheme.Current.Surface) >= 4.5);

                var expectedCorners = new[]
                {
                    Loc.Get("Loc_CornerTopLeft"),
                    Loc.Get("Loc_CornerTopRight"),
                    Loc.Get("Loc_CornerBottomLeft"),
                    Loc.Get("Loc_CornerBottomRight")
                };
                var actualCorners = Enumerable.Range(0, cmbCorner.Items.Count)
                    .Select(i => cmbCorner.Items[i]?.ToString())
                    .ToArray();
                Assert.Equal(expectedCorners, actualCorners);
            });
        }
        finally
        {
            Loc.SetCaptureOverride(null);
        }
    }

    // -------------------------------------------------------------------------
    // Block E: CpuPowerManager.RestoreEppOriginal
    // -------------------------------------------------------------------------

    [Fact]
    public void CpuPowerManager_RestoreEppOriginal_RestoresCompleteBackupsAndDeletesKeys()
    {
        var scheme1 = new Guid("381b4222-f694-41f0-9685-ff5bb260df2e");
        var backend = new FakePowerSchemeBackend { ActiveScheme = scheme1, WriteSecondaryError = 0 };
        backend.SetSchemeValue(scheme1, CpuPowerManager.EppSettingGuid, ac: 0, dc: 0);
        backend.SetSchemeValue(scheme1, CpuPowerManager.Epp1SettingGuid, ac: 0, dc: 0);

        var store = new FakePowerBackupStore();
        store.TrySaveInt($"CpuEppBackup_{scheme1:D}_AC", 33);
        store.TrySaveInt($"CpuEppBackup_{scheme1:D}_DC", 65);

        var result = CpuPowerManager.RestoreEppOriginal(backend, store);

        Assert.True(result.Success, result.Message);
        Assert.Equal(33u, backend.Values[(scheme1, CpuPowerManager.EppSettingGuid, true)]);
        Assert.Equal(65u, backend.Values[(scheme1, CpuPowerManager.EppSettingGuid, false)]);
        Assert.Equal(33u, backend.Values[(scheme1, CpuPowerManager.Epp1SettingGuid, true)]);
        Assert.Equal(65u, backend.Values[(scheme1, CpuPowerManager.Epp1SettingGuid, false)]);
        Assert.Empty(store.GetValueNames());
        Assert.Contains(scheme1, backend.SetActiveCalls);
    }

    [Fact]
    public void CpuPowerManager_RestoreEppOriginal_RejectsIncompleteSingleSideBackupAndRetainsIt()
    {
        var scheme1 = new Guid("381b4222-f694-41f0-9685-ff5bb260df2e");
        var backend = new FakePowerSchemeBackend { ActiveScheme = scheme1 };
        backend.SetSchemeValue(scheme1, CpuPowerManager.EppSettingGuid, ac: 50, dc: 50);

        var store = new FakePowerBackupStore();
        var acOnlyKey = $"CpuEppBackup_{scheme1:D}_AC";
        store.TrySaveInt(acOnlyKey, 20);

        var result = CpuPowerManager.RestoreEppOriginal(backend, store);

        Assert.False(result.Success);
        Assert.Equal(new[] { acOnlyKey }, store.GetValueNames());
        Assert.Empty(backend.WriteCalls);
    }

    [Fact]
    public void CpuPowerManager_RestoreEppOriginal_PartialFailureAcrossSchemes_DeletesSucceededAndRetainsFailed()
    {
        var scheme1 = new Guid("381b4222-f694-41f0-9685-ff5bb260df2e");
        var scheme2 = new Guid("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");

        var backend = new FakePowerSchemeBackend { ActiveScheme = scheme1 };
        backend.SetSchemeValue(scheme1, CpuPowerManager.EppSettingGuid, ac: 0, dc: 0);
        backend.SetSchemeValue(scheme2, CpuPowerManager.EppSettingGuid, ac: 0, dc: 0);
        backend.FailingPrimaryWriteSchemes.Add(scheme2);

        var store = new FakePowerBackupStore();
        store.TrySaveInt($"CpuEppBackup_{scheme1:D}_AC", 40);
        store.TrySaveInt($"CpuEppBackup_{scheme1:D}_DC", 70);
        var s2AcKey = $"CpuEppBackup_{scheme2:D}_AC";
        var s2DcKey = $"CpuEppBackup_{scheme2:D}_DC";
        store.TrySaveInt(s2AcKey, 25);
        store.TrySaveInt(s2DcKey, 80);

        var result = CpuPowerManager.RestoreEppOriginal(backend, store);

        Assert.False(result.Success);
        Assert.Equal(40u, backend.Values[(scheme1, CpuPowerManager.EppSettingGuid, true)]);
        Assert.Equal(70u, backend.Values[(scheme1, CpuPowerManager.EppSettingGuid, false)]);

        var remaining = store.GetValueNames().OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToArray();
        Assert.Equal(new[] { s2AcKey, s2DcKey }, remaining);
    }

    private sealed class FakePowerBackupStore : CpuPowerManager.IPowerBackupStore
    {
        private readonly Dictionary<string, int> _values = new(StringComparer.OrdinalIgnoreCase);

        public string[] GetValueNames() => _values.Keys.ToArray();
        public int GetInt(string key, int defaultValue) => _values.TryGetValue(key, out var val) ? val : defaultValue;
        public bool TrySaveInt(string key, int value) { _values[key] = value; return true; }
        public void Delete(string key) => _values.Remove(key);
    }

    private sealed class FakePowerSchemeBackend : CpuPowerManager.IPowerSchemeBackend
    {
        public Guid ActiveScheme { get; set; }
        public uint WriteSecondaryError { get; set; } = 2;
        public HashSet<Guid> FailingPrimaryWriteSchemes { get; } = new();
        public Dictionary<(Guid Scheme, Guid Setting, bool IsAc), uint> Values { get; } = new();
        public List<(Guid Scheme, Guid Setting, bool IsAc, uint Value)> WriteCalls { get; } = new();
        public List<Guid> SetActiveCalls { get; } = new();

        public void SetSchemeValue(Guid scheme, Guid setting, uint ac, uint dc)
        {
            Values[(scheme, setting, true)] = ac;
            Values[(scheme, setting, false)] = dc;
        }

        public uint GetActiveScheme(out Guid schemeGuid)
        {
            schemeGuid = ActiveScheme;
            return 0;
        }

        public uint ReadAcValueIndex(Guid schemeGuid, Guid subGroupGuid, Guid powerSettingGuid, out uint valueIndex) =>
            Values.TryGetValue((schemeGuid, powerSettingGuid, true), out valueIndex) ? 0u : 2u;

        public uint ReadDcValueIndex(Guid schemeGuid, Guid subGroupGuid, Guid powerSettingGuid, out uint valueIndex) =>
            Values.TryGetValue((schemeGuid, powerSettingGuid, false), out valueIndex) ? 0u : 2u;

        public uint WriteAcValueIndex(Guid schemeGuid, Guid subGroupGuid, Guid powerSettingGuid, uint valueIndex)
        {
            WriteCalls.Add((schemeGuid, powerSettingGuid, true, valueIndex));
            if (IsSecondary(powerSettingGuid))
            {
                if (WriteSecondaryError != 0) return WriteSecondaryError;
                Values[(schemeGuid, powerSettingGuid, true)] = valueIndex;
                return 0;
            }
            if (FailingPrimaryWriteSchemes.Contains(schemeGuid))
                return 5;
            Values[(schemeGuid, powerSettingGuid, true)] = valueIndex;
            return 0;
        }

        public uint WriteDcValueIndex(Guid schemeGuid, Guid subGroupGuid, Guid powerSettingGuid, uint valueIndex)
        {
            WriteCalls.Add((schemeGuid, powerSettingGuid, false, valueIndex));
            if (IsSecondary(powerSettingGuid))
            {
                if (WriteSecondaryError != 0) return WriteSecondaryError;
                Values[(schemeGuid, powerSettingGuid, false)] = valueIndex;
                return 0;
            }
            if (FailingPrimaryWriteSchemes.Contains(schemeGuid))
                return 5;
            Values[(schemeGuid, powerSettingGuid, false)] = valueIndex;
            return 0;
        }

        public uint SetActiveScheme(Guid schemeGuid)
        {
            SetActiveCalls.Add(schemeGuid);
            return 0;
        }

        public (int ExitCode, string StdOut, string StdErr) RunPowerCfg(string arguments) =>
            (1, string.Empty, "powercfg mock failure");

        private static bool IsSecondary(Guid settingGuid) =>
            settingGuid == CpuPowerManager.Epp1SettingGuid ||
            settingGuid == CpuPowerManager.Boost1SettingGuid;
    }
}
