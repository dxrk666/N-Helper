using System;
using System.Drawing;
using System.Drawing.Drawing2D;

namespace NHelper.Ui;

public enum NIconKind
{
    None,
    Eco,
    Quiet,
    Balanced,
    Performance,
    Turbo,
    Fans,
    Gpu,
    Screen,
    Keyboard,
    Audio,
    Battery,
    Shield,
    Pin,
    PinFilled,
    Overlay,
    Lock,
    Settings,
    Power,
    Refresh,
    Cpu,
    Sliders,
    Spark,
    AppProfiles,
    Backup,
    MicOn,
    MicOff,
    TouchpadOn,
    TouchpadOff
}

/// <summary>
/// Clean-room GDI+ vector icon renderer. Crisp at any Windows DPI scale (100%..200%)
/// with zero external PNG dependencies.
/// </summary>
public static class NVectorIcons
{
    public static void Draw(Graphics g, NIconKind kind, RectangleF rect, Color color, float strokeWidth = 1.6f)
    {
        if (kind == NIconKind.None) return;

        var prevSmooth = g.SmoothingMode;
        var prevPixel = g.PixelOffsetMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;

        float s = Math.Min(rect.Width, rect.Height);
        float x = rect.X + (rect.Width - s) / 2f;
        float y = rect.Y + (rect.Height - s) / 2f;
        float w = Math.Max(1.2f, strokeWidth * (s / 18f));

        using var pen = new Pen(color, w)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round
        };
        using var brush = new SolidBrush(color);

