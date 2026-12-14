using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Windows.Forms;

namespace NHelper.Ui.Controls;

/// <summary>
/// Segmented pill tab strip with Nitro Orange active indicator.
/// </summary>
public sealed class NTabStrip : Control, INThemedControl
{
    private readonly List<string> _tabs = new();
    private int _selectedIndex;
    private int _hoveredIndex = -1;
    private Font? _ownedFont;

    public event EventHandler? SelectedIndexChanged;

    public NTabStrip()
    {
        SetStyle(
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.ResizeRedraw |
            ControlStyles.UserPaint |
            ControlStyles.Selectable,
            true);
        Cursor = Cursors.Hand;
        _ownedFont = new Font("Segoe UI", 8.8f, FontStyle.Regular, GraphicsUnit.Point);
        Font = _ownedFont;
        Size = new Size(300, 34);
    }

    public int SelectedIndex
    {
        get => _selectedIndex;
        set
        {
            if (_tabs.Count == 0) return;
            int clamped = Math.Clamp(value, 0, _tabs.Count - 1);
            if (_selectedIndex == clamped) return;
            _selectedIndex = clamped;
            Invalidate();
            SelectedIndexChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public void SetTabs(params string[] labels)
    {
        _tabs.Clear();
        _tabs.AddRange(labels);
        if (_selectedIndex >= _tabs.Count) _selectedIndex = Math.Max(0, _tabs.Count - 1);
        Invalidate();
    }

    public void ApplyTheme(NPalette palette) => Invalidate();

    private int HitTest(int x)
    {
        if (_tabs.Count == 0 || Width <= 0) return -1;
        float tabW = (float)Width / _tabs.Count;
        return Math.Clamp((int)(x / tabW), 0, _tabs.Count - 1);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int idx = HitTest(e.X);
        if (idx != _hoveredIndex)
        {
            _hoveredIndex = idx;
            Invalidate();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _hoveredIndex = -1;
        Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        int idx = HitTest(e.X);
        if (idx >= 0) SelectedIndex = idx;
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
        float radius = 8f * scale;
        using (var outerPath = NTheme.CreateRoundedRect(outer, radius))
        using (var cardBrush = new SolidBrush(p.Card))
        using (var borderPen = new Pen(p.BorderSubtle, 1f * scale))
        {
            g.FillPath(cardBrush, outerPath);
            g.DrawPath(borderPen, outerPath);
        }

        if (_tabs.Count == 0) return;

        float pad = 3f * scale;
        float innerW = Width - pad * 2f;
        float innerH = Height - pad * 2f;
        float tabW = innerW / _tabs.Count;

        for (int i = 0; i < _tabs.Count; i++)
        {
            var r = new RectangleF(pad + i * tabW, pad, tabW, innerH);
            bool active = i == _selectedIndex;
            bool hovered = i == _hoveredIndex && !active;

            if (active || hovered)
            {
                var fill = active ? p.Tile : NTheme.WithAlpha(p.TileHover, 140);
                using var tp = NTheme.CreateRoundedRect(r, 6f * scale);
                using var tb = new SolidBrush(fill);
                g.FillPath(tb, tp);

                if (active)
                {
                    using var activePen = new Pen(p.Accent, 1.5f * scale);
                    g.DrawPath(activePen, tp);
                }
            }

            using var font = active
                ? new Font(Font.FontFamily, Font.Size, FontStyle.Bold, Font.Unit)
                : (Font)Font.Clone();
            using var fg = new SolidBrush(active ? p.TextPrimary : p.TextSecondary);
            using var sf = new StringFormat
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center,
                Trimming = StringTrimming.EllipsisCharacter,
                FormatFlags = StringFormatFlags.NoWrap
            };
            g.DrawString(_tabs[i], font, fg, r, sf);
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
