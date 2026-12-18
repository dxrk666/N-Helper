using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Security;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using NHelper.Engine;
using NHelper.Enums;
using NHelper.Helpers;
using NHelper.Localization;
using NHelper.Managers;
using NHelper.Ui;
using NHelper.Ui.Controls;
using Xunit;

namespace NHelper.Tests;

[Collection("AppEventsStatic")]
public class V130OverlayTests
{
    private static readonly string[] AllOverlaySettingKeys =
    {
        TelemetryOverlayForm.VisibleSettingKey,
        TelemetryOverlayForm.CornerSettingKey,
        TelemetryOverlayForm.OpacitySettingKey,
        TelemetryOverlayForm.ScaleSettingKey,
        TelemetryOverlayForm.ShowCpuSettingKey,
        TelemetryOverlayForm.ShowGpuSettingKey,
        TelemetryOverlayForm.ShowIgpuSettingKey,
        TelemetryOverlayForm.ShowFansSettingKey,
        TelemetryOverlayForm.ShowPowerClockSettingKey
    };

    private static void RunOnSta(Action action)
    {
        Exception? caught = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { caught = ex; }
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

    private static void InvokeProtected(object instance, string methodName, params object[] args)
    {
        var method = instance.GetType().GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        method!.Invoke(instance, args);
    }

    [Fact]
    public void OverlaySettings_ClampsOpacityScaleAndNormalizesAllMetricsDisabled()
    {
        var def = TelemetryOverlayForm.OverlaySettings.Default;
        Assert.Equal(85, def.OpacityPercent);
        Assert.Equal(100, def.ScalePercent);
        Assert.True(def.ShowCpu);
        Assert.True(def.ShowGpu);
        Assert.True(def.ShowIgpu);
        Assert.True(def.ShowFans);
        Assert.True(def.ShowPowerClock);

        // Low/high clamps + all 5 metrics disabled -> forces ShowCpu = true
        var low = TelemetryOverlayForm.OverlaySettings.Create(10, 20, false, false, false, false, false);
        Assert.Equal(40, low.OpacityPercent);
        Assert.Equal(80, low.ScalePercent);
        Assert.True(low.ShowCpu);
        Assert.False(low.ShowGpu);
        Assert.False(low.ShowIgpu);
        Assert.False(low.ShowFans);
        Assert.False(low.ShowPowerClock);

        var high = TelemetryOverlayForm.OverlaySettings.Create(250, 300, false, true, false, false, false);
        Assert.Equal(100, high.OpacityPercent);
        Assert.Equal(150, high.ScalePercent);
        Assert.False(high.ShowCpu);
        Assert.True(high.ShowGpu);

        // HasSameMetrics ignores opacity/scale and compares only the 5 metric flags
        var sameMetrics = high with { OpacityPercent = 55, ScalePercent = 90 };
        Assert.True(high.HasSameMetrics(sameMetrics));
        Assert.False(high.HasSameMetrics(high with { ShowFans = true }));

        using var regGuard = new RegistryValueGuard(AllOverlaySettingKeys);

        // Always verify Load() returns valid normalized bounds even when HKCU is read-only
        var initialLoaded = TelemetryOverlayForm.OverlaySettings.Load();
        Assert.InRange(initialLoaded.OpacityPercent, 40, 100);
        Assert.InRange(initialLoaded.ScalePercent, 80, 150);
        Assert.True(initialLoaded.ShowCpu || initialLoaded.ShowGpu || initialLoaded.ShowIgpu || initialLoaded.ShowFans || initialLoaded.ShowPowerClock);

        // When HKCU is writable on the host, verify real Save/Load round-trip and raw clamping on Load()
        if (SettingsManager.TrySave(TelemetryOverlayForm.OpacitySettingKey, TelemetryOverlayForm.DefaultOpacityPercent))
        {
            var custom = TelemetryOverlayForm.OverlaySettings.Create(65, 125, false, true, false, true, false);
            custom.Save();
            var loaded = TelemetryOverlayForm.OverlaySettings.Load();
            Assert.Equal(custom, loaded);

            // Corrupted/out-of-range raw registry values are clamped & normalized on Load()
            SettingsManager.Save(TelemetryOverlayForm.OpacitySettingKey, 5);
            SettingsManager.Save(TelemetryOverlayForm.ScaleSettingKey, 999);
            SettingsManager.Save(TelemetryOverlayForm.ShowCpuSettingKey, 0);
            SettingsManager.Save(TelemetryOverlayForm.ShowGpuSettingKey, 0);
            SettingsManager.Save(TelemetryOverlayForm.ShowIgpuSettingKey, 0);
            SettingsManager.Save(TelemetryOverlayForm.ShowFansSettingKey, 0);
            SettingsManager.Save(TelemetryOverlayForm.ShowPowerClockSettingKey, 0);

            var normalizedFromReg = TelemetryOverlayForm.OverlaySettings.Load();
            Assert.Equal(40, normalizedFromReg.OpacityPercent);
            Assert.Equal(150, normalizedFromReg.ScalePercent);
            Assert.True(normalizedFromReg.ShowCpu);
            Assert.False(normalizedFromReg.ShowGpu);
            Assert.False(normalizedFromReg.ShowIgpu);
            Assert.False(normalizedFromReg.ShowFans);
            Assert.False(normalizedFromReg.ShowPowerClock);
        }
    }

    [Fact]
    public void OverlaySettings_SettingsBackupManager_RoundTripsAllSevenKeys()
    {
        var input = new Dictionary<string, object?>
        {
            [TelemetryOverlayForm.OpacitySettingKey] = 60,
            [TelemetryOverlayForm.ScaleSettingKey] = 135,
            [TelemetryOverlayForm.ShowCpuSettingKey] = 1,
            [TelemetryOverlayForm.ShowGpuSettingKey] = 0,
            [TelemetryOverlayForm.ShowIgpuSettingKey] = 1,
            [TelemetryOverlayForm.ShowFansSettingKey] = 0,
            [TelemetryOverlayForm.ShowPowerClockSettingKey] = 1
        };

        foreach (var key in input.Keys)
            Assert.False(SettingsBackupManager.IsExcludedKey(key), $"Overlay setting key '{key}' must not be excluded from backups.");

        var json = SettingsBackupManager.SerializeBackup(input);
        var restored = SettingsBackupManager.DeserializeBackup(json);

        Assert.Equal(7, restored.Count);
        Assert.Equal(60, restored[TelemetryOverlayForm.OpacitySettingKey]);
        Assert.Equal(135, restored[TelemetryOverlayForm.ScaleSettingKey]);
        Assert.Equal(1, restored[TelemetryOverlayForm.ShowCpuSettingKey]);
        Assert.Equal(0, restored[TelemetryOverlayForm.ShowGpuSettingKey]);
        Assert.Equal(1, restored[TelemetryOverlayForm.ShowIgpuSettingKey]);
        Assert.Equal(0, restored[TelemetryOverlayForm.ShowFansSettingKey]);
        Assert.Equal(1, restored[TelemetryOverlayForm.ShowPowerClockSettingKey]);
    }

    [Fact]
    public void ComputeBackgroundAlpha_ScalesStrictlyWithinRange()
    {
        Assert.Equal(102, TelemetryOverlayForm.ComputeBackgroundAlpha(0));
        Assert.Equal(102, TelemetryOverlayForm.ComputeBackgroundAlpha(40));
        Assert.Equal(217, TelemetryOverlayForm.ComputeBackgroundAlpha(85));
        Assert.Equal(255, TelemetryOverlayForm.ComputeBackgroundAlpha(100));
        Assert.Equal(255, TelemetryOverlayForm.ComputeBackgroundAlpha(180));

        int prev = TelemetryOverlayForm.ComputeBackgroundAlpha(40);
        for (int pct = 41; pct <= 100; pct++)
        {
            int cur = TelemetryOverlayForm.ComputeBackgroundAlpha(pct);
            Assert.InRange(cur, 102, 255);
            Assert.True(cur >= prev, $"Expected monotonic alpha at {pct}% (prev={prev}, cur={cur}).");
            prev = cur;
        }
    }

    [Fact]
    public void FormatTelemetryLine_HandlesMetricsAntiCheatD3AndNoDanglingSeparators()
    {
        using var tempUnitGuard = new RegistryValueGuard("TemperatureUnit");
        SettingsManager.Save("TemperatureUnit", 0);

        var awakeInput = new TelemetryOverlayForm.OverlayTelemetryInput(
            CpuTempC: 68,
            CpuWatts: 35.4,
            CpuClockMhz: 4200,
            HasDgpu: true,
            DgpuSleepingD3: false,
            DgpuTempC: 61,
            DgpuWatts: 75.2,
            DgpuLoadPct: 88,
            IgpuName: "AMD Radeon 780M Graphics",
            IgpuLoadPct: 14,
            CpuFanRpm: 3200,
            GpuFanRpm: 3400);

        // 1. Defaults (anti-cheat off) match existing layout byte-for-byte
        var fullLine = TelemetryOverlayForm.FormatTelemetryLine(
            awakeInput, TelemetryOverlayForm.OverlaySettings.Default, isAntiCheatPaused: false);
        Assert.Equal("CPU 68°C · 35W · 4.2GHz   |   GPU 61°C · 75W · 88%   |   FAN 3200/3400", fullLine);

        // 2. Anti-cheat paused suppresses PawnIO CPU watts while keeping temp, clock, and NVML GPU
        var acLine = TelemetryOverlayForm.FormatTelemetryLine(
            awakeInput, TelemetryOverlayForm.OverlaySettings.Default, isAntiCheatPaused: true);
        Assert.Equal("CPU 68°C · 4.2GHz   |   GPU 61°C · 75W · 88%   |   FAN 3200/3400", acLine);

        // 3. ShowPowerClock = false strips W & GHz from both CPU and GPU
        var noPowerClock = TelemetryOverlayForm.FormatTelemetryLine(
            awakeInput,
            TelemetryOverlayForm.OverlaySettings.Default with { ShowPowerClock = false },
            isAntiCheatPaused: false);
        Assert.Equal("CPU 68°C   |   GPU 61°C · 88%   |   FAN 3200/3400", noPowerClock);

        // 4. Awake dGPU with ShowGpu=false, ShowIgpu=true displays iGPU load
        var igpuFallbackWhenGpuHidden = TelemetryOverlayForm.FormatTelemetryLine(
            awakeInput,
            TelemetryOverlayForm.OverlaySettings.Create(85, 100, showCpu: true, showGpu: false, showIgpu: true, showFans: false, showPowerClock: false),
            isAntiCheatPaused: false);
        Assert.Equal("CPU 68°C   |   Radeon 780M 14%", igpuFallbackWhenGpuHidden);

        // 5. dGPU sleeping in D3 combinations
        var d3Input = awakeInput with { DgpuSleepingD3 = true, DgpuWatts = null, DgpuLoadPct = null };
        Assert.Equal(
            "CPU 68°C   |   Radeon 780M 14% · dGPU D3",
            TelemetryOverlayForm.FormatTelemetryLine(
                d3Input,
                TelemetryOverlayForm.OverlaySettings.Create(85, 100, true, true, true, false, false),
                isAntiCheatPaused: false));
        Assert.Equal(
            "CPU 68°C   |   dGPU D3",
            TelemetryOverlayForm.FormatTelemetryLine(
                d3Input with { IgpuLoadPct = null },
                TelemetryOverlayForm.OverlaySettings.Create(85, 100, true, true, true, false, false),
                isAntiCheatPaused: false));
        Assert.Equal(
            "CPU 68°C   |   dGPU D3",
            TelemetryOverlayForm.FormatTelemetryLine(
                d3Input,
                TelemetryOverlayForm.OverlaySettings.Create(85, 100, true, true, false, false, false),
                isAntiCheatPaused: false));
        Assert.Equal(
            "CPU 68°C   |   Radeon 780M 14%",
            TelemetryOverlayForm.FormatTelemetryLine(
                d3Input,
                TelemetryOverlayForm.OverlaySettings.Create(85, 100, true, false, true, false, false),
                isAntiCheatPaused: false));

        // 6. No dGPU laptop
        var igpuOnlyInput = awakeInput with { HasDgpu = false, GpuFanRpm = 0 };
        Assert.Equal(
            "Radeon 780M 14%   |   FAN 3200",
            TelemetryOverlayForm.FormatTelemetryLine(
                igpuOnlyInput,
                TelemetryOverlayForm.OverlaySettings.Create(85, 100, false, true, true, true, false),
                isAntiCheatPaused: false));

        // 7. Isolated ShowPowerClock (CPU & GPU off) — no dangling " · " separators
        var isolatedPowerSettings = TelemetryOverlayForm.OverlaySettings.Create(
            85, 100, showCpu: false, showGpu: false, showIgpu: false, showFans: false, showPowerClock: true);
        Assert.Equal(
            "CPU 35W · 4.2GHz · GPU 75W",
            TelemetryOverlayForm.FormatTelemetryLine(awakeInput, isolatedPowerSettings, isAntiCheatPaused: false));
        Assert.Equal(
            "4.2GHz",
            TelemetryOverlayForm.FormatTelemetryLine(d3Input, isolatedPowerSettings, isAntiCheatPaused: true));

        // 8. Non-empty "--" fallback when selected metrics have no data
        var emptyPowerInput = new TelemetryOverlayForm.OverlayTelemetryInput(
            CpuTempC: 0, CpuWatts: null, CpuClockMhz: null,
            HasDgpu: false, DgpuSleepingD3: false, DgpuTempC: 0, DgpuWatts: null, DgpuLoadPct: null,
            IgpuName: null, IgpuLoadPct: null, CpuFanRpm: 0, GpuFanRpm: 0);
        Assert.Equal("--", TelemetryOverlayForm.FormatTelemetryLine(emptyPowerInput, isolatedPowerSettings, isAntiCheatPaused: false));

        // 9. Zero temp formats as "--" and all-false settings normalize to ShowCpu = true
        var allFalse = new TelemetryOverlayForm.OverlaySettings(85, 100, false, false, false, false, false);
        Assert.Equal("CPU --", TelemetryOverlayForm.FormatTelemetryLine(emptyPowerInput, allFalse, isAntiCheatPaused: false));

        // 10. Exhaustive sweep across all 32 metric masks verifying zero dangling separators
        foreach (var sample in new[] { awakeInput, d3Input, igpuOnlyInput, emptyPowerInput })
        {
            foreach (bool acPaused in new[] { false, true })
            {
                for (int mask = 0; mask < 32; mask++)
                {
                    var s = new TelemetryOverlayForm.OverlaySettings(
                        85, 100,
                        ShowCpu: (mask & 1) != 0,
                        ShowGpu: (mask & 2) != 0,
                        ShowIgpu: (mask & 4) != 0,
                        ShowFans: (mask & 8) != 0,
                        ShowPowerClock: (mask & 16) != 0);
                    var line = TelemetryOverlayForm.FormatTelemetryLine(sample, s, acPaused);
                    Assert.False(string.IsNullOrWhiteSpace(line));
                    Assert.False(line.StartsWith(" · ", StringComparison.Ordinal), $"Leading dot separator in '{line}'");
                    Assert.False(line.EndsWith(" · ", StringComparison.Ordinal), $"Trailing dot separator in '{line}'");
                    Assert.False(line.StartsWith("   |   ", StringComparison.Ordinal), $"Leading pipe separator in '{line}'");
                    Assert.False(line.EndsWith("   |   ", StringComparison.Ordinal), $"Trailing pipe separator in '{line}'");
                    Assert.DoesNotContain("· ·", line);
                    Assert.DoesNotContain("|   |", line);
                }
            }
        }
    }

    [Fact]
    public void ComputePlacement_Respects80_100_150ScaleAcrossFourCornersAndSmallScreens()
    {
        var areas = new[]
        {
            new Rectangle(0, 0, 1920, 1152),
            new Rectangle(0, 0, 1280, 960),
            new Rectangle(0, 0, 800, 600),
            new Rectangle(0, 0, 640, 480)
        };
        var corners = new[] { "TopLeft", "TopRight", "BottomLeft", "BottomRight" };
        var scales = new[] { 80, 100, 150 };
        var dpis = new[] { 96, 120, 144 };

        foreach (var area in areas)
        {
            foreach (var dpi in dpis)
            {
                int expectedMargin = (int)Math.Round(14 * Math.Max(0.75f, dpi / 96f));
                foreach (var corner in corners)
                {
                    var placements = new Dictionary<int, TelemetryOverlayForm.OverlayPlacement>();
                    foreach (var scalePct in scales)
                    {
                        float factor = (dpi / 96f) * (scalePct / 100f);
                        var p = TelemetryOverlayForm.ComputePlacement(
                            area,
                            dpi,
                            corner,
                            measuredTextWidth: 380f * factor,
                            measuredTextHeight: 15f * factor,
                            scalePercent: scalePct);

                        Assert.True(p.X >= area.Left, $"X left overflow: {area} dpi={dpi} {corner} scale={scalePct}");
                        Assert.True(p.Y >= area.Top, $"Y top overflow: {area} dpi={dpi} {corner} scale={scalePct}");
                        Assert.True(p.X + p.Width <= area.Right, $"X right overflow: {area} dpi={dpi} {corner} scale={scalePct}");
                        Assert.True(p.Y + p.Height <= area.Bottom, $"Y bottom overflow: {area} dpi={dpi} {corner} scale={scalePct}");

                        // Verify outer margin stays strictly on dpiScale regardless of user scalePercent
                        if (corner is "TopLeft" or "BottomLeft")
                            Assert.Equal(area.Left + expectedMargin, p.X);
                        else
                            Assert.Equal(area.Right - expectedMargin, p.X + p.Width);

                        if (corner is "TopLeft" or "TopRight")
                            Assert.Equal(area.Top + expectedMargin, p.Y);
                        else
                            Assert.Equal(area.Bottom - expectedMargin, p.Y + p.Height);

                        placements[scalePct] = p;
                    }

                    // On large desktop areas where no shrink is needed, 80 < 100 < 150 strictly scales font, height, and Scale
                    if (area.Width >= 1920 && dpi == 96)
                    {
                        Assert.True(placements[80].Scale < placements[100].Scale);
                        Assert.True(placements[100].Scale < placements[150].Scale);
                        Assert.True(placements[80].FontPx < placements[100].FontPx);
                        Assert.True(placements[100].FontPx < placements[150].FontPx);
                        Assert.True(placements[80].Height <= placements[100].Height);
                        Assert.True(placements[100].Height < placements[150].Height);
                    }
                }
            }
        }

        // Verify narrow screen + 144 DPI + 150% scale shrinks on pass 1 and stays clamped on pass 2 (allowShrink: false)
        var smallArea = new Rectangle(0, 0, 640, 480);
        const int highDpi = 144;
        const int maxScale = 150;
        var pass1 = TelemetryOverlayForm.ComputePlacement(
            smallArea,
            highDpi,
            "TopRight",
            measuredTextWidth: 1100f,
            measuredTextHeight: 34f,
            allowShrink: true,
            scalePercent: maxScale);

        Assert.True(pass1.FontPx < 11.5f * 1.5f * 1.5f);
        Assert.True(pass1.X >= 0 && pass1.X + pass1.Width <= 640);
        Assert.True(pass1.Y >= 0 && pass1.Y + pass1.Height <= 480);

        var pass2 = TelemetryOverlayForm.ComputePlacement(
            smallArea,
            highDpi,
            "TopRight",
            measuredTextWidth: 620f,
            measuredTextHeight: 22f,
            baseFontDip: pass1.FontPx / pass1.Scale,
            allowShrink: false,
            scalePercent: maxScale);

        int margin144 = (int)Math.Round(14 * (highDpi / 96f));
        Assert.True(pass2.Width <= 640 - margin144 * 2);
        Assert.True(pass2.Height <= 480 - margin144 * 2);
        Assert.True(pass2.X >= 0 && pass2.X + pass2.Width <= 640);
        Assert.True(pass2.Y >= 0 && pass2.Y + pass2.Height <= 480);
    }

    [Fact]
    public void TelemetryOverlayForm_PreservesAntiCheatWindowFlagsAndShowWithoutActivation()
    {
        const int wsExTopmost = 0x00000008;
        const int wsExTransparent = 0x00000020;
        const int wsExToolWindow = 0x00000080;
        const int wsExLayered = 0x00080000;
        const int wsExNoActivate = 0x08000000;
        const int expectedMask = wsExTopmost | wsExTransparent | wsExToolWindow | wsExLayered | wsExNoActivate;

        using var regGuard = new RegistryValueGuard(AllOverlaySettingKeys);

        RunOnSta(() =>
        {
            using var overlay = new TelemetryOverlayForm(null);

            var cpProp = typeof(Form).GetProperty("CreateParams", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(cpProp);
            var cp = Assert.IsType<CreateParams>(cpProp!.GetValue(overlay));
            Assert.Equal(expectedMask, cp.ExStyle & expectedMask);

            var swaProp = typeof(Form).GetProperty("ShowWithoutActivation", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(swaProp);
            Assert.True(Assert.IsType<bool>(swaProp!.GetValue(overlay)));

            // RefreshFromSettings while inactive is a safe no-op
            overlay.RefreshFromSettings();
            Assert.False(overlay.IsOverlayActive);
            Assert.False(overlay.AreTimersRunning);

            // When active, RefreshFromSettings updates settings live without stopping timers or deactivating
            TelemetryOverlayForm.OverlaySettings.Create(70, 120, true, true, true, true, true).Save();
            overlay.SetOverlayActive(true);
            Assert.True(overlay.IsOverlayActive);
            Assert.True(overlay.AreTimersRunning);

            TelemetryOverlayForm.OverlaySettings.Create(50, 140, true, false, true, true, true).Save();
            overlay.RefreshFromSettings();
            Assert.True(overlay.IsOverlayActive);
            Assert.True(overlay.AreTimersRunning);

            overlay.SetOverlayActive(false);
            Assert.False(overlay.IsOverlayActive);
            Assert.False(overlay.AreTimersRunning);
        });
    }

    [Fact]
    public void ExtraForm_OverlayTab_SlidersCheckboxesLastMetricGuardAndBoundsFit()
    {
        using var regGuard = new RegistryValueGuard(AllOverlaySettingKeys);
        bool registryWritable = SettingsManager.TrySave(
            TelemetryOverlayForm.OpacitySettingKey,
            TelemetryOverlayForm.DefaultOpacityPercent);
        if (registryWritable)
        {
            TelemetryOverlayForm.OverlaySettings.Default.Save();
            SettingsManager.Save(TelemetryOverlayForm.CornerSettingKey, "TopLeft");
        }

        RunOnSta(() =>
        {
            try
            {
                using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange);
                engine.SetOverlayEnabled(true);

                int refreshRequests = 0;
                int toggleRequests = 0;
                engine.RefreshOverlayRequested += () => refreshRequests++;
                engine.ToggleOverlayRequested += _ => toggleRequests++;

                using var extra = new ExtraForm(engine, () => { });
                extra.SelectTab(2);

                var pages = GetPrivateField<Panel[]>(extra, "_pages");
                var page = pages[2];
                var cmbCorner = GetPrivateField<NComboBox>(extra, "_cmbCorner");
                var sldOpacity = GetPrivateField<NSlider>(extra, "_sldOverlayOpacity");
                var lblOpacityVal = GetPrivateField<Label>(extra, "_lblOverlayOpacityVal");
                var sldScale = GetPrivateField<NSlider>(extra, "_sldOverlayScale");
                var lblScaleVal = GetPrivateField<Label>(extra, "_lblOverlayScaleVal");
                var lblNote = GetPrivateField<Label>(extra, "_lblOverlayNote");

                var chkCpu = GetPrivateField<CheckBox>(extra, "_chkOverlayCpu");
                var chkGpu = GetPrivateField<CheckBox>(extra, "_chkOverlayGpu");
                var chkIgpu = GetPrivateField<CheckBox>(extra, "_chkOverlayIgpu");
                var chkFans = GetPrivateField<CheckBox>(extra, "_chkOverlayFans");
                var chkPowerClock = GetPrivateField<CheckBox>(extra, "_chkOverlayPowerClock");
                var allCheckBoxes = new[] { chkCpu, chkGpu, chkIgpu, chkFans, chkPowerClock };

                // Verify initial defaults
                Assert.Equal(4, cmbCorner.Items.Count);
                Assert.Equal(40, sldOpacity.Minimum);
                Assert.Equal(100, sldOpacity.Maximum);
                Assert.Equal(5, sldOpacity.Step);
                Assert.Equal($"{sldOpacity.Value}%", lblOpacityVal.Text);

                Assert.Equal(80, sldScale.Minimum);
                Assert.Equal(150, sldScale.Maximum);
                Assert.Equal(5, sldScale.Step);
                Assert.Equal($"{sldScale.Value}%", lblScaleVal.Text);

                if (registryWritable)
                {
                    Assert.Equal(85, sldOpacity.Value);
                    Assert.Equal("85%", lblOpacityVal.Text);
                    Assert.Equal(100, sldScale.Value);
                    Assert.Equal("100%", lblScaleVal.Text);
                }

                // Verify live drag updates value label before commit, and commit saves + fires RefreshOverlayRequested
                refreshRequests = 0;
                toggleRequests = 0;
                InvokeProtected(sldOpacity, "OnMouseDown", new MouseEventArgs(MouseButtons.Left, 1, 10, sldOpacity.Height / 2, 0));
                Assert.Equal($"{sldOpacity.Value}%", lblOpacityVal.Text);
                Assert.Equal(0, refreshRequests);
                InvokeProtected(sldOpacity, "OnMouseUp", new MouseEventArgs(MouseButtons.Left, 1, 10, sldOpacity.Height / 2, 0));
                Assert.Equal(1, refreshRequests);
                Assert.Equal(0, toggleRequests);
                if (registryWritable)
                    Assert.Equal(sldOpacity.Value, SettingsManager.Get(TelemetryOverlayForm.OpacitySettingKey, -1));

                // Verify keyboard step on Scale slider commits + persists + refreshes
                refreshRequests = 0;
                int scaleBefore = sldScale.Value;
                var stepKey = scaleBefore < sldScale.Maximum ? Keys.Right : Keys.Left;
                int expectedScale = stepKey == Keys.Right ? scaleBefore + 5 : scaleBefore - 5;
                InvokeProtected(sldScale, "OnKeyDown", new KeyEventArgs(stepKey));
                Assert.Equal(expectedScale, sldScale.Value);
                Assert.Equal($"{sldScale.Value}%", lblScaleVal.Text);
                Assert.Equal(1, refreshRequests);
                Assert.Equal(0, toggleRequests);
                if (registryWritable)
                    Assert.Equal(sldScale.Value, SettingsManager.Get(TelemetryOverlayForm.ScaleSettingKey, -1));

                // Ensure all 5 checkboxes start checked before exercising the last-metric guard
                foreach (var cb in allCheckBoxes)
                    cb.Checked = true;

                // Uncheck 4 checkboxes -> succeeds and refreshes live each time
                refreshRequests = 0;
                chkCpu.Checked = false;
                chkGpu.Checked = false;
                chkIgpu.Checked = false;
                chkFans.Checked = false;
                Assert.Equal(4, refreshRequests);
                Assert.Equal(0, toggleRequests);
                Assert.True(chkPowerClock.Checked);
                foreach (var cb in allCheckBoxes)
                    Assert.True(cb.Enabled, "Metric checkboxes must never be disabled.");

                // Attempt to uncheck the 5th (last) checkbox -> reverted to true, stays Enabled, no extra refresh
                refreshRequests = 0;
                chkPowerClock.Checked = false;
                Assert.True(chkPowerClock.Checked);
                Assert.True(chkPowerClock.Enabled);
                Assert.Equal(0, refreshRequests);
                if (registryWritable)
                    Assert.Equal(1, SettingsManager.Get(TelemetryOverlayForm.ShowPowerClockSettingKey, -1));

                // Check bounds, non-overlap, theme ForeColor, and text fit across Dark/Light x EN/RU
                foreach (var theme in new[] { ThemePreference.Dark, ThemePreference.Light })
                {
                    NTheme.SetCaptureOverride(theme);
                    foreach (var lang in new[] { Loc.English, Loc.Russian })
                    {
                        Loc.SetCaptureOverride(lang);
                        extra.ApplyLocalization();
                        extra.ApplyTheme();

                        // All checkboxes retain crisp TextPrimary contrast (never GrayText / disabled) and disable mnemonics so '&' renders literally
                        foreach (var cb in allCheckBoxes)
                        {
                            Assert.True(cb.Enabled);
                            Assert.False(cb.UseMnemonic);
                            Assert.Equal(NTheme.Current.TextPrimary, cb.ForeColor);
                        }

                        var children = page.Controls.Cast<Control>().ToList();
                        Assert.NotEmpty(children);

                        foreach (var c in children)
                        {
                            Assert.True(c.Left >= 0, $"Control {c.GetType().Name} ('{c.Text}') Left < 0 in {theme}/{lang}");
                            Assert.True(c.Top >= 0, $"Control {c.GetType().Name} ('{c.Text}') Top < 0 in {theme}/{lang}");
                            Assert.True(
                                c.Right <= page.ClientSize.Width,
                                $"Control {c.GetType().Name} ('{c.Text}') Right={c.Right} > {page.ClientSize.Width} in {theme}/{lang}");
                            Assert.True(
                                c.Bottom <= page.ClientSize.Height,
                                $"Control {c.GetType().Name} ('{c.Text}') Bottom={c.Bottom} > {page.ClientSize.Height} in {theme}/{lang}");

                            if (c is CheckBox cb)
                            {
                                var textSize = TextRenderer.MeasureText(cb.Text, cb.Font);
                                const int checkGlyphAllowance = 22;
                                Assert.True(
                                    textSize.Width + checkGlyphAllowance <= cb.Width,
                                    $"CheckBox '{cb.Text}' text width {textSize.Width}+{checkGlyphAllowance} exceeds control width {cb.Width} in {lang}");
                            }
                            else if (c is Label lbl && !ReferenceEquals(lbl, lblNote) && !string.IsNullOrEmpty(lbl.Text))
                            {
                                var textSize = TextRenderer.MeasureText(lbl.Text, lbl.Font);
                                Assert.True(
                                    textSize.Width <= lbl.Width,
                                    $"Label '{lbl.Text}' text width {textSize.Width} exceeds control width {lbl.Width} in {lang}");
                            }
                        }

                        // Verify zero overlapping bounding boxes among all controls on Overlay tab
                        for (int i = 0; i < children.Count; i++)
                        {
                            for (int j = i + 1; j < children.Count; j++)
                            {
                                Assert.False(
                                    children[i].Bounds.IntersectsWith(children[j].Bounds),
                                    $"Controls '{children[i].Text}' ({children[i].Bounds}) and '{children[j].Text}' ({children[j].Bounds}) overlap in {theme}/{lang}");
                            }
                        }
                    }
                }
            }
            finally
            {
                NTheme.SetCaptureOverride(null);
                Loc.SetCaptureOverride(null);
            }
        });
    }

    [Fact]
    public void NHelperEngine_OnSettingsImported_RefreshesVisibleOverlayWithoutFlicker()
    {
        using var regGuard = new RegistryValueGuard(AllOverlaySettingKeys);
        bool registryWritable = SettingsManager.TrySave(TelemetryOverlayForm.VisibleSettingKey, 0);
        using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange);

        int refreshEvents = 0;
        var toggleEvents = new List<bool>();
        engine.RefreshOverlayRequested += () => refreshEvents++;
        engine.ToggleOverlayRequested += enabled => toggleEvents.Add(enabled);

        // 1. Active overlay stays enabled across import -> live RefreshOverlayRequested, 0 toggles
        engine.SetOverlayEnabled(true);
        refreshEvents = 0;
        toggleEvents.Clear();

        TelemetryOverlayForm.OverlaySettings.Create(55, 130, true, false, true, true, true).Save();
        AppEvents.RaiseSettingsImported();

        Assert.True(engine.OverlayEnabled);
        Assert.Equal(1, refreshEvents);
        Assert.Empty(toggleEvents);

        // 2. Full JSON backup import while overlay remains visible -> refreshes without toggling
        refreshEvents = 0;
        toggleEvents.Clear();
        var backupJson = SettingsBackupManager.SerializeBackup(new Dictionary<string, object?>
        {
            [TelemetryOverlayForm.VisibleSettingKey] = 1,
            [TelemetryOverlayForm.OpacitySettingKey] = 75,
            [TelemetryOverlayForm.ScaleSettingKey] = 115
        });
        var tempPath = Path.Combine(Path.GetTempPath(), $"nhelper-ov-import-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(tempPath, backupJson);
            var importRes = SettingsBackupManager.ImportFromFile(tempPath);
            Assert.True(importRes.Ok);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }

        Assert.True(engine.OverlayEnabled);
        Assert.Equal(1, refreshEvents);
        Assert.Empty(toggleEvents);

        // 3. Verify all SyncOverlayAfterImport transitions deterministically (even in read-only HKCU sandbox)
        refreshEvents = 0;
        toggleEvents.Clear();
        engine.SyncOverlayAfterImport(prevOverlay: false); // false -> true
        Assert.Equal(0, refreshEvents);
        Assert.Equal(new[] { true }, toggleEvents);

        engine.SetOverlayEnabled(false);
        refreshEvents = 0;
        toggleEvents.Clear();
        engine.SyncOverlayAfterImport(prevOverlay: true); // true -> false
        Assert.Equal(0, refreshEvents);
        Assert.Equal(new[] { false }, toggleEvents);

        // 4. Import keeps overlay OFF -> neither event fires
        refreshEvents = 0;
        toggleEvents.Clear();
        AppEvents.RaiseSettingsImported();

        Assert.False(engine.OverlayEnabled);
        Assert.Equal(0, refreshEvents);
        Assert.Empty(toggleEvents);

        // 5. When HKCU is writable on the host, also verify registry-driven ON->OFF and OFF->ON import toggles
        if (registryWritable)
        {
            engine.SetOverlayEnabled(true);
            refreshEvents = 0;
            toggleEvents.Clear();
            SettingsManager.Save(TelemetryOverlayForm.VisibleSettingKey, 0);
            AppEvents.RaiseSettingsImported();

            Assert.False(engine.OverlayEnabled);
            Assert.Equal(0, refreshEvents);
            Assert.Equal(new[] { false }, toggleEvents);

            refreshEvents = 0;
            toggleEvents.Clear();
            SettingsManager.Save(TelemetryOverlayForm.VisibleSettingKey, 1);
            AppEvents.RaiseSettingsImported();

            Assert.True(engine.OverlayEnabled);
            Assert.Equal(0, refreshEvents);
            Assert.Equal(new[] { true }, toggleEvents);
        }
    }

    private sealed class RegistryValueGuard : IDisposable
    {
        private readonly bool _accessible;
        private readonly bool _subKeyExisted;
        private readonly Dictionary<string, (bool Exists, object? Value, RegistryValueKind Kind)> _saved = new();

        public RegistryValueGuard(params string[] valueNames)
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(AppIdentity.RegPath, writable: false);
                _accessible = true;
                _subKeyExisted = key != null;
                foreach (var name in valueNames)
                {
                    var val = key?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                    _saved[name] = val != null ? (true, val, key!.GetValueKind(name)) : (false, null, RegistryValueKind.Unknown);
                }
            }
            catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException) { _accessible = false; }
        }

        public void Dispose()
        {
            if (!_accessible) return;
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(AppIdentity.RegPath, writable: true);
                if (key == null) return;
                foreach (var (name, entry) in _saved)
                {
                    if (entry.Exists && entry.Value != null) key.SetValue(name, entry.Value, entry.Kind);
                    else key.DeleteValue(name, throwOnMissingValue: false);
                }
                if (!_subKeyExisted && key.ValueCount == 0 && key.SubKeyCount == 0)
                {
                    key.Close();
                    Registry.CurrentUser.DeleteSubKey(AppIdentity.RegPath, throwOnMissingSubKey: false);
                }
            }
            catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException) { }
        }
    }
}
