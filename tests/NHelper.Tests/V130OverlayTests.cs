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
        TelemetryOverlayForm.ShowPowerClockSettingKey,
        TelemetryOverlayForm.StyleSettingKey,
        TelemetryOverlayForm.ColorModeSettingKey,
        TelemetryOverlayForm.ShowGraphSettingKey,
        TelemetryOverlayForm.ShowLoadBarsSettingKey
    };

    private static TelemetryOverlayForm.OverlayTelemetryInput CreateAwakeSample(
        int cpuTempC = 68,
        double? cpuWatts = 35.4,
        int? cpuClockMhz = 4200,
        bool hasDgpu = true,
        bool dgpuSleepingD3 = false,
        int dgpuTempC = 61,
        double? dgpuWatts = 75.2,
        int? dgpuLoadPct = 88,
        string? igpuName = "AMD Radeon 780M Graphics",
        int? igpuLoadPct = 14,
        int cpuFanRpm = 3200,
        int gpuFanRpm = 3400,
        int? cpuLoadPct = 42,
        int? dgpuClockMhz = null) =>
        new(
            CpuTempC: cpuTempC,
            CpuWatts: cpuWatts,
            CpuClockMhz: cpuClockMhz,
            HasDgpu: hasDgpu,
            DgpuSleepingD3: dgpuSleepingD3,
            DgpuTempC: dgpuTempC,
            DgpuWatts: dgpuWatts,
            DgpuLoadPct: dgpuLoadPct,
            IgpuName: igpuName,
            IgpuLoadPct: igpuLoadPct,
            CpuFanRpm: cpuFanRpm,
            GpuFanRpm: gpuFanRpm,
            CpuLoadPct: cpuLoadPct,
            DgpuClockMhz: dgpuClockMhz);

    private static bool ContainsColorNear(
        Bitmap bmp,
        Color target,
        int maxChannelDiff,
        int minAlpha = 80,
        Rectangle? region = null)
    {
        var rect = region ?? new Rectangle(0, 0, bmp.Width, bmp.Height);
        int x0 = Math.Clamp(rect.Left, 0, bmp.Width);
        int y0 = Math.Clamp(rect.Top, 0, bmp.Height);
        int x1 = Math.Clamp(rect.Right, 0, bmp.Width);
        int y1 = Math.Clamp(rect.Bottom, 0, bmp.Height);

        for (int y = y0; y < y1; y++)
        {
            for (int x = x0; x < x1; x++)
            {
                var px = bmp.GetPixel(x, y);
                if (px.A < minAlpha) continue;
                if (Math.Abs(px.R - target.R) <= maxChannelDiff &&
                    Math.Abs(px.G - target.G) <= maxChannelDiff &&
                    Math.Abs(px.B - target.B) <= maxChannelDiff)
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static int CountPixelsWithMinAlpha(Bitmap bmp, int minAlpha)
    {
        int count = 0;
        for (int y = 0; y < bmp.Height; y++)
        {
            for (int x = 0; x < bmp.Width; x++)
            {
                if (bmp.GetPixel(x, y).A >= minAlpha)
                    count++;
            }
        }
        return count;
    }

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

    private static void ShowOffscreen(Form form)
    {
        form.ShowInTaskbar = false;
        form.StartPosition = FormStartPosition.Manual;
        form.Location = new Point(-32000, -32000);
        form.Show();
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
        Assert.Equal(0, TelemetryOverlayForm.MinOpacityPercent);

        var def = TelemetryOverlayForm.OverlaySettings.Default;
        Assert.Equal(85, def.OpacityPercent);
        Assert.Equal(100, def.ScalePercent);
        Assert.True(def.ShowCpu);
        Assert.True(def.ShowGpu);
        Assert.True(def.ShowIgpu);
        Assert.True(def.ShowFans);
        Assert.True(def.ShowPowerClock);
        Assert.Equal(OverlayStyle.Card, def.Style);
        Assert.Equal(OverlayColorMode.Thermal, def.ColorMode);
        Assert.True(def.ShowGraph);
        Assert.True(def.ShowLoadBars);

        // Low/high clamps + out-of-range enum ints (-1, 99) + all 5 metrics disabled -> forces ShowCpu = true
        // EVEN IF ShowGraph == true and ShowLoadBars == true
        var low = TelemetryOverlayForm.OverlaySettings.Create(
            opacityPercent: -10,
            scalePercent: 20,
            showCpu: false,
            showGpu: false,
            showIgpu: false,
            showFans: false,
            showPowerClock: false,
            style: (OverlayStyle)(-1),
            colorMode: (OverlayColorMode)99,
            showGraph: true,
            showLoadBars: true);
        Assert.Equal(0, low.OpacityPercent);
        Assert.Equal(80, low.ScalePercent);
        Assert.True(low.ShowCpu);
        Assert.False(low.ShowGpu);
        Assert.False(low.ShowIgpu);
        Assert.False(low.ShowFans);
        Assert.False(low.ShowPowerClock);
        Assert.Equal(OverlayStyle.Card, low.Style);
        Assert.Equal(OverlayColorMode.Thermal, low.ColorMode);
        Assert.True(low.ShowGraph);
        Assert.True(low.ShowLoadBars);

        // 0% opacity is valid (frameless) and opposite out-of-range enum ints (99, -1) also normalize to defaults
        var zeroOpacityBadEnums = TelemetryOverlayForm.OverlaySettings.Create(
            opacityPercent: 0,
            scalePercent: 100,
            showCpu: false,
            showGpu: true,
            showIgpu: false,
            showFans: false,
            showPowerClock: false,
            style: (OverlayStyle)99,
            colorMode: (OverlayColorMode)(-1),
            showGraph: false,
            showLoadBars: false);
        Assert.Equal(0, zeroOpacityBadEnums.OpacityPercent);
        Assert.Equal(OverlayStyle.Card, zeroOpacityBadEnums.Style);
        Assert.Equal(OverlayColorMode.Thermal, zeroOpacityBadEnums.ColorMode);
        Assert.False(zeroOpacityBadEnums.ShowGraph);
        Assert.False(zeroOpacityBadEnums.ShowLoadBars);

        var high = TelemetryOverlayForm.OverlaySettings.Create(
            opacityPercent: 250,
            scalePercent: 300,
            showCpu: false,
            showGpu: true,
            showIgpu: false,
            showFans: false,
            showPowerClock: false,
            style: OverlayStyle.Compact,
            colorMode: OverlayColorMode.Monochrome,
            showGraph: false,
            showLoadBars: true);
        Assert.Equal(100, high.OpacityPercent);
        Assert.Equal(150, high.ScalePercent);
        Assert.False(high.ShowCpu);
        Assert.True(high.ShowGpu);
        Assert.Equal(OverlayStyle.Compact, high.Style);
        Assert.Equal(OverlayColorMode.Monochrome, high.ColorMode);
        Assert.False(high.ShowGraph);
        Assert.True(high.ShowLoadBars);

        // HasSameMetrics ignores opacity/scale/style/colorMode/graph/loadBars and compares only the 5 metric flags
        var sameMetrics = high with
        {
            OpacityPercent = 55,
            ScalePercent = 90,
            Style = OverlayStyle.Card,
            ColorMode = OverlayColorMode.ThemeAccent,
            ShowGraph = true,
            ShowLoadBars = false
        };
        Assert.True(high.HasSameMetrics(sameMetrics));
        Assert.False(high.HasSameMetrics(high with { ShowFans = true }));

        using var regGuard = new RegistryValueGuard(AllOverlaySettingKeys);

        // Always verify Load() returns valid normalized bounds even when HKCU is read-only
        var initialLoaded = TelemetryOverlayForm.OverlaySettings.Load();
        Assert.InRange(initialLoaded.OpacityPercent, 0, 100);
        Assert.InRange(initialLoaded.ScalePercent, 80, 150);
        Assert.True(Enum.IsDefined(initialLoaded.Style));
        Assert.True(Enum.IsDefined(initialLoaded.ColorMode));
        Assert.True(initialLoaded.ShowCpu || initialLoaded.ShowGpu || initialLoaded.ShowIgpu || initialLoaded.ShowFans || initialLoaded.ShowPowerClock);

        // When HKCU is writable on the host, verify real Save/Load round-trip and raw clamping on Load()
        if (SettingsManager.TrySave(TelemetryOverlayForm.OpacitySettingKey, TelemetryOverlayForm.DefaultOpacityPercent))
        {
            var custom = TelemetryOverlayForm.OverlaySettings.Create(
                opacityPercent: 0,
                scalePercent: 125,
                showCpu: false,
                showGpu: true,
                showIgpu: false,
                showFans: true,
                showPowerClock: false,
                style: OverlayStyle.Compact,
                colorMode: OverlayColorMode.ThemeAccent,
                showGraph: false,
                showLoadBars: false);
            custom.Save();
            var loaded = TelemetryOverlayForm.OverlaySettings.Load();
            Assert.Equal(custom, loaded);

            // Corrupted/out-of-range raw registry values are clamped & normalized on Load()
            SettingsManager.Save(TelemetryOverlayForm.OpacitySettingKey, -5);
            SettingsManager.Save(TelemetryOverlayForm.ScaleSettingKey, 999);
            SettingsManager.Save(TelemetryOverlayForm.ShowCpuSettingKey, 0);
            SettingsManager.Save(TelemetryOverlayForm.ShowGpuSettingKey, 0);
            SettingsManager.Save(TelemetryOverlayForm.ShowIgpuSettingKey, 0);
            SettingsManager.Save(TelemetryOverlayForm.ShowFansSettingKey, 0);
            SettingsManager.Save(TelemetryOverlayForm.ShowPowerClockSettingKey, 0);
            SettingsManager.Save(TelemetryOverlayForm.StyleSettingKey, 99);
            SettingsManager.Save(TelemetryOverlayForm.ColorModeSettingKey, -1);
            SettingsManager.Save(TelemetryOverlayForm.ShowGraphSettingKey, 1);
            SettingsManager.Save(TelemetryOverlayForm.ShowLoadBarsSettingKey, 1);

            var normalizedFromReg = TelemetryOverlayForm.OverlaySettings.Load();
            Assert.Equal(0, normalizedFromReg.OpacityPercent);
            Assert.Equal(150, normalizedFromReg.ScalePercent);
            Assert.True(normalizedFromReg.ShowCpu);
            Assert.False(normalizedFromReg.ShowGpu);
            Assert.False(normalizedFromReg.ShowIgpu);
            Assert.False(normalizedFromReg.ShowFans);
            Assert.False(normalizedFromReg.ShowPowerClock);
            Assert.Equal(OverlayStyle.Card, normalizedFromReg.Style);
            Assert.Equal(OverlayColorMode.Thermal, normalizedFromReg.ColorMode);
            Assert.True(normalizedFromReg.ShowGraph);
            Assert.True(normalizedFromReg.ShowLoadBars);
        }
    }

    [Fact]
    public void OverlaySettings_SettingsBackupManager_RoundTripsAllElevenKeys()
    {
        var input = new Dictionary<string, object?>
        {
            [TelemetryOverlayForm.OpacitySettingKey] = 60,
            [TelemetryOverlayForm.ScaleSettingKey] = 135,
            [TelemetryOverlayForm.ShowCpuSettingKey] = 1,
            [TelemetryOverlayForm.ShowGpuSettingKey] = 0,
            [TelemetryOverlayForm.ShowIgpuSettingKey] = 1,
            [TelemetryOverlayForm.ShowFansSettingKey] = 0,
            [TelemetryOverlayForm.ShowPowerClockSettingKey] = 1,
            [TelemetryOverlayForm.StyleSettingKey] = (int)OverlayStyle.Compact,
            [TelemetryOverlayForm.ColorModeSettingKey] = (int)OverlayColorMode.Monochrome,
            [TelemetryOverlayForm.ShowGraphSettingKey] = 0,
            [TelemetryOverlayForm.ShowLoadBarsSettingKey] = 0
        };

        Assert.Equal(11, input.Count);
        foreach (var key in input.Keys)
            Assert.False(SettingsBackupManager.IsExcludedKey(key), $"Overlay setting key '{key}' must not be excluded from backups.");

        var json = SettingsBackupManager.SerializeBackup(input);
        var restored = SettingsBackupManager.DeserializeBackup(json);

        Assert.Equal(11, restored.Count);
        Assert.Equal(60, restored[TelemetryOverlayForm.OpacitySettingKey]);
        Assert.Equal(135, restored[TelemetryOverlayForm.ScaleSettingKey]);
        Assert.Equal(1, restored[TelemetryOverlayForm.ShowCpuSettingKey]);
        Assert.Equal(0, restored[TelemetryOverlayForm.ShowGpuSettingKey]);
        Assert.Equal(1, restored[TelemetryOverlayForm.ShowIgpuSettingKey]);
        Assert.Equal(0, restored[TelemetryOverlayForm.ShowFansSettingKey]);
        Assert.Equal(1, restored[TelemetryOverlayForm.ShowPowerClockSettingKey]);
        Assert.Equal((int)OverlayStyle.Compact, restored[TelemetryOverlayForm.StyleSettingKey]);
        Assert.Equal((int)OverlayColorMode.Monochrome, restored[TelemetryOverlayForm.ColorModeSettingKey]);
        Assert.Equal(0, restored[TelemetryOverlayForm.ShowGraphSettingKey]);
        Assert.Equal(0, restored[TelemetryOverlayForm.ShowLoadBarsSettingKey]);

        // Full ExportToFile -> overwrite HKCU -> ImportFromFile round-trip when HKCU is writable
        using var regGuard = new RegistryValueGuard(AllOverlaySettingKeys);
        if (SettingsManager.TrySave(TelemetryOverlayForm.OpacitySettingKey, 60))
        {
            var expected = TelemetryOverlayForm.OverlaySettings.Create(
                opacityPercent: 60,
                scalePercent: 135,
                showCpu: true,
                showGpu: false,
                showIgpu: true,
                showFans: false,
                showPowerClock: true,
                style: OverlayStyle.Compact,
                colorMode: OverlayColorMode.Monochrome,
                showGraph: false,
                showLoadBars: false);
            expected.Save();

            var tempPath = Path.Combine(Path.GetTempPath(), $"nhelper-ov11-backup-{Guid.NewGuid():N}.json");
            try
            {
                var exportRes = SettingsBackupManager.ExportToFile(tempPath);
                Assert.True(exportRes.Ok);

                var opposite = TelemetryOverlayForm.OverlaySettings.Create(
                    opacityPercent: 15,
                    scalePercent: 85,
                    showCpu: false,
                    showGpu: true,
                    showIgpu: false,
                    showFans: true,
                    showPowerClock: false,
                    style: OverlayStyle.Card,
                    colorMode: OverlayColorMode.ThemeAccent,
                    showGraph: true,
                    showLoadBars: true);
                opposite.Save();
                Assert.Equal(opposite, TelemetryOverlayForm.OverlaySettings.Load());

                var importRes = SettingsBackupManager.ImportFromFile(tempPath);
                Assert.True(importRes.Ok);
                Assert.Equal(expected, TelemetryOverlayForm.OverlaySettings.Load());
            }
            finally
            {
                if (File.Exists(tempPath)) File.Delete(tempPath);
            }
        }
    }

    [Fact]
    public void ComputeBackgroundAlpha_ScalesStrictlyWithinRange()
    {
        Assert.Equal(0, TelemetryOverlayForm.ComputeBackgroundAlpha(-10));
        Assert.Equal(0, TelemetryOverlayForm.ComputeBackgroundAlpha(0));
        Assert.Equal(102, TelemetryOverlayForm.ComputeBackgroundAlpha(40));
        Assert.Equal(217, TelemetryOverlayForm.ComputeBackgroundAlpha(85));
        Assert.Equal(255, TelemetryOverlayForm.ComputeBackgroundAlpha(100));
        Assert.Equal(255, TelemetryOverlayForm.ComputeBackgroundAlpha(180));

        int prev = TelemetryOverlayForm.ComputeBackgroundAlpha(0);
        for (int pct = 1; pct <= 100; pct++)
        {
            int cur = TelemetryOverlayForm.ComputeBackgroundAlpha(pct);
            Assert.InRange(cur, 0, 255);
            Assert.True(cur >= prev, $"Expected monotonic alpha at {pct}% (prev={prev}, cur={cur}).");
            prev = cur;
        }
    }

    [Theory]
    [InlineData(0, 0, 0, true)]
    [InlineData(1, 3, 1, true)]
    [InlineData(25, 64, 24, true)]
    [InlineData(26, 66, 25, false)]
    [InlineData(85, 217, 82, false)]
    [InlineData(100, 255, 96, false)]
    public void OpacityThresholds_BackgroundBorderShadowAndAccentStrip(
        int opacityPercent,
        int expectedBgAlpha,
        int expectedBorderAlpha,
        bool expectedTextShadow)
    {
        Assert.Equal(expectedBgAlpha, TelemetryOverlayForm.ComputeBackgroundAlpha(opacityPercent));

        int borderAlpha = TelemetryOverlayForm.ComputeBorderAlpha(opacityPercent);
        Assert.Equal(expectedBorderAlpha, borderAlpha);
        if (opacityPercent == 0)
            Assert.Equal(0, borderAlpha);
        else
            Assert.True(borderAlpha > 0, $"Expected border alpha > 0 at {opacityPercent}%.");

        Assert.Equal(expectedTextShadow, TelemetryOverlayForm.ShouldDrawTextShadow(opacityPercent));

        foreach (var mode in new[] { OverlayColorMode.ThemeAccent, OverlayColorMode.Thermal, OverlayColorMode.Monochrome })
        {
            var settings = TelemetryOverlayForm.OverlaySettings.Default with
            {
                OpacityPercent = opacityPercent,
                ColorMode = mode
            };
            bool expectedStrip = opacityPercent > 0 && mode != OverlayColorMode.Monochrome;
            Assert.Equal(expectedStrip, TelemetryOverlayForm.ShouldDrawAccentStrip(settings));
        }
    }

    [Fact]
    public void ColorModes_ThermalStrictCelsiusAndMonochromeNeutrality()
    {
        static void AssertThermalThresholds()
        {
            Assert.Equal(TelemetryOverlayForm.ThermalNormalColor, TelemetryOverlayForm.ResolveThermalColor(null));
            Assert.Equal(TelemetryOverlayForm.ThermalNormalColor, TelemetryOverlayForm.ResolveThermalColor(double.NaN));
            Assert.Equal(TelemetryOverlayForm.ThermalNormalColor, TelemetryOverlayForm.ResolveThermalColor(0.0));
            Assert.Equal(TelemetryOverlayForm.ThermalNormalColor, TelemetryOverlayForm.ResolveThermalColor(79.9));
            Assert.Equal(TelemetryOverlayForm.ThermalAmberColor, TelemetryOverlayForm.ResolveThermalColor(80.0));
            Assert.Equal(TelemetryOverlayForm.ThermalAmberColor, TelemetryOverlayForm.ResolveThermalColor(89.9));
            Assert.Equal(TelemetryOverlayForm.ThermalRedColor, TelemetryOverlayForm.ResolveThermalColor(90.0));
            Assert.Equal(TelemetryOverlayForm.ThermalRedColor, TelemetryOverlayForm.ResolveThermalColor(102.0));
        }

        string tempUnitKey = SettingsProfile.Key("TemperatureUnit");
        using var tempUnitGuard = new RegistryValueGuard(tempUnitKey);
        int prevTempUnit = SettingsManager.Get(tempUnitKey, TemperatureDisplay.Celsius);
        bool tempUnitWritable = false;

        try
        {
            // Lock BrandAccent deterministically to NitroOrange (255, 107, 0) so accent vs thermal pixels never collide
            NTheme.SetAccentCaptureOverride(AccentPreset.NitroOrange);
            var brandAccent = NTheme.BrandAccent;

            // 1. Celsius thresholds
            AssertThermalThresholds();

            // 2. Strict Celsius even when TemperatureDisplay.UseFahrenheit / TemperatureUnit = 1 is active
            tempUnitWritable = SettingsManager.TrySave(tempUnitKey, TemperatureDisplay.Fahrenheit);
            if (tempUnitWritable)
            {
                Assert.True(TemperatureDisplay.UseFahrenheit);
                AssertThermalThresholds();

                // Cool Celsius temps (65°C / 68°C = 149°F / 154°F) must still render ThermalNormalColor, NOT red/amber
                var coolSample = CreateAwakeSample(cpuTempC: 68, dgpuTempC: 65, dgpuLoadPct: 80, cpuLoadPct: 70);
                var thermalSettings = TelemetryOverlayForm.OverlaySettings.Default with
                {
                    Style = OverlayStyle.Card,
                    ColorMode = OverlayColorMode.Thermal,
                    OpacityPercent = 85,
                    ShowGraph = true,
                    ShowLoadBars = true
                };
                float[] hist = { 35f, 45f, 55f, 60f };
                using var coolFahrenheitBmp = TelemetryOverlayForm.RenderPreviewBitmap(thermalSettings, coolSample, hist, hist);
                Assert.True(ContainsColorNear(coolFahrenheitBmp, TelemetryOverlayForm.ThermalNormalColor, maxChannelDiff: 10));
                Assert.False(ContainsColorNear(coolFahrenheitBmp, TelemetryOverlayForm.ThermalAmberColor, maxChannelDiff: 25));
                Assert.False(ContainsColorNear(coolFahrenheitBmp, TelemetryOverlayForm.ThermalRedColor, maxChannelDiff: 25));

                SettingsManager.TrySave(tempUnitKey, TemperatureDisplay.Celsius);
            }

            var hotSample = CreateAwakeSample(cpuTempC: 84, dgpuTempC: 92, dgpuLoadPct: 80, cpuLoadPct: 70);
            float[] cpuHist = { 30f, 35f, 42f, 48f };
            float[] gpuHist = { 60f, 70f, 82f, 95f };

            // 3. ThemeAccent: BrandAccent pixels on left strip & no thermal red/amber/green tinting
            var themeSettings = TelemetryOverlayForm.OverlaySettings.Default with
            {
                Style = OverlayStyle.Card,
                ColorMode = OverlayColorMode.ThemeAccent,
                OpacityPercent = 85,
                ShowGraph = true,
                ShowLoadBars = true
            };
            using (var themeBmp = TelemetryOverlayForm.RenderPreviewBitmap(themeSettings, hotSample, cpuHist, gpuHist))
            {
                var leftStripRegion = new Rectangle(0, themeBmp.Height / 4, 4, Math.Max(1, themeBmp.Height / 2));
                Assert.True(
                    ContainsColorNear(themeBmp, brandAccent, maxChannelDiff: 25, minAlpha: 120, region: leftStripRegion),
                    "ThemeAccent bitmap must render NTheme.BrandAccent pixels on the left accent strip.");
                Assert.False(ContainsColorNear(themeBmp, TelemetryOverlayForm.ThermalRedColor, maxChannelDiff: 25));
                Assert.False(ContainsColorNear(themeBmp, TelemetryOverlayForm.ThermalAmberColor, maxChannelDiff: 25));
                Assert.False(ContainsColorNear(themeBmp, TelemetryOverlayForm.ThermalNormalColor, maxChannelDiff: 25));
            }

            // 4. Thermal: left strip uses BrandAccent while GPU (92°C) renders red and CPU (84°C) renders amber
            var thermalHotSettings = themeSettings with { ColorMode = OverlayColorMode.Thermal };
            using (var thermalBmp = TelemetryOverlayForm.RenderPreviewBitmap(thermalHotSettings, hotSample, cpuHist, gpuHist))
            {
                var leftStripRegion = new Rectangle(0, thermalBmp.Height / 4, 4, Math.Max(1, thermalBmp.Height / 2));
                Assert.True(ContainsColorNear(thermalBmp, brandAccent, maxChannelDiff: 25, minAlpha: 120, region: leftStripRegion));
                Assert.True(ContainsColorNear(thermalBmp, TelemetryOverlayForm.ThermalRedColor, maxChannelDiff: 10));
                Assert.True(ContainsColorNear(thermalBmp, TelemetryOverlayForm.ThermalAmberColor, maxChannelDiff: 10));
            }

            // 5. Monochrome: zero chromatic pixels (neutral cool gray only) and zero BrandAccent/thermal pixels in both Card & Compact
            foreach (var style in new[] { OverlayStyle.Card, OverlayStyle.Compact })
            {
                var monoSettings = themeSettings with { Style = style, ColorMode = OverlayColorMode.Monochrome };
                using var monoBmp = TelemetryOverlayForm.RenderPreviewBitmap(monoSettings, hotSample, cpuHist, gpuHist);

                Assert.False(
                    ContainsColorNear(monoBmp, brandAccent, maxChannelDiff: 60, minAlpha: 32),
                    $"Monochrome {style} bitmap must not contain BrandAccent pixels.");
                Assert.False(
                    ContainsColorNear(monoBmp, TelemetryOverlayForm.ThermalNormalColor, maxChannelDiff: 60, minAlpha: 32),
                    $"Monochrome {style} bitmap must not contain ThermalNormalColor pixels.");
                Assert.False(
                    ContainsColorNear(monoBmp, TelemetryOverlayForm.ThermalAmberColor, maxChannelDiff: 60, minAlpha: 32),
                    $"Monochrome {style} bitmap must not contain ThermalAmberColor pixels.");
                Assert.False(
                    ContainsColorNear(monoBmp, TelemetryOverlayForm.ThermalRedColor, maxChannelDiff: 60, minAlpha: 32),
                    $"Monochrome {style} bitmap must not contain ThermalRedColor pixels.");

                for (int y = 0; y < monoBmp.Height; y++)
                {
                    for (int x = 0; x < monoBmp.Width; x++)
                    {
                        var px = monoBmp.GetPixel(x, y);
                        if (px.A < 64) continue;
                        int spread = Math.Max(px.R, Math.Max(px.G, px.B)) - Math.Min(px.R, Math.Min(px.G, px.B));
                        Assert.True(
                            spread <= 32,
                            $"Monochrome {style} pixel ({x},{y}) is chromatic: ARGB=({px.A},{px.R},{px.G},{px.B}), spread={spread}.");
                    }
                }
            }
        }
        finally
        {
            if (tempUnitWritable)
                SettingsManager.TrySave(tempUnitKey, prevTempUnit);
            NTheme.SetAccentCaptureOverride(null);
        }
    }

    [Fact]
    public void SparklineBuffer_FifoCadenceSleepGapAndSafeRendering()
    {
        Assert.Equal(40, TelemetryOverlayForm.SparklineBuffer.DefaultCapacity);

        var buf = new TelemetryOverlayForm.SparklineBuffer();
        Assert.Equal(40, buf.Capacity);
        Assert.Equal(0, buf.Count);
        Assert.Equal(0, buf.Revision);
        Assert.False(buf.HasValidPoint);
        Assert.Empty(buf.Snapshot());

        // Push 40 items -> full buffer, Revision strictly increments on every push
        long prevRev = buf.Revision;
        for (int i = 1; i <= 40; i++)
        {
            buf.Push(i);
            Assert.True(buf.Revision > prevRev);
            prevRev = buf.Revision;
        }
        Assert.Equal(40, buf.Count);
        Assert.True(buf.HasValidPoint);
        var full40 = buf.Snapshot();
        Assert.Equal(40, full40.Length);
        Assert.Equal(1f, full40[0]);
        Assert.Equal(40f, full40[^1]);

        // Push 5 more items -> FIFO eviction of oldest 5 (1..5), retaining 6..45
        for (int i = 41; i <= 45; i++)
        {
            buf.Push(i);
            Assert.True(buf.Revision > prevRev);
            prevRev = buf.Revision;
        }
        Assert.Equal(40, buf.Count);
        var evicted = buf.Snapshot();
        Assert.Equal(6f, evicted[0]);
        Assert.Equal(45f, evicted[^1]);
        Span<float> copyBuf = stackalloc float[40];
        Assert.Equal(40, buf.CopyTo(copyBuf));
        Assert.Equal(6f, copyBuf[0]);
        Assert.Equal(45f, copyBuf[39]);

        // Clear() wipes all samples (simulating PawnIo.IsAntiCheatPaused transition) and increments Revision
        long revBeforeClear = buf.Revision;
        buf.Clear();
        Assert.Equal(0, buf.Count);
        Assert.False(buf.HasValidPoint);
        Assert.Empty(buf.Snapshot());
        Assert.Equal(revBeforeClear + 1, buf.Revision);

        // float.NaN gaps (simulating transient DgpuSleepingD3) preserve preceding valid GPU watts
        var gpuBuf = new TelemetryOverlayForm.SparklineBuffer();
        gpuBuf.Push(55f);
        gpuBuf.Push(62f);
        gpuBuf.Push(float.NaN);
        gpuBuf.Push(float.PositiveInfinity); // non-finite sanitized to NaN
        gpuBuf.Push(70f);
        Assert.Equal(5, gpuBuf.Count);
        Assert.True(gpuBuf.HasValidPoint);
        var gSnap = gpuBuf.Snapshot();
        Assert.Equal(55f, gSnap[0]);
        Assert.Equal(62f, gSnap[1]);
        Assert.True(float.IsNaN(gSnap[2]));
        Assert.True(float.IsNaN(gSnap[3]));
        Assert.Equal(70f, gSnap[4]);

        // Buffer containing only NaN entries reports HasValidPoint == false
        var nanOnlyBuf = new TelemetryOverlayForm.SparklineBuffer();
        nanOnlyBuf.Push(float.NaN);
        nanOnlyBuf.Push(float.NaN);
        Assert.Equal(2, nanOnlyBuf.Count);
        Assert.False(nanOnlyBuf.HasValidPoint);

        // TryRecord cadence & sleep/resume gap behavior
        var timedBuf = new TelemetryOverlayForm.SparklineBuffer();
        Assert.True(timedBuf.TryRecord(30f, nowTickMs: 10_000, fromPeriodicTimer: false));
        Assert.Equal(1, timedBuf.Count);
        long revAfterFirst = timedBuf.Revision;

        // Off-cadence non-timer pushes < 1200ms apart are rejected
        Assert.False(timedBuf.TryRecord(35f, nowTickMs: 10_500, fromPeriodicTimer: false));
        Assert.False(timedBuf.TryRecord(36f, nowTickMs: 11_199, fromPeriodicTimer: false));
        Assert.Equal(1, timedBuf.Count);
        Assert.Equal(revAfterFirst, timedBuf.Revision);

        // Non-timer push at >= 1200ms is accepted
        Assert.True(timedBuf.TryRecord(37f, nowTickMs: 11_200, fromPeriodicTimer: false));
        Assert.Equal(2, timedBuf.Count);

        // Periodic timer tick is always accepted even if < 1200ms after a non-timer push
        Assert.True(timedBuf.TryRecord(40f, nowTickMs: 11_400, fromPeriodicTimer: true));
        Assert.Equal(3, timedBuf.Count);

        // Exact 60_000ms boundary preserves history
        Assert.True(timedBuf.TryRecord(42f, nowTickMs: 71_400, fromPeriodicTimer: true));
        Assert.Equal(4, timedBuf.Count);

        // Sleep/resume gap (> 60_000ms) clears stale history before pushing the fresh sample
        Assert.True(timedBuf.TryRecord(25f, nowTickMs: 131_401, fromPeriodicTimer: true));
        Assert.Equal(1, timedBuf.Count);
        Assert.Equal(new[] { 25f }, timedBuf.Snapshot());

        // Safe rendering via RenderPreviewBitmap with 0 points, 1 point, all-NaN, and NaN-interleaved arrays
        var cardSettings = TelemetryOverlayForm.OverlaySettings.Default with
        {
            Style = OverlayStyle.Card,
            ShowGraph = true,
            ShowPowerClock = true
        };
        var sample = CreateAwakeSample();

        using (var bmp0 = TelemetryOverlayForm.RenderPreviewBitmap(cardSettings, sample, ReadOnlySpan<float>.Empty, ReadOnlySpan<float>.Empty))
        {
            Assert.True(bmp0.Width > 0 && bmp0.Height > 0);
        }

        using (var bmp1 = TelemetryOverlayForm.RenderPreviewBitmap(cardSettings, sample, new[] { 42f }, new[] { 68f }))
        {
            Assert.True(bmp1.Width > 0 && bmp1.Height > 0);
        }

        using (var bmpInterleaved = TelemetryOverlayForm.RenderPreviewBitmap(
            cardSettings,
            sample,
            new[] { float.NaN, 30f, float.NaN, 40f, 45f, float.NaN, 50f, float.NaN },
            new[] { 65f, float.NaN, float.NaN, 75f, 80f, float.NaN }))
        {
            Assert.True(bmpInterleaved.Width > 0 && bmpInterleaved.Height > 0);
        }

        using (var bmpAllNan = TelemetryOverlayForm.RenderPreviewBitmap(
            cardSettings,
            sample,
            new[] { float.NaN, float.NaN },
            new[] { float.NaN, float.NaN }))
        {
            Assert.True(bmpAllNan.Width > 0 && bmpAllNan.Height > 0);
        }
    }

    [Fact]
    public void ComputeCpuLoadPercent_HandlesValidDeltasBoundariesAndInvalidCounters()
    {
        // Valid delta subtracting idle from kernel: idle=250, kernel=500, user=500 -> total=1000, busy=750 -> 75%
        Assert.Equal(75, TelemetryOverlayForm.ComputeCpuLoadPercent(0, 0, 0, 250, 500, 500));
        Assert.Equal(75, TelemetryOverlayForm.ComputeCpuLoadPercent(1000, 2000, 3000, 1250, 2500, 3500));

        // 0% (all idle: kernelDelta == idleDelta, userDelta == 0)
        Assert.Equal(0, TelemetryOverlayForm.ComputeCpuLoadPercent(100, 200, 50, 600, 700, 50));

        // 100% (zero idle)
        Assert.Equal(100, TelemetryOverlayForm.ComputeCpuLoadPercent(100, 200, 50, 100, 400, 350));

        // Zero total delta -> null
        Assert.Null(TelemetryOverlayForm.ComputeCpuLoadPercent(100, 200, 50, 100, 200, 50));

        // Counter rollback (cur < prev) on any of the three counters -> null
        Assert.Null(TelemetryOverlayForm.ComputeCpuLoadPercent(100, 200, 50, 99, 300, 100));
        Assert.Null(TelemetryOverlayForm.ComputeCpuLoadPercent(100, 200, 50, 150, 199, 100));
        Assert.Null(TelemetryOverlayForm.ComputeCpuLoadPercent(100, 200, 50, 150, 300, 49));

        // idleDelta > total -> null
        Assert.Null(TelemetryOverlayForm.ComputeCpuLoadPercent(100, 200, 50, 700, 500, 100));

        // ulong addition overflow -> null
        Assert.Null(TelemetryOverlayForm.ComputeCpuLoadPercent(0, 0, 0, 0, ulong.MaxValue, 10));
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
            GpuFanRpm: 3400,
            DgpuClockMhz: 1845);

        // 1. Defaults (anti-cheat off): GPU | CPU | FAN order
        var fullLine = TelemetryOverlayForm.FormatTelemetryLine(
            awakeInput, TelemetryOverlayForm.OverlaySettings.Default, isAntiCheatPaused: false);
        Assert.Equal("GPU 61°C · 75W · 1845MHz · 88%   |   CPU 68°C · 35W · 4.2GHz   |   FAN 3200/3400", fullLine);

        // 2. Anti-cheat paused suppresses PawnIO CPU watts while keeping temp, clock, and NVML GPU
        var acLine = TelemetryOverlayForm.FormatTelemetryLine(
            awakeInput, TelemetryOverlayForm.OverlaySettings.Default, isAntiCheatPaused: true);
        Assert.Equal("GPU 61°C · 75W · 1845MHz · 88%   |   CPU 68°C · 4.2GHz   |   FAN 3200/3400", acLine);

        // 3. ShowPowerClock = false strips W, MHz & GHz from both GPU and CPU
        var noPowerClock = TelemetryOverlayForm.FormatTelemetryLine(
            awakeInput,
            TelemetryOverlayForm.OverlaySettings.Default with { ShowPowerClock = false },
            isAntiCheatPaused: false);
        Assert.Equal("GPU 61°C · 88%   |   CPU 68°C   |   FAN 3200/3400", noPowerClock);

        // 3b. Non-positive or null DgpuClockMhz hides clock without dangling separators
        foreach (int? invalidClock in new int?[] { 0, -100, null })
        {
            var noClockLine = TelemetryOverlayForm.FormatTelemetryLine(
                awakeInput with { DgpuClockMhz = invalidClock },
                TelemetryOverlayForm.OverlaySettings.Default,
                isAntiCheatPaused: false);
            Assert.Equal("GPU 61°C · 75W · 88%   |   CPU 68°C · 35W · 4.2GHz   |   FAN 3200/3400", noClockLine);
            Assert.DoesNotContain(" ·  · ", noClockLine);
        }

        // 3c. DgpuSleepingD3 = true hides DgpuClockMhz even if a stale clock value is present
        Assert.Equal(
            "Radeon 780M 14% · dGPU D3   |   CPU 68°C · 35W · 4.2GHz   |   FAN 3200/3400",
            TelemetryOverlayForm.FormatTelemetryLine(
                awakeInput with { DgpuSleepingD3 = true, DgpuWatts = null, DgpuLoadPct = null, DgpuClockMhz = 1845 },
                TelemetryOverlayForm.OverlaySettings.Default,
                isAntiCheatPaused: false));

        // 4. Awake dGPU with ShowGpu=false, ShowIgpu=true displays iGPU load before CPU
        var igpuFallbackWhenGpuHidden = TelemetryOverlayForm.FormatTelemetryLine(
            awakeInput,
            TelemetryOverlayForm.OverlaySettings.Create(85, 100, showCpu: true, showGpu: false, showIgpu: true, showFans: false, showPowerClock: false),
            isAntiCheatPaused: false);
        Assert.Equal("Radeon 780M 14%   |   CPU 68°C", igpuFallbackWhenGpuHidden);

        // 5. dGPU sleeping in D3 combinations (GPU/iGPU/dGPU D3 before CPU)
        var d3Input = awakeInput with { DgpuSleepingD3 = true, DgpuWatts = null, DgpuLoadPct = null };
        Assert.Equal(
            "Radeon 780M 14% · dGPU D3   |   CPU 68°C",
            TelemetryOverlayForm.FormatTelemetryLine(
                d3Input,
                TelemetryOverlayForm.OverlaySettings.Create(85, 100, true, true, true, false, false),
                isAntiCheatPaused: false));
        Assert.Equal(
            "dGPU D3   |   CPU 68°C",
            TelemetryOverlayForm.FormatTelemetryLine(
                d3Input with { IgpuLoadPct = null },
                TelemetryOverlayForm.OverlaySettings.Create(85, 100, true, true, true, false, false),
                isAntiCheatPaused: false));
        Assert.Equal(
            "dGPU D3   |   CPU 68°C",
            TelemetryOverlayForm.FormatTelemetryLine(
                d3Input,
                TelemetryOverlayForm.OverlaySettings.Create(85, 100, true, true, false, false, false),
                isAntiCheatPaused: false));
        Assert.Equal(
            "Radeon 780M 14%   |   CPU 68°C",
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

        // 7. Standalone power when ShowPowerClock && !ShowCpu && !ShowGpu (with FAN last)
        var isolatedPowerSettings = TelemetryOverlayForm.OverlaySettings.Create(
            85, 100, showCpu: false, showGpu: false, showIgpu: false, showFans: false, showPowerClock: true);
        Assert.Equal(
            "CPU 35W · 4.2GHz · GPU 75W",
            TelemetryOverlayForm.FormatTelemetryLine(awakeInput, isolatedPowerSettings, isAntiCheatPaused: false));
        Assert.Equal(
            "4.2GHz",
            TelemetryOverlayForm.FormatTelemetryLine(d3Input, isolatedPowerSettings, isAntiCheatPaused: true));
        Assert.Equal(
            "Radeon 780M 14%   |   CPU 35W · 4.2GHz · GPU 75W   |   FAN 3200/3400",
            TelemetryOverlayForm.FormatTelemetryLine(
                awakeInput,
                TelemetryOverlayForm.OverlaySettings.Create(85, 100, showCpu: false, showGpu: false, showIgpu: true, showFans: true, showPowerClock: true),
                isAntiCheatPaused: false));

        // 8. Non-empty "--" fallback when selected metrics have no data
        var emptyPowerInput = new TelemetryOverlayForm.OverlayTelemetryInput(
            CpuTempC: 0, CpuWatts: null, CpuClockMhz: null,
            HasDgpu: false, DgpuSleepingD3: false, DgpuTempC: 0, DgpuWatts: null, DgpuLoadPct: null,
            IgpuName: null, IgpuLoadPct: null, CpuFanRpm: 0, GpuFanRpm: 0);
        Assert.Equal("--", TelemetryOverlayForm.FormatTelemetryLine(emptyPowerInput, isolatedPowerSettings, isAntiCheatPaused: false));

        // 9. Zero temp formats as "--" and all-false settings normalize to ShowCpu = true
        var allFalse = new TelemetryOverlayForm.OverlaySettings(85, 100, false, false, false, false, false);
        Assert.Equal("CPU --", TelemetryOverlayForm.FormatTelemetryLine(emptyPowerInput, allFalse, isAntiCheatPaused: false));

        // 10. Exhaustive sweep across all 32 metric masks x 4 hardware scenarios x 2 anti-cheat states verifying zero dangling separators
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
    public void RenderPreviewBitmap_WidthStabilityD3AntiCheatDegenerateMasksAndFrameless()
    {
        float[] cpuHist = { 32f, 38f, 44f, 41f };
        float[] gpuHist = { 70f, 82f, 95f, 99f };

        // 1. Fixed width stability: 99W / 950 RPM / 950MHz vs 100W / 1050 RPM / 2550MHz produce IDENTICAL bitmap Width in BOTH Compact and Card
        var sampleLowDigits = CreateAwakeSample(
            cpuTempC: 68, cpuWatts: 99, cpuClockMhz: 4200,
            dgpuTempC: 61, dgpuWatts: 99, dgpuLoadPct: 9,
            cpuFanRpm: 950, gpuFanRpm: 950, cpuLoadPct: 9, dgpuClockMhz: 950);
        var sampleHighDigits = CreateAwakeSample(
            cpuTempC: 99, cpuWatts: 100, cpuClockMhz: 5200,
            dgpuTempC: 99, dgpuWatts: 100, dgpuLoadPct: 100,
            cpuFanRpm: 1050, gpuFanRpm: 1050, cpuLoadPct: 100, dgpuClockMhz: 2550);

        foreach (var style in new[] { OverlayStyle.Compact, OverlayStyle.Card })
        {
            var settings = TelemetryOverlayForm.OverlaySettings.Default with { Style = style };
            using var bmpA = TelemetryOverlayForm.RenderPreviewBitmap(settings, sampleLowDigits, cpuHist, gpuHist);
            using var bmpB = TelemetryOverlayForm.RenderPreviewBitmap(settings, sampleHighDigits, cpuHist, gpuHist);
            Assert.True(bmpA.Width > 0 && bmpA.Height > 0);
            Assert.Equal(bmpA.Width, bmpB.Width);
            Assert.Equal(bmpA.Height, bmpB.Height);
        }

        // 2. dGPU D3 with AMD iGPU (IgpuLoadPct = 18) AND with Intel iGPU (IgpuLoadPct = null) render cleanly
        var d3AmdIgpu = CreateAwakeSample(
            dgpuSleepingD3: true, dgpuTempC: 0, dgpuWatts: null, dgpuLoadPct: null,
            igpuName: "AMD Radeon 780M Graphics", igpuLoadPct: 18, gpuFanRpm: 0);
        var d3IntelIgpu = d3AmdIgpu with { IgpuName = null, IgpuLoadPct = null };

        foreach (var style in new[] { OverlayStyle.Compact, OverlayStyle.Card })
        {
            var settings = TelemetryOverlayForm.OverlaySettings.Default with { Style = style };
            using var bmpAmd = TelemetryOverlayForm.RenderPreviewBitmap(settings, d3AmdIgpu, cpuHist, ReadOnlySpan<float>.Empty);
            using var bmpIntel = TelemetryOverlayForm.RenderPreviewBitmap(settings, d3IntelIgpu, cpuHist, ReadOnlySpan<float>.Empty);
            Assert.True(bmpAmd.Width > 0 && bmpAmd.Height > 0);
            Assert.True(bmpIntel.Width > 0 && bmpIntel.Height > 0);
        }

        // 3. isAntiCheatPaused == true: CPU watts & CPU sparkline hidden; combined with DgpuSleepingD3 collapses sparkline panel completely
        var cardSettings = TelemetryOverlayForm.OverlaySettings.Default with
        {
            Style = OverlayStyle.Card,
            ShowGraph = true,
            ShowPowerClock = true
        };
        var awakeSample = CreateAwakeSample();
        using (var bmpAcAwake = TelemetryOverlayForm.RenderPreviewBitmap(cardSettings, awakeSample, cpuHist, gpuHist, isAntiCheatPaused: true))
        using (var bmpNormalD3 = TelemetryOverlayForm.RenderPreviewBitmap(cardSettings, d3AmdIgpu, cpuHist, ReadOnlySpan<float>.Empty, isAntiCheatPaused: false))
        using (var bmpAcD3 = TelemetryOverlayForm.RenderPreviewBitmap(cardSettings, d3AmdIgpu, cpuHist, ReadOnlySpan<float>.Empty, isAntiCheatPaused: true))
        {
            Assert.True(bmpAcAwake.Width > 0 && bmpAcAwake.Height > 0);
            Assert.True(bmpNormalD3.Width > 0 && bmpNormalD3.Height > 0);
            Assert.True(bmpAcD3.Width > 0 && bmpAcD3.Height > 0);
            Assert.True(
                bmpAcD3.Width < bmpNormalD3.Width,
                $"Expected AC+D3 width ({bmpAcD3.Width}) < normal D3 width ({bmpNormalD3.Width}) when CPU watts & sparkline collapse.");
            Assert.True(
                bmpAcD3.Width < bmpAcAwake.Width,
                $"Expected AC+D3 width ({bmpAcD3.Width}) < AC+awake GPU graph width ({bmpAcAwake.Width}).");
        }

        // 4. Degenerate metric masks in Card mode (ShowFans-only, ShowPowerClock-only, single visible row, Intel CpuWatts/CpuLoadPct null, full 32-mask loop)
        var fansOnly = TelemetryOverlayForm.OverlaySettings.Create(85, 100, false, false, false, true, false, OverlayStyle.Card);
        var powerOnly = TelemetryOverlayForm.OverlaySettings.Create(85, 100, false, false, false, false, true, OverlayStyle.Card);
        var singleCpuRow = TelemetryOverlayForm.OverlaySettings.Create(85, 100, true, false, false, false, false, OverlayStyle.Card);
        var singleGpuRow = TelemetryOverlayForm.OverlaySettings.Create(85, 100, false, true, false, false, false, OverlayStyle.Card);
        var intelNoCpuWattsOrLoad = CreateAwakeSample(cpuWatts: null, cpuLoadPct: null, igpuName: null, igpuLoadPct: null);

        using (var bmpTwoRow = TelemetryOverlayForm.RenderPreviewBitmap(cardSettings, awakeSample, cpuHist, gpuHist))
        using (var bmpFansOnly = TelemetryOverlayForm.RenderPreviewBitmap(fansOnly, awakeSample, cpuHist, gpuHist))
        using (var bmpPowerOnly = TelemetryOverlayForm.RenderPreviewBitmap(powerOnly, awakeSample, cpuHist, gpuHist))
        using (var bmpSingleCpu = TelemetryOverlayForm.RenderPreviewBitmap(singleCpuRow, awakeSample, cpuHist, gpuHist))
        using (var bmpSingleGpu = TelemetryOverlayForm.RenderPreviewBitmap(singleGpuRow, awakeSample, cpuHist, gpuHist))
        using (var bmpIntel = TelemetryOverlayForm.RenderPreviewBitmap(cardSettings, intelNoCpuWattsOrLoad, ReadOnlySpan<float>.Empty, gpuHist))
        {
            Assert.True(bmpFansOnly.Width > 0 && bmpFansOnly.Height > 0);
            Assert.True(bmpPowerOnly.Width > 0 && bmpPowerOnly.Height > 0);
            Assert.True(bmpSingleCpu.Width > 0 && bmpSingleCpu.Height > 0);
            Assert.True(bmpSingleGpu.Width > 0 && bmpSingleGpu.Height > 0);
            Assert.True(bmpIntel.Width > 0 && bmpIntel.Height > 0);
            Assert.True(bmpSingleCpu.Height < bmpTwoRow.Height, "Single visible CPU row should be shorter than two-row Card.");
            Assert.True(bmpSingleGpu.Height < bmpTwoRow.Height, "Single visible GPU row should be shorter than two-row Card.");
        }

        for (int mask = 0; mask < 32; mask++)
        {
            var s = new TelemetryOverlayForm.OverlaySettings(
                85, 100,
                ShowCpu: (mask & 1) != 0,
                ShowGpu: (mask & 2) != 0,
                ShowIgpu: (mask & 4) != 0,
                ShowFans: (mask & 8) != 0,
                ShowPowerClock: (mask & 16) != 0,
                Style: OverlayStyle.Card,
                ColorMode: OverlayColorMode.Thermal,
                ShowGraph: true,
                ShowLoadBars: true);
            using var bmp = TelemetryOverlayForm.RenderPreviewBitmap(s, awakeSample, cpuHist, gpuHist);
            Assert.True(bmp.Width > 0 && bmp.Height > 0, $"Card mask {mask} produced empty bitmap.");
        }

        // 5. Opacity == 0% frameless mode: corners have Alpha == 0, left accent strip absent, opaque text/shadow pixels present
        foreach (var style in new[] { OverlayStyle.Compact, OverlayStyle.Card })
        {
            var frameless = TelemetryOverlayForm.OverlaySettings.Default with
            {
                Style = style,
                ColorMode = OverlayColorMode.ThemeAccent,
                OpacityPercent = 0
            };
            using var bmp = TelemetryOverlayForm.RenderPreviewBitmap(frameless, awakeSample, cpuHist, gpuHist);
            Assert.Equal(0, bmp.GetPixel(0, 0).A);
            Assert.Equal(0, bmp.GetPixel(bmp.Width - 1, 0).A);
            Assert.Equal(0, bmp.GetPixel(0, bmp.Height - 1).A);
            Assert.Equal(0, bmp.GetPixel(bmp.Width - 1, bmp.Height - 1).A);
            Assert.Equal(0, bmp.GetPixel(0, bmp.Height / 2).A);
            Assert.True(
                CountPixelsWithMinAlpha(bmp, minAlpha: 180) > 20,
                $"Frameless {style} (0% opacity) must still render opaque text/shadow pixels.");
        }
    }

    [Fact]
    public void RenderPreviewBitmap_CardStyle_DisplaysAndHidesDgpuClockCorrectly()
    {
        float[] cpuHist = { 32f, 38f, 44f, 41f };
        float[] gpuHist = { 70f, 82f, 95f, 99f };
        var cardSettings = TelemetryOverlayForm.OverlaySettings.Default with
        {
            Style = OverlayStyle.Card,
            ShowGraph = true,
            ShowPowerClock = true,
            ShowLoadBars = true
        };

        var withClock = CreateAwakeSample(dgpuClockMhz: 2430);
        var withNullClock = withClock with { DgpuClockMhz = null };
        var withZeroClock = withClock with { DgpuClockMhz = 0 };
        var withNegClock = withClock with { DgpuClockMhz = -100 };
        var d3WithStaleClock = withClock with
        {
            DgpuSleepingD3 = true,
            DgpuTempC = 0,
            DgpuWatts = null,
            DgpuLoadPct = null,
            GpuFanRpm = 0,
            DgpuClockMhz = 2430
        };

        using var bmpWithClock = TelemetryOverlayForm.RenderPreviewBitmap(cardSettings, withClock, cpuHist, gpuHist);
        using var bmpNullClock = TelemetryOverlayForm.RenderPreviewBitmap(cardSettings, withNullClock, cpuHist, gpuHist);
        using var bmpZeroClock = TelemetryOverlayForm.RenderPreviewBitmap(cardSettings, withZeroClock, cpuHist, gpuHist);
        using var bmpNegClock = TelemetryOverlayForm.RenderPreviewBitmap(cardSettings, withNegClock, cpuHist, gpuHist);
        using var bmpNoPowerClock = TelemetryOverlayForm.RenderPreviewBitmap(
            cardSettings with { ShowPowerClock = false }, withClock, cpuHist, gpuHist);
        using var bmpD3StaleClock = TelemetryOverlayForm.RenderPreviewBitmap(
            cardSettings, d3WithStaleClock, cpuHist, ReadOnlySpan<float>.Empty);
        using var bmpD3NullClock = TelemetryOverlayForm.RenderPreviewBitmap(
            cardSettings, d3WithStaleClock with { DgpuClockMhz = null }, cpuHist, ReadOnlySpan<float>.Empty);
        using var bmpAcAwake = TelemetryOverlayForm.RenderPreviewBitmap(
            cardSettings, withClock, cpuHist, gpuHist, isAntiCheatPaused: true);
        using var bmpAcD3 = TelemetryOverlayForm.RenderPreviewBitmap(
            cardSettings, d3WithStaleClock, cpuHist, ReadOnlySpan<float>.Empty, isAntiCheatPaused: true);

        Assert.True(
            bmpWithClock.Width > bmpNullClock.Width,
            $"Card with DgpuClockMhz=2430 ({bmpWithClock.Width}) should be wider than DgpuClockMhz=null ({bmpNullClock.Width}).");
        Assert.Equal(bmpNullClock.Width, bmpZeroClock.Width);
        Assert.Equal(bmpNullClock.Width, bmpNegClock.Width);
        Assert.True(
            bmpWithClock.Width > bmpNoPowerClock.Width,
            $"Card with ShowPowerClock=true ({bmpWithClock.Width}) should be wider than ShowPowerClock=false ({bmpNoPowerClock.Width}).");
        Assert.True(
            bmpWithClock.Width > bmpD3StaleClock.Width,
            $"Card awake with clock ({bmpWithClock.Width}) should be wider than D3 ({bmpD3StaleClock.Width}).");
        Assert.Equal(bmpD3NullClock.Width, bmpD3StaleClock.Width);
        Assert.True(
            bmpAcD3.Width < bmpAcAwake.Width,
            $"Expected AC+D3 width ({bmpAcD3.Width}) < AC+awake width ({bmpAcAwake.Width}).");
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
    public void ComputePlacementForPreview_CompactAndCard_RespectsScaleCornersDpiAndNarrowClamp()
    {
        var sample = CreateAwakeSample();
        float[] cpuHist = { 30f, 35f, 40f, 45f };
        float[] gpuHist = { 65f, 75f, 80f, 85f };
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

        foreach (var style in new[] { OverlayStyle.Compact, OverlayStyle.Card })
        {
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
                            var settings = TelemetryOverlayForm.OverlaySettings.Default with
                            {
                                Style = style,
                                ScalePercent = scalePct
                            };
                            var p = TelemetryOverlayForm.ComputePlacementForPreview(
                                settings,
                                sample,
                                cpuHist,
                                gpuHist,
                                area,
                                dpi,
                                corner,
                                isAntiCheatPaused: false,
                                allowShrink: true);

                            Assert.True(p.X >= area.Left, $"{style} X left overflow: {area} dpi={dpi} {corner} scale={scalePct}");
                            Assert.True(p.Y >= area.Top, $"{style} Y top overflow: {area} dpi={dpi} {corner} scale={scalePct}");
                            Assert.True(p.X + p.Width <= area.Right, $"{style} X right overflow: {area} dpi={dpi} {corner} scale={scalePct}");
                            Assert.True(p.Y + p.Height <= area.Bottom, $"{style} Y bottom overflow: {area} dpi={dpi} {corner} scale={scalePct}");

                            if (corner is "TopLeft" or "BottomLeft")
                                Assert.Equal(area.Left + expectedMargin, p.X);
                            else
                                Assert.Equal(area.Right - expectedMargin, p.X + p.Width);

                            if (corner is "TopLeft" or "TopRight")
                                Assert.Equal(area.Top + expectedMargin, p.Y);
                            else
                                Assert.Equal(area.Bottom - expectedMargin, p.Y + p.Height);

                            float contentScale = Math.Max(0.75f, dpi / 96f) * (scalePct / 100f);
                            float fit = p.Scale / contentScale;
                            Assert.True(fit <= 1.0001f, $"{style} expected fit <= 1.0 but got {fit} at {area} dpi={dpi} scale={scalePct}");

                            placements[scalePct] = p;
                        }

                        // Monotonic 80 < 100 < 150 scaling on desktop 1920x1152 @ 96 DPI
                        if (area.Width >= 1920 && dpi == 96)
                        {
                            Assert.True(placements[80].Scale < placements[100].Scale);
                            Assert.True(placements[100].Scale < placements[150].Scale);
                            Assert.True(placements[80].Width < placements[100].Width);
                            Assert.True(placements[100].Width < placements[150].Width);
                            Assert.True(placements[80].Height < placements[100].Height);
                            Assert.True(placements[100].Height < placements[150].Height);
                            Assert.True(placements[80].FontPx < placements[100].FontPx);
                            Assert.True(placements[100].FontPx < placements[150].FontPx);
                        }
                    }
                }
            }

            // Explicit narrow 640x480 @ 144 DPI at 150% verification: shrinks cleanly with fit < 1.0 and stays strictly within margins
            var narrowArea = new Rectangle(0, 0, 640, 480);
            const int highDpi = 144;
            const int maxScale = 150;
            int margin144 = (int)Math.Round(14 * (highDpi / 96f));
            float expectedContentScale = (highDpi / 96f) * (maxScale / 100f);
            var narrowSettings = TelemetryOverlayForm.OverlaySettings.Default with
            {
                Style = style,
                ScalePercent = maxScale
            };

            foreach (var corner in corners)
            {
                var p = TelemetryOverlayForm.ComputePlacementForPreview(
                    narrowSettings,
                    sample,
                    cpuHist,
                    gpuHist,
                    narrowArea,
                    highDpi,
                    corner,
                    isAntiCheatPaused: false,
                    allowShrink: true);

                float fit = p.Scale / expectedContentScale;
                Assert.True(fit > 0f && fit < 1.0f, $"Expected {style} narrow 640x480@144DPI 150% to shrink (fit={fit}).");
                Assert.True(p.Width <= narrowArea.Width - margin144 * 2);
                Assert.True(p.Height <= narrowArea.Height - margin144 * 2);
                Assert.True(p.X >= narrowArea.Left && p.X + p.Width <= narrowArea.Right);
                Assert.True(p.Y >= narrowArea.Top && p.Y + p.Height <= narrowArea.Bottom);
            }
        }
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
                ShowOffscreen(extra);
                extra.SelectTab(2);

                var pages = GetPrivateField<Panel[]>(extra, "_pages");
                var page = pages[2];
                var cmbStyle = GetPrivateField<NComboBox>(extra, "_cmbOverlayStyle");
                var cmbColorMode = GetPrivateField<NComboBox>(extra, "_cmbOverlayColorMode");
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
                var chkShowGraph = GetPrivateField<CheckBox>(extra, "_chkOverlayShowGraph");
                var chkShowLoadBars = GetPrivateField<CheckBox>(extra, "_chkOverlayShowLoadBars");

                var allCheckBoxes = new[] { chkCpu, chkGpu, chkIgpu, chkFans, chkPowerClock, chkShowGraph, chkShowLoadBars };

                // Verify initial defaults and control counts
                Assert.Equal(2, cmbStyle.Items.Count);
                Assert.Equal(3, cmbColorMode.Items.Count);
                Assert.Equal(4, cmbCorner.Items.Count);
                Assert.Equal(0, sldOpacity.Minimum);
                Assert.Equal(100, sldOpacity.Maximum);
                Assert.Equal(5, sldOpacity.Step);
                Assert.Equal($"{sldOpacity.Value}%", lblOpacityVal.Text);

                Assert.Equal(80, sldScale.Minimum);
                Assert.Equal(150, sldScale.Maximum);
                Assert.Equal(5, sldScale.Step);
                Assert.Equal($"{sldScale.Value}%", lblScaleVal.Text);

                if (registryWritable)
                {
                    Assert.Equal((int)OverlayStyle.Card, cmbStyle.SelectedIndex);
                    Assert.Equal((int)OverlayColorMode.Thermal, cmbColorMode.SelectedIndex);
                    Assert.True(chkShowGraph.Checked);
                    Assert.True(chkShowLoadBars.Checked);
                    Assert.True(chkShowGraph.Visible);
                    Assert.True(chkShowLoadBars.Visible);
                    Assert.Equal(85, sldOpacity.Value);
                    Assert.Equal("85%", lblOpacityVal.Text);
                    Assert.Equal(100, sldScale.Value);
                    Assert.Equal("100%", lblScaleVal.Text);
                }

                // Verify Style (Compact <-> Card) toggles ShowGraph & ShowLoadBars Visible while persisting & refreshing without toggling overlay
                cmbStyle.SelectedIndex = (int)OverlayStyle.Card;
                Assert.True(chkShowGraph.Visible);
                Assert.True(chkShowLoadBars.Visible);

                refreshRequests = 0;
                toggleRequests = 0;
                cmbStyle.SelectedIndex = (int)OverlayStyle.Compact;
                Assert.False(chkShowGraph.Visible);
                Assert.False(chkShowLoadBars.Visible);
                Assert.True(chkShowGraph.Enabled);
                Assert.True(chkShowLoadBars.Enabled);
                Assert.False(chkShowGraph.UseMnemonic);
                Assert.False(chkShowLoadBars.UseMnemonic);
                Assert.Equal(1, refreshRequests);
                Assert.Equal(0, toggleRequests);
                if (registryWritable)
                    Assert.Equal((int)OverlayStyle.Compact, SettingsManager.Get(TelemetryOverlayForm.StyleSettingKey, -1));

                cmbStyle.SelectedIndex = (int)OverlayStyle.Card;
                Assert.True(chkShowGraph.Visible);
                Assert.True(chkShowLoadBars.Visible);
                Assert.Equal(2, refreshRequests);
                Assert.Equal(0, toggleRequests);
                if (registryWritable)
                    Assert.Equal((int)OverlayStyle.Card, SettingsManager.Get(TelemetryOverlayForm.StyleSettingKey, -1));

                // Verify ColorMode change persists & raises RefreshOverlayRequested without ToggleOverlayRequested
                refreshRequests = 0;
                toggleRequests = 0;
                int nextColorIdx = cmbColorMode.SelectedIndex == (int)OverlayColorMode.Monochrome
                    ? (int)OverlayColorMode.ThemeAccent
                    : (int)OverlayColorMode.Monochrome;
                cmbColorMode.SelectedIndex = nextColorIdx;
                Assert.Equal(1, refreshRequests);
                Assert.Equal(0, toggleRequests);
                if (registryWritable)
                    Assert.Equal(nextColorIdx, SettingsManager.Get(TelemetryOverlayForm.ColorModeSettingKey, -1));

                // Verify ShowGraph & ShowLoadBars persist & raise RefreshOverlayRequested without ToggleOverlayRequested
                refreshRequests = 0;
                toggleRequests = 0;
                bool origGraph = chkShowGraph.Checked;
                bool origBars = chkShowLoadBars.Checked;
                chkShowGraph.Checked = !origGraph;
                chkShowLoadBars.Checked = !origBars;
                Assert.Equal(2, refreshRequests);
                Assert.Equal(0, toggleRequests);
                if (registryWritable)
                {
                    Assert.Equal(chkShowGraph.Checked ? 1 : 0, SettingsManager.Get(TelemetryOverlayForm.ShowGraphSettingKey, -1));
                    Assert.Equal(chkShowLoadBars.Checked ? 1 : 0, SettingsManager.Get(TelemetryOverlayForm.ShowLoadBarsSettingKey, -1));
                }

                // Restore ShowGraph & ShowLoadBars to true so we explicitly verify the 5-metric guard while both are checked
                chkShowGraph.Checked = true;
                chkShowLoadBars.Checked = true;

                // Verify live drag updates value label before commit, and commit saves + fires RefreshOverlayRequested
                refreshRequests = 0;
                toggleRequests = 0;
                int dragX = sldOpacity.Value > 50 ? 10 : Math.Max(10, sldOpacity.Width - 10);
                InvokeProtected(sldOpacity, "OnMouseDown", new MouseEventArgs(MouseButtons.Left, 1, dragX, sldOpacity.Height / 2, 0));
                Assert.Equal($"{sldOpacity.Value}%", lblOpacityVal.Text);
                Assert.Equal(0, refreshRequests);
                InvokeProtected(sldOpacity, "OnMouseUp", new MouseEventArgs(MouseButtons.Left, 1, dragX, sldOpacity.Height / 2, 0));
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

                // Ensure all 5 metric checkboxes + ShowGraph + ShowLoadBars start checked before exercising the 5-metric guard
                foreach (var cb in allCheckBoxes)
                    cb.Checked = true;
                Assert.True(chkShowGraph.Checked);
                Assert.True(chkShowLoadBars.Checked);

                // Uncheck 4 metric checkboxes -> succeeds and refreshes live each time
                refreshRequests = 0;
                chkCpu.Checked = false;
                chkGpu.Checked = false;
                chkIgpu.Checked = false;
                chkFans.Checked = false;
                Assert.Equal(4, refreshRequests);
                Assert.Equal(0, toggleRequests);
                Assert.True(chkPowerClock.Checked);
                foreach (var cb in allCheckBoxes)
                    Assert.True(cb.Enabled, "Overlay checkboxes must never be disabled.");

                // Attempt to uncheck the 5th (last) metric checkbox -> STILL vetoed EVEN WHEN ShowGraph == true & ShowLoadBars == true
                refreshRequests = 0;
                chkPowerClock.Checked = false;
                Assert.True(chkPowerClock.Checked);
                Assert.True(chkPowerClock.Enabled);
                Assert.Equal(0, refreshRequests);
                if (registryWritable)
                    Assert.Equal(1, SettingsManager.Get(TelemetryOverlayForm.ShowPowerClockSettingKey, -1));

                // Check bounds, non-overlap, theme ForeColor, Compact<->Card visibility, and text fit across Dark/Light x EN/RU
                foreach (var theme in new[] { ThemePreference.Dark, ThemePreference.Light })
                {
                    NTheme.SetCaptureOverride(theme);
                    foreach (var lang in new[] { Loc.English, Loc.Russian })
                    {
                        Loc.SetCaptureOverride(lang);

                        // Verify in both Card (options visible) and Compact (options hidden)
                        foreach (var style in new[] { OverlayStyle.Card, OverlayStyle.Compact })
                        {
                            cmbStyle.SelectedIndex = (int)style;
                            extra.ApplyLocalization();
                            extra.ApplyTheme();

                            bool expectCardOptionsVisible = style == OverlayStyle.Card;
                            Assert.Equal(expectCardOptionsVisible, chkShowGraph.Visible);
                            Assert.Equal(expectCardOptionsVisible, chkShowLoadBars.Visible);

                            // All 7 checkboxes retain crisp TextPrimary contrast, Enabled == true, and UseMnemonic == false in BOTH themes
                            foreach (var cb in allCheckBoxes)
                            {
                                Assert.True(cb.Enabled);
                                Assert.False(cb.UseMnemonic);
                                Assert.Equal(NTheme.Current.TextPrimary, cb.ForeColor);
                            }

                            // Inspect ALL controls on page (including hidden ones!)
                            var children = page.Controls.Cast<Control>().ToList();
                            Assert.NotEmpty(children);

                            foreach (var c in children)
                            {
                                Assert.True(c.Left >= 0, $"Control {c.GetType().Name} ('{c.Text}') Left < 0 in {theme}/{lang}/{style}");
                                Assert.True(c.Top >= 0, $"Control {c.GetType().Name} ('{c.Text}') Top < 0 in {theme}/{lang}/{style}");
                                Assert.True(
                                    c.Right <= page.ClientSize.Width,
                                    $"Control {c.GetType().Name} ('{c.Text}') Right={c.Right} > {page.ClientSize.Width} in {theme}/{lang}/{style}");
                                Assert.True(
                                    c.Bottom <= page.ClientSize.Height,
                                    $"Control {c.GetType().Name} ('{c.Text}') Bottom={c.Bottom} > {page.ClientSize.Height} in {theme}/{lang}/{style}");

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

                            // Verify zero overlapping bounding boxes among ALL controls (including hidden ones) on Overlay tab
                            for (int i = 0; i < children.Count; i++)
                            {
                                for (int j = i + 1; j < children.Count; j++)
                                {
                                    Assert.False(
                                        children[i].Bounds.IntersectsWith(children[j].Bounds),
                                        $"Controls '{children[i].Text}' ({children[i].Bounds}) and '{children[j].Text}' ({children[j].Bounds}) overlap in {theme}/{lang}/{style}");
                                }
                            }
                        }
                    }
                }

                // Verify a fresh ExtraForm loads non-default Style, ColorMode, ShowGraph, ShowLoadBars, and 0% Opacity from registry
                if (registryWritable)
                {
                    TelemetryOverlayForm.OverlaySettings.Create(
                        opacityPercent: 0,
                        scalePercent: 115,
                        showCpu: true,
                        showGpu: true,
                        showIgpu: true,
                        showFans: true,
                        showPowerClock: true,
                        style: OverlayStyle.Compact,
                        colorMode: OverlayColorMode.Monochrome,
                        showGraph: false,
                        showLoadBars: false).Save();

                    using var reloaded = new ExtraForm(engine, () => { });
                    ShowOffscreen(reloaded);
                    reloaded.SelectTab(2);
                    Assert.Equal((int)OverlayStyle.Compact, GetPrivateField<NComboBox>(reloaded, "_cmbOverlayStyle").SelectedIndex);
                    Assert.Equal((int)OverlayColorMode.Monochrome, GetPrivateField<NComboBox>(reloaded, "_cmbOverlayColorMode").SelectedIndex);
                    Assert.Equal(0, GetPrivateField<NSlider>(reloaded, "_sldOverlayOpacity").Value);
                    Assert.Equal("0%", GetPrivateField<Label>(reloaded, "_lblOverlayOpacityVal").Text);

                    var reloadedGraph = GetPrivateField<CheckBox>(reloaded, "_chkOverlayShowGraph");
                    var reloadedBars = GetPrivateField<CheckBox>(reloaded, "_chkOverlayShowLoadBars");
                    Assert.False(reloadedGraph.Checked);
                    Assert.False(reloadedBars.Checked);
                    Assert.False(reloadedGraph.Visible);
                    Assert.False(reloadedBars.Visible);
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
            if (registryWritable)
            {
                Assert.True(importRes.Ok);
            }
            else
            {
                Assert.False(importRes.Ok);
                Assert.Equal(0, refreshEvents);
                Assert.Empty(toggleEvents);

                var store = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                var memRes = SettingsBackupManager.ImportFromFile(
                    tempPath,
                    () => new Dictionary<string, object?>(store, StringComparer.OrdinalIgnoreCase),
                    (k, v) => { store[k] = v; return true; },
                    k => store.Remove(k),
                    AppEvents.RaiseSettingsImported);
                Assert.True(memRes.Ok);
            }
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
