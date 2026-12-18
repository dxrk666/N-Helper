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

            if (!string.IsNullOrWhiteSpace(themeArg))
            {
                NTheme.SetCaptureOverride(
                    string.Equals(themeArg, "light", StringComparison.OrdinalIgnoreCase)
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

            var servicesMode = (servicesArg ?? string.Empty).Trim().ToLowerInvariant() switch
            {
                "services" or "acer-services" or "banner" or "services-running" => PreviewAcerServicesMode.Running,
                "services-disabled" or "acer-services-disabled" or "disabled-services" or "services-stopped" => PreviewAcerServicesMode.Disabled,
                _ => PreviewAcerServicesMode.None
            };

            using var engine = new NHelperEngine(previewMode: true, previewProfile: hwProfile, previewAcerServicesMode: servicesMode);
            string key = target.Trim().ToLowerInvariant();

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

    private static FansPowerForm CreateFans(NHelperEngine engine, int tab)
    {
        var f = new FansPowerForm(engine);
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
}
