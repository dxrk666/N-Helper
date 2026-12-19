using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Linq;
using System.Windows.Forms;
using NHelper.Helpers;

namespace NHelper.Ui.Controls;

/// <summary>
/// Clean-room GDI+ interactive fan curve editor (30..100 °C × 0..100% duty).
/// Zero heavy charting library overhead, smooth 60 FPS node dragging with monotonic
/// temperature & FanSafety constraints, live sensor dot, and crisp tooltip readout.
/// </summary>
public sealed class NFanCurveCanvas : Control, INThemedControl
{
    private const int MinTemp = FanCurveHelper.MinTempC;
    private const int MaxTemp = FanCurveHelper.MaxTempC;
    private const int MinTempGap = 5;

    private List<FanPoint> _points = new()
    {
        new(30, 20), new(45, 35), new(60, 50), new(75, 70), new(100, 100)
    };

    private string _title = "CPU Fan";
    private string _statusText = "";
    private Color _lineColor = NTheme.InfoBlue;
    private bool _interactive = true;
    private int _dragIndex = -1;
    private int _hoverIndex = -1;
    private int? _liveTempC;
    private int? _liveSpeedPct;
    private Font? _ownedFont;

    public event EventHandler? CurveChanged;
    public event EventHandler? CurveCommitted;

    public NFanCurveCanvas()
    {
        SetStyle(
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.ResizeRedraw |
            ControlStyles.UserPaint,
            true);
        _ownedFont = new Font("Segoe UI", 8.2f, FontStyle.Regular, GraphicsUnit.Point);
        Font = _ownedFont;
        Size = new Size(390, 195);
    }

    public string Title
    {
        get => _title;
        set { if (_title != value) { _title = value; Invalidate(); } }
    }

    public string StatusText
    {
        get => _statusText;
        set { if (_statusText != value) { _statusText = value; Invalidate(); } }
    }

    public Color LineColor
    {
        get => _lineColor;
        set { if (_lineColor != value) { _lineColor = value; Invalidate(); } }
    }

    public bool Interactive
    {
        get => _interactive;
        set
        {
            if (_interactive != value)
            {
                _interactive = value;
                _dragIndex = -1;
                _hoverIndex = -1;
                Cursor = Cursors.Default;
                Invalidate();
            }
        }
    }

    public IReadOnlyList<FanPoint> Points => _points;

    public void SetPoints(IEnumerable<FanPoint> points)
    {
        var normalized = points
            .OrderBy(p => p.TempC)
            .Select(p => new FanPoint(Math.Clamp(p.TempC, MinTemp, MaxTemp), FanSafety.Clamp(p.SpeedPct)))
            .ToList();
        if (normalized.Count < 2)
            normalized = new List<FanPoint> { new(30, 25), new(100, 100) };

        if (normalized.SequenceEqual(_points))
            return;

        _points = normalized;
        Invalidate();
    }

    public void UpdateLiveSensor(int? tempC, int? rpmOrNull, int? estimatedPct = null)
    {
        int? nextSpeed = estimatedPct ?? (tempC is > 0 ? FanCurveHelper.InterpolateSpeedWithThermalFloor(_points, tempC.Value) : null);
        string nextStatus = tempC is > 0
            ? (rpmOrNull is > 0 ? $"{tempC}°C · {rpmOrNull} RPM" : $"{tempC}°C")
            : "";

        if (_liveTempC == tempC &&
            _liveSpeedPct == nextSpeed &&
            string.Equals(_statusText, nextStatus, StringComparison.Ordinal))
        {
            return;
        }

        _liveTempC = tempC;
        _liveSpeedPct = nextSpeed;
        _statusText = nextStatus;
        Invalidate();
    }

    public void ApplyTheme(NPalette palette) => Invalidate();

    private RectangleF GetPlotRect()
    {
        float scale = DeviceDpi > 0 ? DeviceDpi / 96f : 1f;
        float left = 40f * scale;
        float top = 28f * scale;
        float right = 14f * scale;
        float bottom = 24f * scale;
        return new RectangleF(left, top, Math.Max(40f, Width - left - right), Math.Max(40f, Height - top - bottom));
    }

