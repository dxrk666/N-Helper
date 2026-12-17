using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using NHelper.Engine;
using NHelper.Enums;
using NHelper.Localization;

namespace NHelper.Ui;

/// <summary>
/// Clean-room bottom-center OSD toast rendered via UpdateLayeredWindow (click-through,
/// zero flicker, no focus steal). Displays our circular Nitro N badge colored by mode.
/// </summary>
public sealed class OsdForm : Form
{
    private const byte AC_SRC_OVER = 0x00;
    private const byte AC_SRC_ALPHA = 0x01;
    private const int ULW_ALPHA = 0x00000002;
    private const int WS_EX_TOPMOST = 0x00000008;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_LAYERED = 0x00080000;
    private const int WS_EX_NOACTIVATE = 0x08000000;

    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const int SW_HIDE = 0;
    private const int SW_SHOWNOACTIVATE = 4;

    /// <summary>
    /// Semantic non-mode danger red (#DC2626) used for muted/disabled Fn OSD badges;
    /// deliberately distinct from Performance mode LED red (#F0283C) and maintains >= 4.5:1 AA contrast with white.
    /// </summary>
    internal static readonly Color FnOffDangerRed = Color.FromArgb(220, 38, 38);

    private readonly System.Windows.Forms.Timer _animTimer;
    private readonly Stopwatch _clock = new();
    private Bitmap? _bitmap;
    private Point _targetPos;
    private int _slidePx;
    private bool _showing;

    public OsdForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        Size = new Size(1, 1);
        SetStyle(ControlStyles.Opaque | ControlStyles.UserPaint | ControlStyles.Selectable, false);

