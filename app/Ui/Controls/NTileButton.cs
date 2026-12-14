using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Windows.Forms;

namespace NHelper.Ui.Controls;

public enum NTileLayout
{
    IconTop,
    IconLeft,
    TextOnly
}

/// <summary>
/// G-Helper-inspired rounded tile button with vector icon, crisp 2px semantic active border,
/// subtle tinted active background, hover/press feedback, and optional status indicator dot.
/// </summary>
public sealed class NTileButton : Control, INThemedControl
{
    private bool _active;
    private bool _hovered;
    private bool _pressed;
    private bool _secondary;
    private bool _accentFilled;
    private bool _showDot;
    private Color _activeColor = NTheme.PerformanceColor;
    private Color _dotColor = NTheme.PerformanceColor;
    private NIconKind _icon = NIconKind.None;
    private NTileLayout _layout = NTileLayout.IconTop;
    private string? _subText;
    private int _cornerRadius = 8;
    private Font? _ownedFont;

    public NTileButton()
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
        Size = new Size(88, 60);
    }

    public bool Active
    {
        get => _active;
        set { if (_active != value) { _active = value; Invalidate(); } }
    }

    public Color ActiveColor
    {
        get => _activeColor;
        set { if (_activeColor != value) { _activeColor = value; Invalidate(); } }
    }

    public bool Secondary
    {
        get => _secondary;
        set { if (_secondary != value) { _secondary = value; Invalidate(); } }
    }

    public bool AccentFilled
    {
        get => _accentFilled;
        set { if (_accentFilled != value) { _accentFilled = value; Invalidate(); } }
    }

    public bool ShowDot
    {
        get => _showDot;
        set { if (_showDot != value) { _showDot = value; Invalidate(); } }
    }

    public Color DotColor
    {
        get => _dotColor;
        set { if (_dotColor != value) { _dotColor = value; Invalidate(); } }
    }

    public NIconKind IconKind
    {
        get => _icon;
        set { if (_icon != value) { _icon = value; Invalidate(); } }
    }

    public NTileLayout TileLayout
    {
        get => _layout;
        set { if (_layout != value) { _layout = value; Invalidate(); } }
    }

    public string? SubText
    {
        get => _subText;
        set { if (_subText != value) { _subText = value; Invalidate(); } }
    }

    public int CornerRadius
    {
        get => _cornerRadius;
        set { if (_cornerRadius != value) { _cornerRadius = value; Invalidate(); } }
    }

    public void ApplyTheme(NPalette palette) => Invalidate();

    protected override void OnTextChanged(EventArgs e)
    {
        base.OnTextChanged(e);
        Invalidate();
    }

    protected override void OnEnabledChanged(EventArgs e)
    {
        base.OnEnabledChanged(e);
        Cursor = Enabled ? Cursors.Hand : Cursors.Default;
        Invalidate();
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
        _pressed = false;
        Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Left && Enabled)
        {
            _pressed = true;
            Invalidate();
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (_pressed)
        {
            _pressed = false;
            Invalidate();
        }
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
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

        // Paint opaque parent surface behind rounded corners
        using (var parentBg = new SolidBrush(NTheme.ResolveOpaqueBg(Parent, p)))
            g.FillRectangle(parentBg, ClientRectangle);

        var bounds = new RectangleF(1f, 1f, Width - 2.5f, Height - 2.5f);
        float radius = _cornerRadius * scale;

        Color fill;
        Color border;
        float borderWidth;
        Color fg;

        var activeColor = (_activeColor.IsEmpty || _activeColor == NTheme.PerformanceColor)
            ? p.Accent
            : _activeColor;

        if (!Enabled)
        {
            fill = p.IsDark ? NTheme.Blend(p.Surface, p.Tile, 0.45f) : NTheme.Blend(p.Surface, p.Tile, 0.6f);
            border = p.BorderSubtle;
            borderWidth = 1f * scale;
            fg = p.TextMuted;
        }
        else if (_accentFilled)
        {
            var baseCol = activeColor;
            fill = _pressed ? NTheme.Blend(baseCol, Color.Black, 0.16f)
                 : _hovered ? NTheme.Blend(baseCol, Color.White, 0.10f)
                 : baseCol;
            border = fill;
            borderWidth = 1f * scale;
            fg = Color.White;
        }
        else
        {
            var baseTile = _secondary ? p.Card : p.Tile;
            if (_active)
            {
                float tint = p.IsDark ? 0.15f : 0.10f;
                fill = _pressed ? NTheme.Blend(p.TilePressed, activeColor, tint)
                     : _hovered ? NTheme.Blend(p.TileHover, activeColor, tint + 0.04f)
                     : NTheme.Blend(baseTile, activeColor, tint);
                border = activeColor;
                borderWidth = 1.85f * scale;
                fg = p.TextPrimary;
            }
            else
            {
                fill = _pressed ? p.TilePressed : _hovered ? p.TileHover : baseTile;
                border = _hovered ? NTheme.Blend(p.Border, p.TextSecondary, 0.35f) : p.BorderSubtle;
                borderWidth = 1f * scale;
                fg = _secondary ? p.TextSecondary : p.TextPrimary;
            }
        }

        using var path = NTheme.CreateRoundedRect(bounds, radius);
        using (var bgBrush = new SolidBrush(fill))
            g.FillPath(bgBrush, path);

        using (var pen = new Pen(border, borderWidth))
            g.DrawPath(pen, path);

        if (Focused && Enabled)
        {
            var focusRect = RectangleF.Inflate(bounds, -2f * scale, -2f * scale);
            using var fp = NTheme.CreateRoundedRect(focusRect, Math.Max(2f, radius - 2f));
            using var fPen = new Pen(NTheme.WithAlpha(p.Accent, 140), 1f * scale) { DashStyle = DashStyle.Dot };
            g.DrawPath(fPen, fp);
        }

        Color iconColor = !Enabled ? p.TextMuted
                        : _accentFilled ? Color.White
                        : _active ? activeColor
                        : p.TextSecondary;

        using var textBrush = new SolidBrush(fg);
        using var subBrush = new SolidBrush(_accentFilled ? Color.FromArgb(220, 255, 255, 255) : p.TextMuted);

        if (_layout == NTileLayout.IconTop && _icon != NIconKind.None)
        {
            float iconSz = 19f * scale;
            bool hasSub = !string.IsNullOrEmpty(_subText);
            float topOffset = hasSub ? 7f * scale : 10f * scale;
            var iconRect = new RectangleF((Width - iconSz) / 2f, topOffset, iconSz, iconSz);
            NVectorIcons.Draw(g, _icon, iconRect, iconColor, 1.65f);

            using var sf = new StringFormat
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Near,
                Trimming = StringTrimming.EllipsisCharacter,
                FormatFlags = StringFormatFlags.NoWrap
            };
            using var labelFont = _active
                ? new Font(Font.FontFamily, Font.Size, FontStyle.Bold, Font.Unit)
                : (Font)Font.Clone();

            float textY = iconRect.Bottom + 4f * scale;
            var textRect = new RectangleF(4f * scale, textY, Width - 8f * scale, Height - textY - 3f * scale);
            g.DrawString(Text, labelFont, textBrush, textRect, sf);

            if (hasSub)
            {
                using var subFont = new Font(Font.FontFamily, Math.Max(7f, Font.Size - 1.5f), FontStyle.Regular, Font.Unit);
                var subRect = new RectangleF(4f * scale, textY + 14f * scale, Width - 8f * scale, 14f * scale);
                g.DrawString(_subText, subFont, subBrush, subRect, sf);
            }
        }
        else if (_layout == NTileLayout.IconLeft && _icon != NIconKind.None)
        {
            float iconSz = 15f * scale;
            float gap = 6f * scale;
            using var labelFont = _active
                ? new Font(Font.FontFamily, Font.Size, FontStyle.Bold, Font.Unit)
                : (Font)Font.Clone();

            var textSize = g.MeasureString(Text, labelFont);
            float totalW = iconSz + (string.IsNullOrEmpty(Text) ? 0f : gap + Math.Min(textSize.Width, Width - iconSz - 14f * scale));
            float startX = Math.Max(8f * scale, (Width - totalW) / 2f);

            var iconRect = new RectangleF(startX, (Height - iconSz) / 2f, iconSz, iconSz);
            NVectorIcons.Draw(g, _icon, iconRect, iconColor, 1.6f);

            if (!string.IsNullOrEmpty(Text))
            {
                using var sf = new StringFormat
                {
                    Alignment = StringAlignment.Near,
                    LineAlignment = StringAlignment.Center,
                    Trimming = StringTrimming.EllipsisCharacter,
                    FormatFlags = StringFormatFlags.NoWrap
                };
                var textRect = new RectangleF(iconRect.Right + gap, 0, Width - iconRect.Right - gap - 6f * scale, Height);
                g.DrawString(Text, labelFont, textBrush, textRect, sf);
            }
        }
        else
        {
            using var sf = new StringFormat
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center,
                Trimming = StringTrimming.EllipsisCharacter,
                FormatFlags = StringFormatFlags.NoWrap
            };
            using var labelFont = _active
                ? new Font(Font.FontFamily, Font.Size, FontStyle.Bold, Font.Unit)
                : (Font)Font.Clone();

            if (!string.IsNullOrEmpty(_subText))
            {
                var r1 = new RectangleF(4f * scale, Height * 0.14f, Width - 8f * scale, Height * 0.44f);
                var r2 = new RectangleF(4f * scale, Height * 0.56f, Width - 8f * scale, Height * 0.34f);
                g.DrawString(Text, labelFont, textBrush, r1, sf);
                using var subFont = new Font(Font.FontFamily, Math.Max(7f, Font.Size - 1.5f), FontStyle.Regular, Font.Unit);
                g.DrawString(_subText, subFont, subBrush, r2, sf);
            }
            else
            {
                g.DrawString(Text, labelFont, textBrush, new RectangleF(4f * scale, 0, Width - 8f * scale, Height), sf);
            }
        }

        if (_showDot)
        {
            float dotSz = 6f * scale;
            var dotCol = (_dotColor.IsEmpty || _dotColor == NTheme.PerformanceColor) ? p.Accent : _dotColor;
            using var db = new SolidBrush(dotCol);
            g.FillEllipse(db, Width - dotSz - 6f * scale, 6f * scale, dotSz, dotSz);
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
