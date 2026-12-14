using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Windows.Forms;

namespace NHelper.Ui.Controls;

/// <summary>
/// 100% pure GDI+ custom dropdown control with themed dark/light popup menu.
/// Eliminates all native Win32 ComboBox white borders and dropdown flashes.
/// </summary>
public sealed class NComboBox : Control, INThemedControl
{
    private readonly ItemList _items;
    private int _selectedIndex = -1;
    private bool _hovered;
    private bool _menuOpen;
    private ContextMenuStrip? _menu;
    private Font? _ownedFont;

    public event EventHandler? SelectedIndexChanged;

    public NComboBox()
    {
        _items = new ItemList(this);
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
        Size = new Size(160, 28);
    }

    public ItemList Items => _items;

    public int SelectedIndex
    {
        get => _selectedIndex;
        set
        {
            int next = _items.Count == 0 ? -1 : Math.Clamp(value, -1, _items.Count - 1);
            if (_selectedIndex == next) return;
            _selectedIndex = next;
            Invalidate();
            SelectedIndexChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public object? SelectedItem =>
        _selectedIndex >= 0 && _selectedIndex < _items.Count ? _items[_selectedIndex] : null;

    public void ApplyTheme(NPalette palette) => Invalidate();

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
        Invalidate();
    }

    protected override void OnClick(EventArgs e)
    {
        base.OnClick(e);
        if (!Enabled || _items.Count == 0) return;
        OpenPopupMenu();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if (!Enabled || _items.Count == 0) return;
        int next = e.Delta < 0
            ? Math.Min(_items.Count - 1, Math.Max(0, _selectedIndex) + 1)
            : Math.Max(0, _selectedIndex - 1);
        SelectedIndex = next;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!Enabled || _items.Count == 0) return;
        if (e.KeyCode is Keys.Space or Keys.Enter or Keys.Down && e.Alt)
        {
            OpenPopupMenu();
            e.Handled = true;
        }
        else if (e.KeyCode == Keys.Down)
        {
            SelectedIndex = Math.Min(_items.Count - 1, _selectedIndex + 1);
            e.Handled = true;
        }
        else if (e.KeyCode == Keys.Up)
        {
            SelectedIndex = Math.Max(0, _selectedIndex - 1);
            e.Handled = true;
        }
    }

    private void OpenPopupMenu()
    {
        _menu?.Dispose();
        _menu = new ContextMenuStrip
        {
            ShowImageMargin = false,
            MinimumSize = new Size(Width, 10),
            Font = Font,
            Renderer = new DropdownMenuRenderer()
        };

        for (int i = 0; i < _items.Count; i++)
        {
            int idx = i;
            var label = _items[i]?.ToString() ?? string.Empty;
            var mi = new ToolStripMenuItem(label)
            {
                Checked = idx == _selectedIndex,
                AutoSize = true,
                Padding = new Padding(4, 3, 12, 3)
            };
            mi.Click += (_, _) => SelectedIndex = idx;
            _menu.Items.Add(mi);
        }

        _menu.Closed += (_, _) =>
        {
            _menuOpen = false;
            Invalidate();
        };

        _menuOpen = true;
        Invalidate();
        _menu.Show(this, new Point(0, Height + 2));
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

        var rect = new RectangleF(0.75f, 0.75f, Width - 1.75f, Height - 1.75f);
        float radius = 7f * scale;

        var fill = !Enabled ? p.Card
                 : _menuOpen ? p.TileHover
                 : _hovered ? p.TileHover
                 : p.Tile;
        var border = _menuOpen ? p.Accent
                   : _hovered ? NTheme.Blend(p.Border, p.TextSecondary, 0.35f)
                   : p.Border;

        using (var path = NTheme.CreateRoundedRect(rect, radius))
        using (var fillBrush = new SolidBrush(fill))
        using (var borderPen = new Pen(border, _menuOpen ? 1.5f * scale : 1f * scale))
        {
            g.FillPath(fillBrush, path);
            g.DrawPath(borderPen, path);
        }

        string text = SelectedItem?.ToString() ?? string.Empty;
        using var fgBrush = new SolidBrush(Enabled ? p.TextPrimary : p.TextMuted);
        using var sf = new StringFormat
        {
            Alignment = StringAlignment.Near,
            LineAlignment = StringAlignment.Center,
            Trimming = StringTrimming.EllipsisCharacter,
            FormatFlags = StringFormatFlags.NoWrap
        };
        var textRect = new RectangleF(9f * scale, 0, Math.Max(1f, Width - 26f * scale), Height);
        g.DrawString(text, Font, fgBrush, textRect, sf);

        float cx = Width - 12f * scale;
        float cy = Height / 2f;
        float cw = 3.8f * scale;
        float ch = 2.2f * scale;
        using var arrowPen = new Pen(Enabled ? p.TextSecondary : p.TextMuted, 1.5f * scale)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round
        };
        g.DrawLines(arrowPen, new[]
        {
            new PointF(cx - cw, cy - ch * 0.5f),
            new PointF(cx, cy + ch),
            new PointF(cx + cw, cy - ch * 0.5f)
        });
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _menu?.Dispose();
            _menu = null;
        }
        base.Dispose(disposing);
        if (disposing)
        {
            _ownedFont?.Dispose();
            _ownedFont = null;
        }
    }

    public sealed class ItemList
    {
        private readonly NComboBox _owner;
        private readonly List<object> _list = new();

        internal ItemList(NComboBox owner) => _owner = owner;

        public int Count => _list.Count;
        public object this[int index] => _list[index];

        public void Add(object item)
        {
            _list.Add(item);
            _owner.Invalidate();
        }

        public void AddRange(object[] items)
        {
            _list.AddRange(items);
            _owner.Invalidate();
        }

        public void Clear()
        {
            _list.Clear();
            _owner._selectedIndex = -1;
            _owner.Invalidate();
        }

        public int IndexOf(object item) => _list.IndexOf(item);
    }

    private sealed class DropdownMenuRenderer : ToolStripProfessionalRenderer
    {
        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            using var b = new SolidBrush(NTheme.Current.Card);
            e.Graphics.FillRectangle(b, e.AffectedBounds);
        }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            using var pen = new Pen(NTheme.Current.Border);
            e.Graphics.DrawRectangle(pen, 0, 0, e.AffectedBounds.Width - 1, e.AffectedBounds.Height - 1);
        }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            var p = NTheme.Current;
            bool sel = e.Item.Selected || (e.Item is ToolStripMenuItem mi && mi.Checked);
            var fill = e.Item.Selected
                ? NTheme.Blend(p.Card, p.Accent, p.IsDark ? 0.30f : 0.16f)
                : sel
                    ? NTheme.Blend(p.Card, p.Accent, p.IsDark ? 0.14f : 0.08f)
                    : p.Card;
            using var b = new SolidBrush(fill);
            e.Graphics.FillRectangle(b, new Rectangle(2, 1, e.Item.Width - 4, e.Item.Height - 2));
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = NTheme.Current.TextPrimary;
            base.OnRenderItemText(e);
        }
    }
}