        switch (kind)
        {
            case NIconKind.Eco:
                // Leaf silhouette + center vein
                using (var p = new GraphicsPath())
                {
                    p.AddBezier(
                        new PointF(x + s * 0.22f, y + s * 0.78f),
                        new PointF(x + s * 0.14f, y + s * 0.30f),
                        new PointF(x + s * 0.56f, y + s * 0.14f),
                        new PointF(x + s * 0.84f, y + s * 0.16f));
                    p.AddBezier(
                        new PointF(x + s * 0.84f, y + s * 0.16f),
                        new PointF(x + s * 0.84f, y + s * 0.54f),
                        new PointF(x + s * 0.62f, y + s * 0.84f),
                        new PointF(x + s * 0.22f, y + s * 0.78f));
                    g.DrawPath(pen, p);
                }
                g.DrawLine(pen, x + s * 0.18f, y + s * 0.84f, x + s * 0.64f, y + s * 0.36f);
                break;

            case NIconKind.Quiet:
                // Wind / hush waves
                g.DrawArc(pen, x + s * 0.45f, y + s * 0.16f, s * 0.32f, s * 0.28f, 220, 230);
                g.DrawLine(pen, x + s * 0.14f, y + s * 0.44f, x + s * 0.64f, y + s * 0.44f);
                g.DrawLine(pen, x + s * 0.14f, y + s * 0.62f, x + s * 0.76f, y + s * 0.62f);
                g.DrawArc(pen, x + s * 0.56f, y + s * 0.62f, s * 0.24f, s * 0.22f, 270, 210);
                break;

            case NIconKind.Balanced:
                // Speedometer / gauge arc + needle
                g.DrawArc(pen, x + s * 0.12f, y + s * 0.18f, s * 0.76f, s * 0.76f, 150, 240);
                g.DrawLine(pen, x + s * 0.50f, y + s * 0.58f, x + s * 0.68f, y + s * 0.36f);
                g.FillEllipse(brush, x + s * 0.42f, y + s * 0.50f, s * 0.16f, s * 0.16f);
                break;

            case NIconKind.Performance:
                // Sharp Nitro bolt
                using (var p = new GraphicsPath())
                {
                    p.AddPolygon(new[]
                    {
                        new PointF(x + s * 0.56f, y + s * 0.10f),
                        new PointF(x + s * 0.22f, y + s * 0.54f),
                        new PointF(x + s * 0.48f, y + s * 0.54f),
                        new PointF(x + s * 0.40f, y + s * 0.90f),
                        new PointF(x + s * 0.78f, y + s * 0.44f),
                        new PointF(x + s * 0.52f, y + s * 0.44f)
                    });
                    g.DrawPath(pen, p);
                }
                break;

            case NIconKind.Turbo:
                // Sleek upward rocket
                using (var p = new GraphicsPath())
                {
                    p.AddBezier(
                        new PointF(x + s * 0.50f, y + s * 0.10f),
                        new PointF(x + s * 0.70f, y + s * 0.26f),
                        new PointF(x + s * 0.68f, y + s * 0.54f),
                        new PointF(x + s * 0.60f, y + s * 0.72f));
                    p.AddLine(new PointF(x + s * 0.60f, y + s * 0.72f), new PointF(x + s * 0.40f, y + s * 0.72f));
                    p.AddBezier(
                        new PointF(x + s * 0.40f, y + s * 0.72f),
                        new PointF(x + s * 0.32f, y + s * 0.54f),
                        new PointF(x + s * 0.30f, y + s * 0.26f),
                        new PointF(x + s * 0.50f, y + s * 0.10f));
                    g.DrawPath(pen, p);
                }
                g.DrawLine(pen, x + s * 0.34f, y + s * 0.58f, x + s * 0.20f, y + s * 0.74f);
                g.DrawLine(pen, x + s * 0.66f, y + s * 0.58f, x + s * 0.80f, y + s * 0.74f);
                g.FillEllipse(brush, x + s * 0.44f, y + s * 0.36f, s * 0.12f, s * 0.12f);
                g.DrawLine(pen, x + s * 0.50f, y + s * 0.78f, x + s * 0.50f, y + s * 0.90f);
                break;

            case NIconKind.Fans:
                // Turbine ring + 3 curved blades
                float r = s * 0.38f;
                float cx = x + s * 0.50f;
                float cy = y + s * 0.50f;
                g.DrawEllipse(pen, cx - r, cy - r, r * 2f, r * 2f);
                g.FillEllipse(brush, cx - s * 0.08f, cy - s * 0.08f, s * 0.16f, s * 0.16f);
                for (int i = 0; i < 3; i++)
                {
                    double a = i * (2 * Math.PI / 3) - Math.PI / 2;
                    double a2 = a + 0.65;
                    g.DrawBezier(pen,
                        new PointF(cx, cy),
                        new PointF(cx + (float)Math.Cos(a) * r * 0.55f, cy + (float)Math.Sin(a) * r * 0.55f),
                        new PointF(cx + (float)Math.Cos(a2) * r * 0.85f, cy + (float)Math.Sin(a2) * r * 0.85f),
                        new PointF(cx + (float)Math.Cos(a2) * r * 0.92f, cy + (float)Math.Sin(a2) * r * 0.92f));
                }
                break;

            case NIconKind.Gpu:
                // Discrete GPU card with twin fan circles
                using (var p = NTheme.CreateRoundedRect(new RectangleF(x + s * 0.12f, y + s * 0.26f, s * 0.76f, s * 0.46f), s * 0.10f))
                    g.DrawPath(pen, p);
                g.DrawEllipse(pen, x + s * 0.22f, y + s * 0.36f, s * 0.24f, s * 0.24f);
                g.DrawEllipse(pen, x + s * 0.54f, y + s * 0.36f, s * 0.24f, s * 0.24f);
                g.DrawLine(pen, x + s * 0.26f, y + s * 0.78f, x + s * 0.58f, y + s * 0.78f);
                break;

            case NIconKind.Screen:
                using (var p = NTheme.CreateRoundedRect(new RectangleF(x + s * 0.12f, y + s * 0.18f, s * 0.76f, s * 0.52f), s * 0.09f))
                    g.DrawPath(pen, p);
                g.DrawLine(pen, x + s * 0.36f, y + s * 0.82f, x + s * 0.64f, y + s * 0.82f);
                g.DrawLine(pen, x + s * 0.50f, y + s * 0.70f, x + s * 0.50f, y + s * 0.82f);
                break;

            case NIconKind.Keyboard:
                using (var p = NTheme.CreateRoundedRect(new RectangleF(x + s * 0.10f, y + s * 0.24f, s * 0.80f, s * 0.52f), s * 0.10f))
                    g.DrawPath(pen, p);
                for (int col = 0; col < 4; col++)
                {
                    float kx = x + s * (0.21f + col * 0.17f);
                    g.FillEllipse(brush, kx, y + s * 0.38f, s * 0.09f, s * 0.09f);
                }
                g.DrawLine(pen, x + s * 0.28f, y + s * 0.62f, x + s * 0.72f, y + s * 0.62f);
                break;

            case NIconKind.Audio:
                using (var p = new GraphicsPath())
                {
                    p.AddPolygon(new[]
                    {
                        new PointF(x + s * 0.16f, y + s * 0.40f),
                        new PointF(x + s * 0.34f, y + s * 0.40f),
                        new PointF(x + s * 0.54f, y + s * 0.22f),
                        new PointF(x + s * 0.54f, y + s * 0.78f),
                        new PointF(x + s * 0.34f, y + s * 0.60f),
                        new PointF(x + s * 0.16f, y + s * 0.60f)
                    });
                    g.DrawPath(pen, p);
                }
                g.DrawArc(pen, x + s * 0.56f, y + s * 0.34f, s * 0.18f, s * 0.32f, -55, 110);
                g.DrawArc(pen, x + s * 0.62f, y + s * 0.24f, s * 0.24f, s * 0.52f, -55, 110);
                break;

            case NIconKind.Battery:
                using (var p = NTheme.CreateRoundedRect(new RectangleF(x + s * 0.12f, y + s * 0.28f, s * 0.68f, s * 0.44f), s * 0.09f))
                    g.DrawPath(pen, p);
                g.FillRectangle(brush, x + s * 0.83f, y + s * 0.41f, s * 0.08f, s * 0.18f);
                g.FillRectangle(brush, x + s * 0.22f, y + s * 0.38f, s * 0.38f, s * 0.24f);
                break;

            case NIconKind.Shield:
                using (var p = new GraphicsPath())
                {
                    p.AddLine(x + s * 0.50f, y + s * 0.12f, x + s * 0.82f, y + s * 0.26f);
                    p.AddBezier(
                        new PointF(x + s * 0.82f, y + s * 0.26f),
                        new PointF(x + s * 0.82f, y + s * 0.62f),
                        new PointF(x + s * 0.66f, y + s * 0.80f),
                        new PointF(x + s * 0.50f, y + s * 0.88f));
                    p.AddBezier(
                        new PointF(x + s * 0.50f, y + s * 0.88f),
                        new PointF(x + s * 0.34f, y + s * 0.80f),
                        new PointF(x + s * 0.18f, y + s * 0.62f),
                        new PointF(x + s * 0.18f, y + s * 0.26f));
                    p.CloseFigure();
                    g.DrawPath(pen, p);
                }
                break;

            case NIconKind.Pin:
            case NIconKind.PinFilled:
                using (var p = new GraphicsPath())
                {
                    p.AddPolygon(new[]
                    {
                        new PointF(x + s * 0.34f, y + s * 0.16f),
                        new PointF(x + s * 0.66f, y + s * 0.16f),
                        new PointF(x + s * 0.62f, y + s * 0.46f),
                        new PointF(x + s * 0.74f, y + s * 0.58f),
                        new PointF(x + s * 0.26f, y + s * 0.58f),
                        new PointF(x + s * 0.38f, y + s * 0.46f)
                    });
                    if (kind == NIconKind.PinFilled) g.FillPath(brush, p);
                    else g.DrawPath(pen, p);
                }
                g.DrawLine(pen, x + s * 0.50f, y + s * 0.58f, x + s * 0.50f, y + s * 0.88f);
                break;

            case NIconKind.Overlay:
                using (var p = NTheme.CreateRoundedRect(new RectangleF(x + s * 0.12f, y + s * 0.20f, s * 0.76f, s * 0.60f), s * 0.10f))
                    g.DrawPath(pen, p);
                g.FillRectangle(brush, x + s * 0.22f, y + s * 0.30f, s * 0.36f, s * 0.14f);
                break;

            case NIconKind.Lock:
                using (var p = NTheme.CreateRoundedRect(new RectangleF(x + s * 0.20f, y + s * 0.46f, s * 0.60f, s * 0.40f), s * 0.09f))
                    g.DrawPath(pen, p);
                g.DrawArc(pen, x + s * 0.32f, y + s * 0.16f, s * 0.36f, s * 0.42f, 180, 180);
                break;

            case NIconKind.Settings:
                float gc = s * 0.50f;
                g.DrawEllipse(pen, x + s * 0.34f, y + s * 0.34f, s * 0.32f, s * 0.32f);
                for (int i = 0; i < 8; i++)
                {
                    double a = i * Math.PI / 4;
                    g.DrawLine(pen,
                        x + gc + (float)Math.Cos(a) * s * 0.24f,
                        y + gc + (float)Math.Sin(a) * s * 0.24f,
                        x + gc + (float)Math.Cos(a) * s * 0.38f,
                        y + gc + (float)Math.Sin(a) * s * 0.38f);
                }
                break;

            case NIconKind.Power:
                g.DrawArc(pen, x + s * 0.18f, y + s * 0.22f, s * 0.64f, s * 0.64f, -55, 290);
                g.DrawLine(pen, x + s * 0.50f, y + s * 0.12f, x + s * 0.50f, y + s * 0.48f);
                break;

            case NIconKind.Refresh:
                g.DrawArc(pen, x + s * 0.18f, y + s * 0.18f, s * 0.64f, s * 0.64f, 35, 285);
                g.DrawLine(pen, x + s * 0.68f, y + s * 0.14f, x + s * 0.80f, y + s * 0.30f);
                g.DrawLine(pen, x + s * 0.62f, y + s * 0.32f, x + s * 0.80f, y + s * 0.30f);
                break;

            case NIconKind.Cpu:
                using (var p = NTheme.CreateRoundedRect(new RectangleF(x + s * 0.24f, y + s * 0.24f, s * 0.52f, s * 0.52f), s * 0.08f))
                    g.DrawPath(pen, p);
                g.FillRectangle(brush, x + s * 0.38f, y + s * 0.38f, s * 0.24f, s * 0.24f);
                for (int i = 0; i < 2; i++)
                {
                    float t = s * (0.38f + i * 0.24f);
                    g.DrawLine(pen, x + t, y + s * 0.10f, x + t, y + s * 0.22f);
                    g.DrawLine(pen, x + t, y + s * 0.78f, x + t, y + s * 0.90f);
                    g.DrawLine(pen, x + s * 0.10f, y + t, x + s * 0.22f, y + t);
                    g.DrawLine(pen, x + s * 0.78f, y + t, x + s * 0.90f, y + t);
                }
                break;

            case NIconKind.Sliders:
                g.DrawLine(pen, x + s * 0.16f, y + s * 0.28f, x + s * 0.84f, y + s * 0.28f);
                g.DrawLine(pen, x + s * 0.16f, y + s * 0.52f, x + s * 0.84f, y + s * 0.52f);
                g.DrawLine(pen, x + s * 0.16f, y + s * 0.76f, x + s * 0.84f, y + s * 0.76f);
                g.FillEllipse(brush, x + s * 0.30f, y + s * 0.20f, s * 0.16f, s * 0.16f);
                g.FillEllipse(brush, x + s * 0.58f, y + s * 0.44f, s * 0.16f, s * 0.16f);
                g.FillEllipse(brush, x + s * 0.38f, y + s * 0.68f, s * 0.16f, s * 0.16f);
                break;

            case NIconKind.Spark:
                g.DrawLine(pen, x + s * 0.50f, y + s * 0.14f, x + s * 0.50f, y + s * 0.86f);
                g.DrawLine(pen, x + s * 0.14f, y + s * 0.50f, x + s * 0.86f, y + s * 0.50f);
                g.DrawLine(pen, x + s * 0.26f, y + s * 0.26f, x + s * 0.74f, y + s * 0.74f);
                g.DrawLine(pen, x + s * 0.74f, y + s * 0.26f, x + s * 0.26f, y + s * 0.74f);
                break;

            case NIconKind.AppProfiles:
                using (var p1 = NTheme.CreateRoundedRect(new RectangleF(x + s * 0.14f, y + s * 0.14f, s * 0.30f, s * 0.30f), s * 0.06f))
                using (var p2 = NTheme.CreateRoundedRect(new RectangleF(x + s * 0.56f, y + s * 0.14f, s * 0.30f, s * 0.30f), s * 0.06f))
                using (var p3 = NTheme.CreateRoundedRect(new RectangleF(x + s * 0.14f, y + s * 0.56f, s * 0.30f, s * 0.30f), s * 0.06f))
                using (var p4 = NTheme.CreateRoundedRect(new RectangleF(x + s * 0.56f, y + s * 0.56f, s * 0.30f, s * 0.30f), s * 0.06f))
                {
                    g.DrawPath(pen, p1);
                    g.DrawPath(pen, p2);
                    g.DrawPath(pen, p3);
                    g.DrawPath(pen, p4);
                }
                break;

            case NIconKind.Backup:
                using (var p = NTheme.CreateRoundedRect(new RectangleF(x + s * 0.16f, y + s * 0.16f, s * 0.68f, s * 0.68f), s * 0.10f))
                    g.DrawPath(pen, p);
                g.DrawLine(pen, x + s * 0.50f, y + s * 0.30f, x + s * 0.50f, y + s * 0.64f);
                g.DrawLine(pen, x + s * 0.36f, y + s * 0.52f, x + s * 0.50f, y + s * 0.66f);
                g.DrawLine(pen, x + s * 0.64f, y + s * 0.52f, x + s * 0.50f, y + s * 0.66f);
                break;

            case NIconKind.MicOn:
            case NIconKind.MicOff:
                // Capsule microphone body + U-shaped cradle arc + vertical stem + horizontal base
                using (var p = NTheme.CreateRoundedRect(new RectangleF(x + s * 0.37f, y + s * 0.13f, s * 0.26f, s * 0.41f), s * 0.13f))
                    g.DrawPath(pen, p);
                g.DrawArc(pen, x + s * 0.23f, y + s * 0.26f, s * 0.54f, s * 0.44f, 0, 180);
                g.DrawLine(pen, x + s * 0.50f, y + s * 0.70f, x + s * 0.50f, y + s * 0.87f);
                g.DrawLine(pen, x + s * 0.34f, y + s * 0.87f, x + s * 0.66f, y + s * 0.87f);
                if (kind == NIconKind.MicOff)
                    g.DrawLine(pen, x + s * 0.14f, y + s * 0.14f, x + s * 0.86f, y + s * 0.86f);
                break;

            case NIconKind.TouchpadOn:
            case NIconKind.TouchpadOff:
                // Precision touchpad frame + lower button divider (~70% height) + left/right click split
                using (var p = NTheme.CreateRoundedRect(new RectangleF(x + s * 0.12f, y + s * 0.18f, s * 0.76f, s * 0.64f), s * 0.10f))
                    g.DrawPath(pen, p);
                g.DrawLine(pen, x + s * 0.12f, y + s * 0.62f, x + s * 0.88f, y + s * 0.62f);
                g.DrawLine(pen, x + s * 0.50f, y + s * 0.62f, x + s * 0.50f, y + s * 0.82f);
                if (kind == NIconKind.TouchpadOff)
                    g.DrawLine(pen, x + s * 0.14f, y + s * 0.14f, x + s * 0.86f, y + s * 0.86f);
                break;
        }

        g.SmoothingMode = prevSmooth;
        g.PixelOffsetMode = prevPixel;
    }
}
