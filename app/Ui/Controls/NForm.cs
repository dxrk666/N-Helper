using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

namespace NHelper.Ui.Controls;

/// <summary>
/// Clean-room base WinForms window with Windows 11 DWM dark/light chrome,
/// rounded corners, zero-flicker double buffering, and Per-Monitor DPI helpers.
/// </summary>
public class NForm : Form
{
    private readonly List<Font> _ownedFonts = new();

    public NForm()
    {
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = TrackFont(new Font("Segoe UI", 9f, FontStyle.Regular, GraphicsUnit.Point));
        DoubleBuffered = true;
        KeyPreview = true;
        StartPosition = FormStartPosition.Manual;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowIcon = false;
    }

    internal int OwnedFontCount => _ownedFonts.Count;

    protected Font TrackFont(Font font)
    {
        if (!_ownedFonts.Exists(f => ReferenceEquals(f, font)))
            _ownedFonts.Add(font);
        return font;
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
        {
            foreach (var font in _ownedFonts)
                font.Dispose();
            _ownedFonts.Clear();
        }
    }

    protected float DpiScale => DeviceDpi > 0 ? DeviceDpi / 96f : 1f;

    protected int S(int logicalPx) => (int)Math.Round(logicalPx * DpiScale);

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ApplyTheme();
    }

    public virtual void ApplyTheme()
    {
        var p = NTheme.Current;
        BackColor = p.Surface;
        ForeColor = p.TextPrimary;
        if (IsHandleCreated)
            NTheme.ApplyDwmChrome(Handle, p);

        ApplyThemeToChildren(this, p);
        Invalidate(true);
    }

    private static void ApplyThemeToChildren(Control parent, NPalette p)
    {
        foreach (Control c in parent.Controls)
        {
            if (c is INThemedControl themed)
            {
                themed.ApplyTheme(p);
            }
            else if (c is TextBox tb)
            {
                tb.BackColor = p.InputBg;
                tb.ForeColor = p.TextPrimary;
                tb.BorderStyle = BorderStyle.FixedSingle;
            }
            else if (c is ListBox lb)
            {
                lb.BackColor = p.Card;
                lb.ForeColor = p.TextPrimary;
                lb.BorderStyle = BorderStyle.FixedSingle;
            }
            else if (c is CheckBox cb)
            {
                cb.ForeColor = p.TextPrimary;
                cb.BackColor = Color.Transparent;
            }
            else if (c is Panel pnl && pnl.Tag as string == "card")
            {
                pnl.BackColor = p.Card;
            }

            if (c.HasChildren)
                ApplyThemeToChildren(c, p);
        }
    }
}

public interface INThemedControl
{
    void ApplyTheme(NPalette palette);
}