    private PointF ToScreen(FanPoint pt, RectangleF plot)
    {
        float tx = (float)(pt.TempC - MinTemp) / (MaxTemp - MinTemp);
        float ty = pt.SpeedPct / 100f;
        return new PointF(plot.Left + tx * plot.Width, plot.Bottom - ty * plot.Height);
    }

    private FanPoint FromScreen(Point mouse, RectangleF plot, int index)
    {
        float tx = Math.Clamp((mouse.X - plot.Left) / Math.Max(1f, plot.Width), 0f, 1f);
        float ty = Math.Clamp((plot.Bottom - mouse.Y) / Math.Max(1f, plot.Height), 0f, 1f);

        int rawTemp = MinTemp + (int)Math.Round(tx * (MaxTemp - MinTemp));
        int rawSpeed = FanSafety.Clamp((int)Math.Round(ty * 100f));

        // Pin endpoints on X axis (first at 30°C, last at 100°C), enforce strict spacing for interior points
        int temp;
        if (index == 0)
            temp = MinTemp;
        else if (index == _points.Count - 1)
            temp = MaxTemp;
        else
        {
            int minT = _points[index - 1].TempC + MinTempGap;
            int maxT = _points[index + 1].TempC - MinTempGap;
            temp = Math.Clamp(rawTemp, minT, Math.Max(minT, maxT));
        }

        // Enforce non-decreasing fan speed curve so lower temps never demand higher speed than hotter temps
        int minY = index > 0 ? _points[index - 1].SpeedPct : FanSafety.MinPercent;
        int maxY = index < _points.Count - 1 ? _points[index + 1].SpeedPct : 100;
        int speed = Math.Clamp(rawSpeed, minY, Math.Max(minY, maxY));

        return new FanPoint(temp, FanSafety.Clamp(speed));
    }

