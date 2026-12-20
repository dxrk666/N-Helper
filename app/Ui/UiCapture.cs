using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Windows.Forms;
using NHelper.Engine;
using NHelper.Enums;
using NHelper.Localization;

namespace NHelper.Ui;

/// <summary>
/// Offscreen visual screenshot capture:
/// --capture &lt;target&gt; &lt;output.png&gt; [dark|light] [ru|en] [orange|red|blue|emerald] [amd|intel-rgb|predator|igpu] [services|services-disabled]
/// Targets: main, side-by-side, fans-cpu, fans-gpu, fans-pawn, extra, extra-profiles, extra-keys,
/// extra-overlay, extra-system, extra-look, osd, logo, overlay-compact, overlay-card, overlay-card-d3, overlay-frameless.
/// Uses in-memory theme/accent/language overrides so live HKCU\Software\NHelper settings are never modified.
/// </summary>
public static class UiCapture
{
    public static int Run(
        string target,
        string outputPath,
        string? themeArg = null,
        string? langArg = null,
        string? accentArg = null,
        string? profileArg = null,
        string? servicesArg = null)
    {
        try
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            bool isLight = string.Equals(themeArg, "light", StringComparison.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(themeArg))
            {
                NTheme.SetCaptureOverride(
                    isLight
                        ? ThemePreference.Light
                        : ThemePreference.Dark);
            }

            if (!string.IsNullOrWhiteSpace(accentArg))
                NTheme.SetAccentCaptureOverride(NTheme.ParseAccentPreset(accentArg));

            if (!string.IsNullOrWhiteSpace(langArg))
                Loc.SetCaptureOverride(langArg);

            var hwProfile = (profileArg ?? "amd").Trim().ToLowerInvariant() switch
            {
                "intel-rgb" or "intel" => PreviewHardwareProfile.IntelNitroRgbRed,
                "predator" => PreviewHardwareProfile.PredatorBlue,
                "igpu" => PreviewHardwareProfile.IgpuOnly,
                _ => PreviewHardwareProfile.AmdNitroOrange
            };

            var dir = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);

            string key = target.Trim().ToLowerInvariant();
            if (TryRenderOverlayTarget(key, outputPath, isLight, accentArg))
                return 0;

            var servicesMode = (servicesArg ?? string.Empty).Trim().ToLowerInvariant() switch
            {
                "services" or "acer-services" or "banner" or "services-running" => PreviewAcerServicesMode.Running,
                "services-disabled" or "acer-services-disabled" or "disabled-services" or "services-stopped" => PreviewAcerServicesMode.Disabled,
                _ => PreviewAcerServicesMode.None
            };

            using var engine = new NHelperEngine(previewMode: true, previewProfile: hwProfile, previewAcerServicesMode: servicesMode);

            if (key == "osd")
            {
                using var osd = new OsdForm();
                using var bmp = osd.RenderToastBitmap(
                    Loc.Get("Loc_ModePerformance"),
                    $"{AppIdentity.ProductName} · {engine.ModelName}",
                    NTheme.GetModeColor(PowerProfile.Performance),
                    1.5f);
                bmp.Save(outputPath, ImageFormat.Png);
                return 0;
            }

            if (key == "logo")
            {
                using var bmp = NLogoRenderer.RenderBadgeBitmap(256, NTheme.Current.Accent);
                bmp.Save(outputPath, ImageFormat.Png);
                return 0;
            }

            if (key == "side-by-side")
            {
                using var main = new MainPopupForm(engine, () => { }, () => { }, () => { }, () => false);
                using var fans = new FansPowerForm(engine);
                using var bMain = RenderFormToBitmap(main);
                using var bFans = RenderFormToBitmap(fans);

                int pad = 20;
                int gap = 14;
                int totalW = pad * 2 + bFans.Width + gap + bMain.Width;
                int totalH = pad * 2 + Math.Max(bFans.Height, bMain.Height);
                using var combined = new Bitmap(totalW, totalH, PixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(combined))
                {
                    g.Clear(NTheme.Current.IsDark ? NTheme.Current.ChartBg : NTheme.Current.Surface);
                    g.DrawImage(bFans, pad, totalH - pad - bFans.Height);
                    g.DrawImage(bMain, pad + bFans.Width + gap, totalH - pad - bMain.Height);
                }
                combined.Save(outputPath, ImageFormat.Png);
                return 0;
            }

