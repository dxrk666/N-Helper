using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using NHelper.Enums;

namespace NHelper.Ui;

/// <summary>
/// Vector renderer for the original N-Helper monogram: a clean circular badge
/// (colored by Nitro Orange or active mode) containing a sharp angular Nitro "N".
/// Produces razor-sharp tray icons, header marks, OSD emblems, and multi-size .ico files.
/// </summary>
public static class NLogoRenderer
{
    public static Color GetBadgeForegroundColor(Color badgeColor) =>
        NTheme.GetContrastingForeground(badgeColor);

    public static void DrawBadge(Graphics g, RectangleF bounds, Color badgeColor, string? overrideLetter = null)
    {
        var prevSmooth = g.SmoothingMode;
        var prevPixel = g.PixelOffsetMode;
        var prevText = g.TextRenderingHint;

        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

        float size = Math.Min(bounds.Width, bounds.Height);
        float pad = Math.Max(0.75f, size * 0.04f);
        var circle = new RectangleF(
            bounds.X + (bounds.Width - size) / 2f + pad,
            bounds.Y + (bounds.Height - size) / 2f + pad,
            size - pad * 2f,
            size - pad * 2f);

        bool isLightBadge = NTheme.IsLightColor(badgeColor);
        var glyphColor = GetBadgeForegroundColor(badgeColor);

        // Subtle top-to-bottom depth sheen at larger sizes; crisp flat fill at small tray sizes
        if (size >= 28f)
        {
            var topColor = isLightBadge
                ? NTheme.Blend(badgeColor, Color.White, 0.08f)
                : NTheme.Blend(badgeColor, Color.White, 0.14f);
            var botColor = isLightBadge
                ? NTheme.Blend(badgeColor, NTheme.DarkInk, 0.14f)
                : NTheme.Blend(badgeColor, Color.Black, 0.16f);
            using var brush = new LinearGradientBrush(circle, topColor, botColor, LinearGradientMode.Vertical);
            g.FillEllipse(brush, circle);

            var rimColor = isLightBadge
                ? NTheme.WithAlpha(NTheme.DarkInk, 72)
                : NTheme.WithAlpha(Color.White, 48);
            using var rim = new Pen(rimColor, Math.Max(1f, size * 0.03f));
            g.DrawEllipse(rim, circle);
        }
        else
        {
            using var brush = new SolidBrush(badgeColor);
            g.FillEllipse(brush, circle);

            if (isLightBadge)
            {
                using var rim = new Pen(NTheme.WithAlpha(NTheme.DarkInk, 64), 1f);
                g.DrawEllipse(rim, circle);
            }
        }

        if (!string.IsNullOrEmpty(overrideLetter) && !string.Equals(overrideLetter, "N", StringComparison.Ordinal))
        {
            using var font = new Font("Segoe UI", size * 0.56f, FontStyle.Bold, GraphicsUnit.Pixel);
            using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            using var fg = new SolidBrush(glyphColor);
            g.DrawString(overrideLetter, font, fg, new RectangleF(circle.X, circle.Y + size * 0.02f, circle.Width, circle.Height), sf);
        }
        else
        {
            DrawAngularNitroN(g, circle, glyphColor, isLightBadge);
        }

        g.SmoothingMode = prevSmooth;
        g.PixelOffsetMode = prevPixel;
        g.TextRenderingHint = prevText;
    }

    /// <summary>
    /// Draws the exact sleek angular Nitro blade "N" monogram (aspect ratio 0.386)
    /// centered cleanly inside the circular badge.
    /// </summary>
    private static void DrawAngularNitroN(Graphics g, RectangleF circle, Color glyphColor, bool isLightBadge)
    {
        float s = circle.Width;
        float glyphH = s * 0.76f;
        float glyphW = glyphH * 0.386f;
        float left = circle.X + (s - glyphW) / 2f;
        float top = circle.Y + (s - glyphH) / 2f;

        PointF P(float u, float v) => new(left + u * glyphW, top + v * glyphH);

        using var path = new GraphicsPath();
        var pts = new[]
        {
            P(0.000f, 0.000f), // Top-left razor peak
            P(0.714f, 0.390f), // Upper center V-valley
            P(0.992f, 0.125f), // Top-right razor peak
            P(1.000f, 0.715f), // Right outer lower knee
            P(0.546f, 1.000f), // Bottom-right long needle tip
            P(0.546f, 0.555f), // Inner right lower step
            P(0.311f, 0.405f), // Inner left crotch
            P(0.303f, 0.690f), // Left inner bottom tip
            P(0.008f, 0.575f), // Left outer lower knee
        };

        path.AddPolygon(pts);

        if (s >= 48f && !isLightBadge)
        {
            using var shadowMatrix = new Matrix();
            shadowMatrix.Translate(0f, s * 0.022f);
            using var shadowPath = (GraphicsPath)path.Clone();
            shadowPath.Transform(shadowMatrix);
            using var shadowBrush = new SolidBrush(Color.FromArgb(62, 0, 0, 0));
            g.FillPath(shadowBrush, shadowPath);
        }

        using var glyphBrush = new SolidBrush(glyphColor);
        g.FillPath(glyphBrush, path);
    }