        _animTimer = new System.Windows.Forms.Timer { Interval = 16 };
        _animTimer.Tick += OnAnimTick;
    }

    protected override bool ShowWithoutActivation => true;

    internal bool IsAnimTimerRunning => _animTimer.Enabled;
    internal bool HasToastBitmap => _bitmap != null;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WS_EX_TOPMOST | WS_EX_LAYERED | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT;
            return cp;
        }
    }

    public void ShowMode(PowerProfile profile, string? subtitle = null)
    {
        var title = profile switch
        {
            PowerProfile.Eco => Loc.Get("Loc_ModeEco"),
            PowerProfile.Quiet => Loc.Get("Loc_ModeQuiet"),
            PowerProfile.Balanced => Loc.Get("Loc_ModeBalanced"),
            PowerProfile.Performance => Loc.Get("Loc_ModePerformance"),
            PowerProfile.Turbo => Loc.Get("Loc_ModeTurbo"),
            _ => profile.ToString()
        };
        ShowToast(title, subtitle ?? "N-Helper", NTheme.GetModeColor(profile), icon: null);
    }

    public void ShowStatus(string title, string? subtitle = null) =>
        ShowStatus(title, subtitle, OsdBadgeKind.Default);

    public void ShowStatus(string title, string? subtitle, OsdBadgeKind badge)
    {
        var (badgeColor, icon) = ResolveBadgeStyle(badge, NTheme.IsDarkMode);
        ShowToast(title, subtitle ?? "N-Helper", badgeColor, icon);
    }

    internal static (Color BadgeColor, NIconKind? Icon) ResolveBadgeStyle(OsdBadgeKind badge, bool isDark) => badge switch
    {
        OsdBadgeKind.MicOn => (NTheme.InfoBlue, NIconKind.MicOn),
        OsdBadgeKind.MicOff => (FnOffDangerRed, NIconKind.MicOff),
        OsdBadgeKind.TouchpadOn => (NTheme.InfoBlue, NIconKind.TouchpadOn),
        OsdBadgeKind.TouchpadOff => (FnOffDangerRed, NIconKind.TouchpadOff),
        _ => (NTheme.GetPalette(isDark, NTheme.Accent).Accent, null)
    };

    internal static (Color CardFill, Color TitleColor, Color SubtitleColor, Color BorderColor) ResolveCardColors(Color accent, bool isDark)
    {
        if (isDark)
        {
            return (
                CardFill: Color.FromArgb(236, 22, 22, 26),
                TitleColor: Color.FromArgb(245, 245, 248),
                SubtitleColor: Color.FromArgb(168, 168, 180),
                BorderColor: NTheme.WithAlpha(accent, 190));
        }

        var lightCardBase = Color.FromArgb(248, 249, 252);
        var adaptedBorder = NTheme.EnsureContrast(accent, lightCardBase, 3.0);
        return (
            CardFill: Color.FromArgb(244, lightCardBase.R, lightCardBase.G, lightCardBase.B),
            TitleColor: NTheme.DarkInk,
            SubtitleColor: Color.FromArgb(72, 76, 92),
            BorderColor: NTheme.WithAlpha(adaptedBorder, 215));
    }

    internal static Color GetContrastingIconColor(Color badgeColor) =>
        NTheme.GetContrastRatio(Color.White, badgeColor) >= NTheme.GetContrastRatio(NTheme.DarkInk, badgeColor)
            ? Color.White
            : NTheme.DarkInk;

    public Bitmap RenderToastBitmap(string title, string subtitle, Color accent, float scale = 1f) =>
        RenderToastBitmap(title, subtitle, accent, scale, icon: null);

    public Bitmap RenderToastBitmap(string title, string subtitle, Color accent, float scale, NIconKind? icon)
    {
        bool isDark = NTheme.IsDarkMode;
        var (cardFill, titleColor, subtitleColor, borderColor) = ResolveCardColors(accent, isDark);

        int w = (int)Math.Round(276 * scale);
        int h = (int)Math.Round(64 * scale);
        var bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.Clear(Color.Transparent);

        var rect = new RectangleF(1f, 1f, w - 2.5f, h - 2.5f);
        float radius = 14f * scale;
        using var path = NTheme.CreateRoundedRect(rect, radius);
        using var bg = new SolidBrush(cardFill);
        using var border = new Pen(borderColor, 1.6f * scale);
        g.FillPath(bg, path);
        g.DrawPath(border, path);

        float badgeSz = 36f * scale;
        var badgeRect = new RectangleF(14f * scale, (h - badgeSz) / 2f, badgeSz, badgeSz);
        if (icon is NIconKind iconKind)
            DrawIconBadge(g, badgeRect, accent, iconKind, scale, isDark);
        else
            NLogoRenderer.DrawBadge(g, badgeRect, accent);

        float textX = badgeRect.Right + 12f * scale;
        float textW = w - textX - 12f * scale;
        using var titleFont = new Font("Segoe UI", 12.5f * scale, FontStyle.Bold, GraphicsUnit.Pixel);
        using var subFont = new Font("Segoe UI", 10.5f * scale, FontStyle.Regular, GraphicsUnit.Pixel);
        using var titleBrush = new SolidBrush(titleColor);
        using var subBrush = new SolidBrush(subtitleColor);
        using var sf = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };

        g.DrawString(title, titleFont, titleBrush, new RectangleF(textX, 13f * scale, textW, 22f * scale), sf);
        g.DrawString(subtitle, subFont, subBrush, new RectangleF(textX, 34f * scale, textW, 18f * scale), sf);

        return bmp;
    }

    private static void DrawIconBadge(Graphics g, RectangleF bounds, Color badgeColor, NIconKind iconKind, float scale, bool isDark)
    {
        float size = Math.Min(bounds.Width, bounds.Height);
        float pad = Math.Max(0.75f, size * 0.04f);
        var circle = new RectangleF(
            bounds.X + (bounds.Width - size) / 2f + pad,
            bounds.Y + (bounds.Height - size) / 2f + pad,
            size - pad * 2f,
            size - pad * 2f);

        // Soft outer glow matching NLogoRenderer badge elevation
        var glowRect = RectangleF.Inflate(circle, 2.5f * scale, 2.5f * scale);
        using (var glowBrush = new SolidBrush(NTheme.WithAlpha(badgeColor, isDark ? 42 : 34)))
            g.FillEllipse(glowBrush, glowRect);

        var iconFg = GetContrastingIconColor(badgeColor);
        bool darkGlyph = iconFg == NTheme.DarkInk;
        var topColor = NTheme.Blend(badgeColor, Color.White, darkGlyph ? 0.08f : 0.04f);
        var botColor = NTheme.Blend(badgeColor, darkGlyph ? NTheme.DarkInk : Color.Black, darkGlyph ? 0.08f : 0.14f);
        using (var fillBrush = new LinearGradientBrush(circle, topColor, botColor, LinearGradientMode.Vertical))
            g.FillEllipse(fillBrush, circle);

        var rimColor = !isDark
            ? (darkGlyph ? NTheme.WithAlpha(NTheme.DarkInk, 68) : NTheme.WithAlpha(NTheme.Blend(badgeColor, Color.Black, 0.25f), 110))
            : (darkGlyph ? NTheme.WithAlpha(NTheme.DarkInk, 64) : NTheme.WithAlpha(Color.White, 48));
        using (var rimPen = new Pen(rimColor, Math.Max(1f, size * 0.03f)))
            g.DrawEllipse(rimPen, circle);

        float iconSz = size * 0.56f;
        var iconRect = new RectangleF(
            circle.X + (circle.Width - iconSz) / 2f,
            circle.Y + (circle.Height - iconSz) / 2f,
            iconSz,
            iconSz);
        // NVectorIcons.Draw scales stroke linearly by (iconRect / 18f), so pass unscaled base stroke 1.85f.
        NVectorIcons.Draw(g, iconKind, iconRect, iconFg, 1.85f);
    }

    private void ShowToast(string title, string subtitle, Color accent, NIconKind? icon = null)
    {
        if (IsDisposed) return;
        if (InvokeRequired)
        {
            try { BeginInvoke(new Action(() => ShowToast(title, subtitle, accent, icon))); }
            catch { }
            return;
        }

        var screen = Screen.FromPoint(Cursor.Position);
        float scale = DeviceDpi > 0 ? DeviceDpi / 96f : 1f;

        _bitmap?.Dispose();
        _bitmap = RenderToastBitmap(title, subtitle, accent, scale, icon);

        int x = screen.WorkingArea.Left + (screen.WorkingArea.Width - _bitmap.Width) / 2;
        int y = screen.WorkingArea.Bottom - _bitmap.Height - (int)Math.Round(42 * scale);
        _targetPos = new Point(x, y);
        _slidePx = (int)Math.Round(12 * scale);

        if (!IsHandleCreated) CreateHandle();
        _showing = true;
        _clock.Restart();

        PushLayered(_bitmap, _targetPos.X, _targetPos.Y + _slidePx, 10);
        ShowWindow(Handle, SW_SHOWNOACTIVATE);
        SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        _animTimer.Start();
    }

    private void OnAnimTick(object? sender, EventArgs e)
    {
        if (!_showing || _bitmap == null || IsDisposed)
        {
            _animTimer.Stop();
            return;
        }

        double ms = _clock.Elapsed.TotalMilliseconds;
        const double fadeIn = 150.0;
        const double hold = 1350.0;
        const double fadeOut = 220.0;

        byte alpha;
        int offsetY;

        if (ms < fadeIn)
        {
            double t = ms / fadeIn;
            double ease = 1 - Math.Pow(1 - t, 3);
            alpha = (byte)Math.Clamp((int)Math.Round(ease * 255), 0, 255);
            offsetY = (int)Math.Round(_slidePx * (1 - ease));
        }
        else if (ms < fadeIn + hold)
        {
            alpha = 255;
            offsetY = 0;
        }
        else if (ms < fadeIn + hold + fadeOut)
        {
            double t = (ms - fadeIn - hold) / fadeOut;
            alpha = (byte)Math.Clamp((int)Math.Round((1 - t) * 255), 0, 255);
            offsetY = (int)Math.Round(_slidePx * 0.4 * t);
        }
        else
        {
            _showing = false;
            _animTimer.Stop();
            ShowWindow(Handle, SW_HIDE);
            _bitmap?.Dispose();
            _bitmap = null;
            return;
        }

        PushLayered(_bitmap, _targetPos.X, _targetPos.Y + offsetY, alpha);
    }

    private void PushLayered(Bitmap bitmap, int x, int y, byte alpha)
    {
        int w = bitmap.Width;
        int h = bitmap.Height;

        var info = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = w,
                biHeight = -h,
                biPlanes = 1,
                biBitCount = 32
            }
        };

        IntPtr hBitmap = CreateDIBSection(IntPtr.Zero, ref info, 0, out IntPtr bits, IntPtr.Zero, 0);
        if (hBitmap == IntPtr.Zero || bits == IntPtr.Zero)
        {
            if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
            return;
        }

        IntPtr memDc = IntPtr.Zero;
        IntPtr oldObj = IntPtr.Zero;
        try
        {
            var data = bitmap.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
            try
            {
                int rowBytes = w * 4;
                unsafe
                {
                    byte* src = (byte*)data.Scan0;
                    byte* dst = (byte*)bits;
                    for (int r = 0; r < h; r++)
                        Buffer.MemoryCopy(src + (r * data.Stride), dst + (r * rowBytes), rowBytes, rowBytes);
                }
            }
            finally { bitmap.UnlockBits(data); }

            memDc = CreateCompatibleDC(IntPtr.Zero);
            if (memDc == IntPtr.Zero) return;
            oldObj = SelectObject(memDc, hBitmap);

            var dest = new POINT { X = x, Y = y };
            var size = new SIZE { CX = w, CY = h };
            var srcPt = new POINT { X = 0, Y = 0 };
            var blend = new BLENDFUNCTION
            {
                BlendOp = AC_SRC_OVER,
                SourceConstantAlpha = alpha,
                AlphaFormat = AC_SRC_ALPHA
            };

            UpdateLayeredWindow(Handle, IntPtr.Zero, ref dest, ref size, memDc, ref srcPt, 0, ref blend, ULW_ALPHA);
        }
        finally
        {
            if (memDc != IntPtr.Zero)
            {
                if (oldObj != IntPtr.Zero) SelectObject(memDc, oldObj);
                DeleteDC(memDc);
            }
            DeleteObject(hBitmap);
        }
    }

    protected override void OnPaintBackground(PaintEventArgs e) { }
    protected override void OnPaint(PaintEventArgs e) { }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _showing = false;
        _animTimer.Stop();
        base.OnFormClosed(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _showing = false;
            _animTimer.Stop();
            _animTimer.Dispose();
            _bitmap?.Dispose();
            _bitmap = null;
        }
        base.Dispose(disposing);
    }

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X; public int Y; }
    [StructLayout(LayoutKind.Sequential)] private struct SIZE { public int CX; public int CY; }
    [StructLayout(LayoutKind.Sequential)] private struct BLENDFUNCTION { public byte BlendOp; public byte BlendFlags; public byte SourceConstantAlpha; public byte AlphaFormat; }
    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public int biSize; public int biWidth; public int biHeight; public short biPlanes;
        public short biBitCount; public int biCompression; public int biSizeImage;
        public int biXPelsPerMeter; public int biYPelsPerMeter; public int biClrUsed; public int biClrImportant;
    }
    [StructLayout(LayoutKind.Sequential)] private struct BITMAPINFO { public BITMAPINFOHEADER bmiHeader; public int bmiColors; }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize,
        IntPtr hdcSrc, ref POINT pptSrc, int crKey, ref BLENDFUNCTION pblend, int dwFlags);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern bool DeleteObject(IntPtr hObject);
    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO pbmi, uint iUsage, out IntPtr ppvBits, IntPtr hSection, uint dwOffset);
}