            Form form = key switch
            {
                "main" => new MainPopupForm(engine, () => { }, () => { }, () => { }, () => false),
                "fans-cpu" => CreateFans(engine, 0),
                "fans-cpu-warn" => CreateFans(engine, 0, overlayWarning: true),
                "fans-gpu" => CreateFans(engine, 1),
                "fans-pawn" => CreateFans(engine, 2),
                "extra" => CreateExtra(engine, 3),
                "extra-profiles" => CreateExtra(engine, 0),
                "extra-keys" => CreateExtra(engine, 1),
                "extra-overlay" => CreateExtra(engine, 2),
                "extra-system" => CreateExtra(engine, 3),
                "extra-look" => CreateExtra(engine, 4),
                _ => new MainPopupForm(engine, () => { }, () => { }, () => { }, () => false)
            };

            using (form)
            {
                using var bmp = RenderFormToBitmap(form);
                bmp.Save(outputPath, ImageFormat.Png);
            }
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"UiCapture failed: {ex}");
            return 1;
        }
        finally
        {
            NTheme.SetCaptureOverride(null);
            NTheme.SetAccentCaptureOverride(null);
            Loc.SetCaptureOverride(null);
        }
    }

    private static FansPowerForm CreateFans(NHelperEngine engine, int tab, bool overlayWarning = false)
    {
        var f = new FansPowerForm(engine);
        if (overlayWarning)
            f.SetOverlayWarningForCapture(true);
        f.SelectTab(tab);
        return f;
    }

    private static ExtraForm CreateExtra(NHelperEngine engine, int tab)
    {
        var f = new ExtraForm(engine, () => { });
        f.SelectTab(tab);
        return f;
    }

    private static Bitmap RenderFormToBitmap(Form form)
    {
        form.StartPosition = FormStartPosition.Manual;
        form.Location = new Point(-32000, -32000);
        form.ShowInTaskbar = false;
        form.Show();
        form.Location = new Point(-32000, -32000);
        form.PerformLayout();
        form.Refresh();
        Application.DoEvents();

        var bmp = new Bitmap(Math.Max(1, form.ClientSize.Width), Math.Max(1, form.ClientSize.Height), PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
            g.Clear(NTheme.Current.Surface);

        for (int i = form.Controls.Count - 1; i >= 0; i--)
        {
            var c = form.Controls[i];
            if (!c.Visible || c.Width <= 0 || c.Height <= 0) continue;
            c.DrawToBitmap(bmp, c.Bounds);
        }

        form.Hide();
        return bmp;
    }

    private static bool TryRenderOverlayTarget(string key, string outputPath, bool isLight, string? accentArg)
    {
        if (key is not ("overlay-compact" or "overlay-card" or "overlay-card-d3" or "overlay-frameless"))
            return false;

        // Ensure theme and accent overrides are always populated in memory so NTheme.BrandAccent never reads HKCU.
        NTheme.SetCaptureOverride(isLight ? ThemePreference.Light : ThemePreference.Dark);
        if (string.IsNullOrWhiteSpace(accentArg))
            NTheme.SetAccentCaptureOverride(AccentPreset.NitroOrange);

        const int overlayDpi = 144;
        const int margin = 16;

        TelemetryOverlayForm.OverlaySettings settings;
        TelemetryOverlayForm.OverlayTelemetryInput telemetry;
        float[] cpuHistory;
        float[] gpuHistory;

        switch (key)
        {
            case "overlay-compact":
                settings = TelemetryOverlayForm.OverlaySettings.Create(
                    opacityPercent: 85,
                    scalePercent: 100,
                    showCpu: true,
                    showGpu: true,
                    showIgpu: true,
                    showFans: true,
                    showPowerClock: true,
                    style: OverlayStyle.Compact,
                    colorMode: OverlayColorMode.Thermal,
                    showGraph: false,
                    showLoadBars: false);
                telemetry = new TelemetryOverlayForm.OverlayTelemetryInput(
                    CpuTempC: 82,
                    CpuWatts: 62.0,
                    CpuClockMhz: 4850,
                    HasDgpu: true,
                    DgpuSleepingD3: false,
                    DgpuTempC: 74,
                    DgpuWatts: 118.0,
                    DgpuLoadPct: 86,
                    IgpuName: null,
                    IgpuLoadPct: null,
                    CpuFanRpm: 3400,
                    GpuFanRpm: 3800,
                    CpuLoadPct: 68,
                    DgpuClockMhz: 2430);
                cpuHistory = Array.Empty<float>();
                gpuHistory = Array.Empty<float>();
                break;

            case "overlay-card":
                settings = TelemetryOverlayForm.OverlaySettings.Create(
                    opacityPercent: 85,
                    scalePercent: 100,
                    showCpu: true,
                    showGpu: true,
                    showIgpu: true,
                    showFans: true,
                    showPowerClock: true,
                    style: OverlayStyle.Card,
                    colorMode: OverlayColorMode.Thermal,
                    showGraph: true,
                    showLoadBars: true);
                telemetry = CreateActiveGamingCardTelemetry();
                gpuHistory = BuildSparklineSeries(40, minWatts: 72f, maxWatts: 126f, phaseOffset: 0.35);
                cpuHistory = BuildSparklineSeries(40, minWatts: 38f, maxWatts: 68f, phaseOffset: 1.45);
                break;

            case "overlay-card-d3":
                settings = TelemetryOverlayForm.OverlaySettings.Create(
                    opacityPercent: 85,
                    scalePercent: 100,
                    showCpu: true,
                    showGpu: true,
                    showIgpu: true,
                    showFans: true,
                    showPowerClock: true,
                    style: OverlayStyle.Card,
                    colorMode: OverlayColorMode.Thermal,
                    showGraph: true,
                    showLoadBars: true);
                telemetry = new TelemetryOverlayForm.OverlayTelemetryInput(
                    CpuTempC: 54,
                    CpuWatts: 19.4,
                    CpuClockMhz: 3850,
                    HasDgpu: true,
                    DgpuSleepingD3: true,
                    DgpuTempC: 0,
                    DgpuWatts: null,
                    DgpuLoadPct: null,
                    IgpuName: "AMD Radeon(TM) 780M Graphics",
                    IgpuLoadPct: 18,
                    CpuFanRpm: 2100,
                    GpuFanRpm: 0,
                    CpuLoadPct: 24,
                    DgpuClockMhz: null);
                gpuHistory = BuildNanSeries(40);
                cpuHistory = BuildSparklineSeries(40, minWatts: 14f, maxWatts: 24f, phaseOffset: 0.90);
                break;

            default: // "overlay-frameless"
                settings = TelemetryOverlayForm.OverlaySettings.Create(
                    opacityPercent: 0,
                    scalePercent: 100,
                    showCpu: true,
                    showGpu: true,
                    showIgpu: true,
                    showFans: true,
                    showPowerClock: true,
                    style: OverlayStyle.Card,
                    colorMode: OverlayColorMode.Thermal,
                    showGraph: true,
                    showLoadBars: true);
                telemetry = CreateActiveGamingCardTelemetry();
                gpuHistory = BuildSparklineSeries(40, minWatts: 72f, maxWatts: 126f, phaseOffset: 0.35);
                cpuHistory = BuildSparklineSeries(40, minWatts: 38f, maxWatts: 68f, phaseOffset: 1.45);
                break;
        }

        using var overlayBmp = TelemetryOverlayForm.RenderPreviewBitmap(
            settings,
            telemetry,
            cpuHistory,
            gpuHistory,
            isAntiCheatPaused: false,
            dpi: overlayDpi);

        Color matColor = isLight
            ? Color.FromArgb(0xD8, 0xDD, 0xE6)
            : Color.FromArgb(0x1C, 0x1F, 0x26);

        using var canvas = new Bitmap(
            overlayBmp.Width + margin * 2,
            overlayBmp.Height + margin * 2,
            PixelFormat.Format32bppArgb);

        using (var g = Graphics.FromImage(canvas))
        {
            g.Clear(matColor);
            g.DrawImage(overlayBmp, margin, margin, overlayBmp.Width, overlayBmp.Height);
        }

        canvas.Save(outputPath, ImageFormat.Png);
        return true;
    }

    private static TelemetryOverlayForm.OverlayTelemetryInput CreateActiveGamingCardTelemetry() =>
        new(
            CpuTempC: 84,
            CpuWatts: 64.0,
            CpuClockMhz: 4900,
            HasDgpu: true,
            DgpuSleepingD3: false,
            DgpuTempC: 74,
            DgpuWatts: 118.0,
            DgpuLoadPct: 88,
            IgpuName: null,
            IgpuLoadPct: null,
            CpuFanRpm: 3400,
            GpuFanRpm: 3800,
            CpuLoadPct: 72,
            DgpuClockMhz: 2430);

    private static float[] BuildSparklineSeries(int count, float minWatts, float maxWatts, double phaseOffset)
    {
        var values = new float[count];
        float mid = (minWatts + maxWatts) * 0.5f;
        float span = (maxWatts - minWatts) * 0.5f;
        for (int i = 0; i < count; i++)
        {
            double t = count > 1 ? (double)i / (count - 1) : 0.0;
            double wave = 0.58 * Math.Sin(t * Math.PI * 2.4 + phaseOffset)
                        + 0.27 * Math.Sin(t * Math.PI * 5.7 + phaseOffset * 1.7)
                        + 0.15 * (t * 2.0 - 1.0);
            values[i] = Math.Clamp(mid + span * (float)wave, minWatts, maxWatts);
        }
        return values;
    }

    private static float[] BuildNanSeries(int count)
    {
        var values = new float[count];
        Array.Fill(values, float.NaN);
        return values;
    }
}
