using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Windows.Forms;

namespace NHelper.Ui.Controls;

/// <summary>
/// Signature G-Helper-style section header row: crisp vector icon + bold section title on the left,
/// live telemetry or status value right-aligned on the right.
/// </summary>
public sealed class NSectionHeader : Control, INThemedControl
{
    private NIconKind _icon = NIconKind.None;
    private string _title = string.Empty;
    private string _rightText = string.Empty;
    private Color? _iconColor;
    private Color? _rightColor;
    private Font? _ownedFont;

    public NSectionHeader()
    {
        SetStyle(
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.ResizeRedraw |
            ControlStyles.UserPaint,
            true);
        _ownedFont = new Font("Segoe UI", 9f, FontStyle.Bold, GraphicsUnit.Point);
        Font = _ownedFont;
        Size = new Size(380, 22);
    }

    public NIconKind IconKind
    {
        get => _icon;
        set { if (_icon != value) { _icon = value; Invalidate(); } }
    }

    public string Title
    {
        get => _title;
        set { if (_title != value) { _title = value; Invalidate(); } }
    }

    public string RightText
    {
        get => _rightText;
        set { if (_rightText != value) { _rightText = value; Invalidate(); } }
    }

    public Color? IconColor
    {
        get => _iconColor;
        set { if (_iconColor != value) { _iconColor = value; Invalidate(); } }
    }

    public Color? RightColor
    {
        get => _rightColor;
        set { if (_rightColor != value) { _rightColor = value; Invalidate(); } }
    }

    public void ApplyTheme(NPalette palette) => Invalidate();

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var p = NTheme.Current;
        float scale = DeviceDpi > 0 ? DeviceDpi / 96f : 1f;

        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

        using (var bg = new SolidBrush(NTheme.ResolveOpaqueBg(Parent, p)))
            g.FillRectangle(bg, ClientRectangle);

        float x = 0f;
        if (_icon != NIconKind.None)
        {
            float iconSz = 15f * scale;
            NVectorIcons.Draw(g, _icon, new RectangleF(0f, (Height - iconSz) / 2f, iconSz, iconSz), _iconColor ?? p.Accent, 1.6f);
            x = iconSz + 6f * scale;
        }

        using var sfL = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap, Trimming = StringTrimming.EllipsisCharacter };
        using var sfR = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap, Trimming = StringTrimming.EllipsisCharacter };

        float rightWidth = 0f;
        if (!string.IsNullOrEmpty(_rightText))
        {
            using var rightFont = new Font("Segoe UI", 8.2f, FontStyle.Regular, GraphicsUnit.Point);
            var sz = g.MeasureString(_rightText, rightFont);
            rightWidth = Math.Min(Width * 0.56f, sz.Width + 6f * scale);
            using var rightBrush = new SolidBrush(_rightColor ?? p.TextSecondary);
            g.DrawString(_rightText, rightFont, rightBrush, new RectangleF(Width - rightWidth, 0, rightWidth, Height), sfR);
        }

        using var titleBrush = new SolidBrush(p.TextPrimary);
        g.DrawString(_title, Font, titleBrush, new RectangleF(x, 0, Math.Max(20f, Width - x - rightWidth - 4f * scale), Height), sfL);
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