    private int FindHitPoint(Point mouse)
    {
        if (!_interactive) return -1;
        float scale = DeviceDpi > 0 ? DeviceDpi / 96f : 1f;
        float hitRadius = 12f * scale;
        var plot = GetPlotRect();

        int best = -1;
        float bestDist = float.MaxValue;
        for (int i = 0; i < _points.Count; i++)
        {
            var sp = ToScreen(_points[i], plot);
            float dx = sp.X - mouse.X;
            float dy = sp.Y - mouse.Y;
            float d = MathF.Sqrt(dx * dx + dy * dy);
            if (d <= hitRadius && d < bestDist)
            {
                bestDist = d;
                best = i;
            }
        }
        return best;
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (!_interactive || e.Button != MouseButtons.Left) return;
        int idx = FindHitPoint(e.Location);
        if (idx >= 0)
        {
            _dragIndex = idx;
            _hoverIndex = idx;
            Invalidate();
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!_interactive) return;

        if (_dragIndex >= 0 && _dragIndex < _points.Count)
        {
            var updated = FromScreen(e.Location, GetPlotRect(), _dragIndex);
            if (updated != _points[_dragIndex])
            {
                _points[_dragIndex] = updated;
                Invalidate();
                CurveChanged?.Invoke(this, EventArgs.Empty);
            }
            return;
        }

        int hit = FindHitPoint(e.Location);
        if (hit != _hoverIndex)
        {
            _hoverIndex = hit;
            Cursor = hit >= 0 ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (_dragIndex >= 0)
        {
            _dragIndex = -1;
            Invalidate();
            CurveCommitted?.Invoke(this, EventArgs.Empty);
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_dragIndex < 0 && _hoverIndex >= 0)
        {
            _hoverIndex = -1;
            Cursor = Cursors.Default;
            Invalidate();
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var p = NTheme.Current;
        float scale = DeviceDpi > 0 ? DeviceDpi / 96f : 1f;

        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

        using (var bg = new SolidBrush(NTheme.ResolveOpaqueBg(Parent, p)))
            g.FillRectangle(bg, ClientRectangle);

        var outer = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
        using (var cardPath = NTheme.CreateRoundedRect(outer, 8f * scale))
        using (var cardBrush = new SolidBrush(p.ChartBg))
        using (var cardBorder = new Pen(p.BorderSubtle, 1f * scale))
        {
            g.FillPath(cardBrush, cardPath);
            g.DrawPath(cardBorder, cardPath);
        }

        // Header line (Title left, Live temp/RPM right)
        using (var titleFont = new Font("Segoe UI", 8.5f, FontStyle.Bold, GraphicsUnit.Point))
        using (var titleBrush = new SolidBrush(p.TextPrimary))
            g.DrawString(_title, titleFont, titleBrush, 10f * scale, 6f * scale);

        if (!string.IsNullOrEmpty(_statusText))
        {
            using var statusFont = new Font("Segoe UI", 8.2f, FontStyle.Regular, GraphicsUnit.Point);
            using var statusBrush = new SolidBrush(p.TextSecondary);
            using var sfR = new StringFormat { Alignment = StringAlignment.Far };
            g.DrawString(_statusText, statusFont, statusBrush, new RectangleF(10f * scale, 6f * scale, Width - 20f * scale, 18f * scale), sfR);
        }

        var plot = GetPlotRect();

        // Grid lines (Y: 0, 25, 50, 75, 100%; X: 30, 40, ..., 100°C)
        using var gridPen = new Pen(p.ChartGrid, 1f);
        using var axisBrush = new SolidBrush(p.TextMuted);
        using var axisFont = new Font("Segoe UI", 7.3f, FontStyle.Regular, GraphicsUnit.Point);
        using var sfY = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center };
        using var sfX = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Near };

        for (int pct = 0; pct <= 100; pct += 25)
        {
            float y = plot.Bottom - (pct / 100f) * plot.Height;
            g.DrawLine(gridPen, plot.Left, y, plot.Right, y);
            g.DrawString($"{pct}%", axisFont, axisBrush, new RectangleF(2f * scale, y - 7f * scale, plot.Left - 6f * scale, 14f * scale), sfY);
        }

        for (int t = MinTemp; t <= MaxTemp; t += 10)
        {
            float x = plot.Left + ((float)(t - MinTemp) / (MaxTemp - MinTemp)) * plot.Width;
            g.DrawLine(gridPen, x, plot.Top, x, plot.Bottom);
            g.DrawString($"{t}°", axisFont, axisBrush, new RectangleF(x - 16f * scale, plot.Bottom + 3f * scale, 32f * scale, 16f * scale), sfX);
        }

        var screenPts = _points.Select(pt => ToScreen(pt, plot)).ToArray();
        var baseLine = _lineColor.IsEmpty ? p.Accent : _lineColor;
        var strokeColor = _interactive ? baseLine : NTheme.Blend(p.TextMuted, baseLine, 0.35f);

        // Area fill under curve
        if (screenPts.Length >= 2)
        {
            using var areaPath = new GraphicsPath();
            areaPath.AddLine(screenPts[0].X, plot.Bottom, screenPts[0].X, screenPts[0].Y);
            areaPath.AddLines(screenPts);
            areaPath.AddLine(screenPts[^1].X, screenPts[^1].Y, screenPts[^1].X, plot.Bottom);
            areaPath.CloseFigure();

            using var areaBrush = new LinearGradientBrush(
                new RectangleF(plot.X, plot.Y, plot.Width, plot.Height + 1f),
                NTheme.WithAlpha(strokeColor, _interactive ? 68 : 26),
                NTheme.WithAlpha(strokeColor, 4),
                LinearGradientMode.Vertical);
            g.FillPath(areaBrush, areaPath);

            using var linePen = new Pen(strokeColor, 2.2f * scale) { LineJoin = LineJoin.Round };
            g.DrawLines(linePen, screenPts);
        }

        // Non-disableable high-temperature thermal floor guide (95°C -> 85%, 98°C -> 100%)
        var floor95Start = ToScreen(new FanPoint(FanSafety.ThermalFloorTempC, FanSafety.ThermalFloorPercent), plot);
        var floor98Step = ToScreen(new FanPoint(FanSafety.ThermalCeilingTempC, FanSafety.ThermalFloorPercent), plot);
        var floor98Top = ToScreen(new FanPoint(FanSafety.ThermalCeilingTempC, FanSafety.ThermalCeilingPercent), plot);
        var floor100End = ToScreen(new FanPoint(MaxTemp, FanSafety.ThermalCeilingPercent), plot);
        using (var floorPen = new Pen(NTheme.WithAlpha(NTheme.HotRed, 115), 1.3f * scale) { DashStyle = DashStyle.Dot })
        {
            g.DrawLines(floorPen, new[] { floor95Start, floor98Step, floor98Top, floor100End });
        }

        // Live sensor dot on curve
        if (_liveTempC is > 0)
        {
            int clampedT = Math.Clamp(_liveTempC.Value, MinTemp, MaxTemp);
            int speed = Math.Clamp(_liveSpeedPct ?? FanCurveHelper.InterpolateSpeedWithThermalFloor(_points, clampedT), 0, 100);
            var liveSp = ToScreen(new FanPoint(clampedT, speed), plot);

            using var glowPen = new Pen(NTheme.WithAlpha(strokeColor, 90), 1f * scale) { DashStyle = DashStyle.Dash };
            g.DrawLine(glowPen, liveSp.X, plot.Top, liveSp.X, plot.Bottom);

            float haloR = 11f * scale;
            using var halo = new SolidBrush(NTheme.WithAlpha(strokeColor, 55));
            g.FillEllipse(halo, liveSp.X - haloR / 2f, liveSp.Y - haloR / 2f, haloR, haloR);
            float coreR = 5.5f * scale;
            using var core = new SolidBrush(strokeColor);
            g.FillEllipse(core, liveSp.X - coreR / 2f, liveSp.Y - coreR / 2f, coreR, coreR);
        }

        // Draggable control nodes
        for (int i = 0; i < screenPts.Length; i++)
        {
            bool activeNode = i == _dragIndex || i == _hoverIndex;
            float dia = (activeNode ? 11f : 8.5f) * scale;
            var sp = screenPts[i];
            var nr = new RectangleF(sp.X - dia / 2f, sp.Y - dia / 2f, dia, dia);

            if (activeNode)
            {
                float halo = dia + 6f * scale;
                using var hb = new SolidBrush(NTheme.WithAlpha(strokeColor, 55));
                g.FillEllipse(hb, sp.X - halo / 2f, sp.Y - halo / 2f, halo, halo);
            }

            using var fill = new SolidBrush(_interactive ? (p.IsDark ? Color.FromArgb(245, 245, 248) : Color.White) : p.Card);
            using var pen = new Pen(strokeColor, 2f * scale);
            g.FillEllipse(fill, nr);
            g.DrawEllipse(pen, nr);
        }

        // Hover / Drag tooltip pill
        int tipIdx = _dragIndex >= 0 ? _dragIndex : _hoverIndex;
        if (_interactive && tipIdx >= 0 && tipIdx < _points.Count)
        {
            var pt = _points[tipIdx];
            var sp = screenPts[tipIdx];
            int floorPct = FanSafety.ApplyThermalFloor(pt.SpeedPct, pt.TempC);
            var tip = floorPct > pt.SpeedPct
                ? $"{pt.TempC}°C → {pt.SpeedPct}% (min {floorPct}%)"
                : $"{pt.TempC}°C → {pt.SpeedPct}%";
            using var tipFont = new Font("Segoe UI", 8f, FontStyle.Bold, GraphicsUnit.Point);
            var sz = g.MeasureString(tip, tipFont);
            float tw = sz.Width + 12f * scale;
            float th = sz.Height + 6f * scale;
            float tx = Math.Clamp(sp.X - tw / 2f, plot.Left + 2f, plot.Right - tw - 2f);
            float ty = sp.Y - th - 10f * scale;
            if (ty < plot.Top + 2f) ty = sp.Y + 10f * scale;

            var tipRect = new RectangleF(tx, ty, tw, th);
            using var tp = NTheme.CreateRoundedRect(tipRect, 5f * scale);
            using var tb = new SolidBrush(p.IsDark ? Color.FromArgb(238, 22, 22, 26) : Color.FromArgb(245, 255, 255, 255));
            using var tpen = new Pen(strokeColor, 1.2f * scale);
            g.FillPath(tb, tp);
            g.DrawPath(tpen, tp);

            using var tfg = new SolidBrush(p.TextPrimary);
            using var tsf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString(tip, tipFont, tfg, tipRect, tsf);
        }
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
        {
            _ownedFont?.Dispose();
            _ownedFont = null;
        }
    }
}
