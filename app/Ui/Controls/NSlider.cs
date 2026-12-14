using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace NHelper.Ui.Controls;

/// <summary>
/// Sleek custom GDI+ horizontal slider styled in Nitro Orange (#FF6B00) with zero WinForms TrackBar flicker.
/// Supports click-to-seek, smooth drag, mouse wheel stepping, and keyboard arrows.
/// </summary>
public sealed class NSlider : Control, INThemedControl
{
    private int _minimum = 0;
    private int _maximum = 100;
    private int _step = 1;
    private int _value = 50;
    private bool _dragging;
    private bool _hovered;
    private Color? _accentOverride;

    public event EventHandler? ValueChanged;
    public event EventHandler? ValueCommitted;

    public NSlider()
    {
        SetStyle(
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.ResizeRedraw |
            ControlStyles.UserPaint |
            ControlStyles.Selectable,
            true);
        Cursor = Cursors.Hand;
        Size = new Size(220, 26);
    }

    public int Minimum
    {
        get => _minimum;
        set
        {
            if (_minimum == value) return;
            _minimum = value;
            if (_maximum < _minimum) _maximum = _minimum;
            SetValueInternal(_value, false);
            Invalidate();
        }
    }

    public int Maximum
    {
        get => _maximum;
        set
        {
            int next = Math.Max(value, _minimum);
            if (_maximum == next) return;
            _maximum = next;
            SetValueInternal(_value, false);
            Invalidate();
        }
    }

    public int Step
    {
        get => _step;
        set => _step = Math.Max(1, value);
    }

    public int Value
    {
        get => _value;
        set => SetValueInternal(value, raise: false);
    }

    public Color? AccentOverride
    {
        get => _accentOverride;
        set { if (_accentOverride != value) { _accentOverride = value; Invalidate(); } }
    }

    public void ApplyTheme(NPalette palette) => Invalidate();

    private void SetValueInternal(int raw, bool raise)
    {
        int clamped = Math.Clamp(raw, _minimum, _maximum);
        if (_step > 1)
        {
            int offset = clamped - _minimum;
            int snapped = (int)Math.Round(offset / (double)_step) * _step;
            clamped = Math.Clamp(_minimum + snapped, _minimum, _maximum);
        }

        if (_value == clamped) return;
        _value = clamped;
        Invalidate();
        if (raise) ValueChanged?.Invoke(this, EventArgs.Empty);
    }

    private float TrackPadding => 10f * (DeviceDpi > 0 ? DeviceDpi / 96f : 1f);

    private void UpdateFromMouseX(int x)
    {
        float pad = TrackPadding;
        float trackW = Math.Max(1f, Width - pad * 2f);
        float t = Math.Clamp((x - pad) / trackW, 0f, 1f);
        int val = _minimum + (int)Math.Round(t * (_maximum - _minimum));
        SetValueInternal(val, raise: true);
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        base.OnMouseEnter(e);
        _hovered = true;
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _hovered = false;
        Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Left && Enabled)
        {
            Focus();
            _dragging = true;
            UpdateFromMouseX(e.X);
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_dragging && Enabled)
            UpdateFromMouseX(e.X);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (_dragging)
        {
            _dragging = false;
            Invalidate();
            ValueCommitted?.Invoke(this, EventArgs.Empty);
        }
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if (!Enabled) return;
        int delta = e.Delta > 0 ? _step : -_step;
        SetValueInternal(_value + delta, raise: true);
        ValueCommitted?.Invoke(this, EventArgs.Empty);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!Enabled) return;
        if (e.KeyCode is Keys.Left or Keys.Down)
        {
            SetValueInternal(_value - _step, raise: true);
            ValueCommitted?.Invoke(this, EventArgs.Empty);
            e.Handled = true;
        }
        else if (e.KeyCode is Keys.Right or Keys.Up)
        {
            SetValueInternal(_value + _step, raise: true);
            ValueCommitted?.Invoke(this, EventArgs.Empty);
            e.Handled = true;
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var p = NTheme.Current;
        float scale = DeviceDpi > 0 ? DeviceDpi / 96f : 1f;

        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;

        using (var bg = new SolidBrush(NTheme.ResolveOpaqueBg(Parent, p)))
            g.FillRectangle(bg, ClientRectangle);

        float pad = TrackPadding;
        float trackH = 4.5f * scale;
        float cy = Height / 2f;
        float trackW = Math.Max(1f, Width - pad * 2f);
        float t = _maximum > _minimum ? (float)(_value - _minimum) / (_maximum - _minimum) : 0f;
        float thumbX = pad + t * trackW;

        var accent = !Enabled ? p.TextMuted : (_accentOverride ?? p.Accent);

        // Background track
        var trackRect = new RectangleF(pad, cy - trackH / 2f, trackW, trackH);
        using (var trackPath = NTheme.CreateRoundedRect(trackRect, trackH / 2f))
        using (var trackBrush = new SolidBrush(p.Border))
            g.FillPath(trackBrush, trackPath);

        // Active filled track
        float fillW = Math.Max(trackH, thumbX - pad);
        if (t > 0.001f)
        {
            var fillRect = new RectangleF(pad, cy - trackH / 2f, fillW, trackH);
            using var fillPath = NTheme.CreateRoundedRect(fillRect, trackH / 2f);
            using var fillBrush = new SolidBrush(accent);
            g.FillPath(fillBrush, fillPath);
        }

        // Thumb circle
        float thumbDia = (_dragging ? 15f : _hovered ? 14f : 12.5f) * scale;
        var thumbRect = new RectangleF(thumbX - thumbDia / 2f, cy - thumbDia / 2f, thumbDia, thumbDia);

        if (_dragging || _hovered)
        {
            float halo = thumbDia + 6f * scale;
            using var haloBrush = new SolidBrush(NTheme.WithAlpha(accent, 45));
            g.FillEllipse(haloBrush, thumbX - halo / 2f, cy - halo / 2f, halo, halo);
        }

        using var outerBrush = new SolidBrush(p.IsDark ? Color.FromArgb(245, 245, 248) : Color.White);
        using var outerPen = new Pen(accent, 2.2f * scale);
        g.FillEllipse(outerBrush, thumbRect);
        g.DrawEllipse(outerPen, thumbRect);
    }
}
