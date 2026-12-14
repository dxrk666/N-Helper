using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace NHelper.Ui.Controls;

/// <summary>
/// Compact pill-style toggle switch in Nitro Orange (#FF6B00) for clean binary hardware states.
/// </summary>
public sealed class NToggle : Control, INThemedControl
{
    private bool _checked;
    private bool _hovered;
    private Color? _onColor;

    public event EventHandler? CheckedChanged;

    public NToggle()
    {
        SetStyle(
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.ResizeRedraw |
            ControlStyles.UserPaint |
            ControlStyles.Selectable,
            true);
        Cursor = Cursors.Hand;
        Size = new Size(38, 20);
    }

    public bool Checked
    {
        get => _checked;
        set
        {
            if (_checked == value) return;
            _checked = value;
            Invalidate();
        }
    }

    public Color? OnColor
    {
        get => _onColor;
        set { if (_onColor != value) { _onColor = value; Invalidate(); } }
    }

    public void ApplyTheme(NPalette palette) => Invalidate();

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

    protected override void OnClick(EventArgs e)
    {
        base.OnClick(e);
        if (!Enabled) return;
        _checked = !_checked;
        Invalidate();
        CheckedChanged?.Invoke(this, EventArgs.Empty);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (Enabled && (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter))
        {
            OnClick(EventArgs.Empty);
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

        float pillH = Math.Min(Height - 2f, 20f * scale);
        float pillW = Math.Min(Width - 2f, 38f * scale);
        float x = (Width - pillW) / 2f;
        float y = (Height - pillH) / 2f;
        var rect = new RectangleF(x, y, pillW, pillH);

        var accent = _onColor ?? p.Accent;
        Color track = !Enabled
            ? p.BorderSubtle
            : _checked
                ? (_hovered ? NTheme.Blend(accent, Color.White, 0.12f) : accent)
                : (_hovered ? NTheme.Blend(p.Border, p.TextSecondary, 0.2f) : p.Border);

        using (var path = NTheme.CreateRoundedRect(rect, pillH / 2f))
        using (var brush = new SolidBrush(track))
            g.FillPath(brush, path);

        float margin = 3f * scale;
        float knob = pillH - margin * 2f;
        float knobX = _checked ? (rect.Right - margin - knob) : (rect.Left + margin);
        using var knobBrush = new SolidBrush(Enabled ? Color.White : p.TextMuted);
        g.FillEllipse(knobBrush, knobX, rect.Top + margin, knob, knob);
    }
}