    public static Bitmap RenderBadgeBitmap(int sizePx, Color badgeColor, string? overrideLetter = null)
    {
        var bmp = new Bitmap(sizePx, sizePx, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.Clear(Color.Transparent);
        DrawBadge(g, new RectangleF(0, 0, sizePx, sizePx), badgeColor, overrideLetter);
        return bmp;
    }

    public static Icon CreateTrayIcon(PowerProfile profile, TrayIconStyle style, int? cpuTempC, int sizePx = 32)
    {
        using var bmp = new Bitmap(sizePx, sizePx, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.Transparent);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

            if (style == TrayIconStyle.CpuTemp && cpuTempC is > 0 and < 120)
            {
                DrawCpuTempTile(g, sizePx, cpuTempC.Value);
            }
            else if (style == TrayIconStyle.ModeLetter)
            {
                DrawBadge(g, new RectangleF(0, 0, sizePx, sizePx), NTheme.GetModeColor(profile), NTheme.GetModeShortLetter(profile));
            }
            else
            {
                DrawBadge(g, new RectangleF(0, 0, sizePx, sizePx), NTheme.BrandAccent);
            }
        }

        var hIcon = bmp.GetHicon();
        try
        {
            using var temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    private static void DrawCpuTempTile(Graphics g, int sizePx, int tempC)
    {
        var bg = Color.FromArgb(242, 24, 24, 28);
        var fg = tempC >= 85 ? NTheme.HotRed : tempC >= 70 ? NTheme.BrandAccent : Color.FromArgb(244, 244, 246);
        var rect = new RectangleF(1f, 1f, sizePx - 2f, sizePx - 2f);
        using var path = NTheme.CreateRoundedRect(rect, sizePx * 0.22f);
        using var bgBrush = new SolidBrush(bg);
        using var border = new Pen(NTheme.WithAlpha(fg, 190), Math.Max(1.2f, sizePx * 0.06f));
        g.FillPath(bgBrush, path);
        g.DrawPath(border, path);

        var text = tempC.ToString();
        float fontPx = text.Length >= 3 ? sizePx * 0.44f : sizePx * 0.56f;
        using var font = new Font("Segoe UI", fontPx, FontStyle.Bold, GraphicsUnit.Pixel);
        using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        using var textBrush = new SolidBrush(fg);
        g.DrawString(text, font, textBrush, new RectangleF(0, sizePx * 0.03f, sizePx, sizePx), sf);
    }

    /// <summary>
    /// Writes a PNG-compressed multi-resolution Windows .ico file (16..256 px) using Nitro Orange #FF6B00.
    /// </summary>
    public static void WriteMultiSizeIco(string outputPath, Color? accent = null)
    {
        var color = accent ?? NTheme.BrandAccent;
        int[] sizes = { 16, 24, 32, 48, 64, 128, 256 };
        var pngPayloads = new List<(int Size, byte[] Data)>(sizes.Length);

        foreach (var sz in sizes)
        {
            using var bmp = RenderBadgeBitmap(sz, color);
            using var ms = new MemoryStream();
            bmp.Save(ms, ImageFormat.Png);
            pngPayloads.Add((sz, ms.ToArray()));
        }

        var dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);

        using var fs = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None);
        using var bw = new BinaryWriter(fs);

        // ICONDIR header (6 bytes)
        bw.Write((ushort)0);
        bw.Write((ushort)1); // Icon type
        bw.Write((ushort)pngPayloads.Count);

        int offset = 6 + (16 * pngPayloads.Count);
        foreach (var (sz, data) in pngPayloads)
        {
            bw.Write((byte)(sz >= 256 ? 0 : sz));
            bw.Write((byte)(sz >= 256 ? 0 : sz));
            bw.Write((byte)0);
            bw.Write((byte)0);
            bw.Write((ushort)1);
            bw.Write((ushort)32);
            bw.Write((uint)data.Length);
            bw.Write((uint)offset);
            offset += data.Length;
        }

        foreach (var (_, data) in pngPayloads)
        {
            bw.Write(data);
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);
}
