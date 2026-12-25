using System;
using System.Runtime.InteropServices;
using NHelper.Managers;

namespace NHelper.Managers.Lighting;

internal static class ScreenColorCapture
{
    internal const int Columns = 64;
    internal const int Rows = 36;
    private const int ZoneCount = AcerKeyboard.DefaultZoneCount;

    /// <summary>Four equal screen columns, left to right, as zone colours.</summary>
    internal static void ReadZones(byte[] bgra, KeyboardColor[] zones, float saturation)
        => ReadZones(bgra, Columns, Rows, zones, saturation);

    internal static void ReadZones(byte[] bgra, int columns, int rows, KeyboardColor[] zones, float saturation)
    {
        if (zones.Length < ZoneCount || columns < ZoneCount || rows <= 0 || bgra.Length < columns * rows * 4) return;

        var zoneWidth = columns / ZoneCount;

        for (var zone = 0; zone < ZoneCount; zone++)
        {
            long red = 0, green = 0, blue = 0;
            var count = 0;

            for (var y = 0; y < rows; y++)
            {
                var row = y * columns * 4;
                for (var x = zone * zoneWidth; x < (zone + 1) * zoneWidth; x++)
                {
                    var i = row + x * 4;
                    blue += bgra[i];
                    green += bgra[i + 1];
                    red += bgra[i + 2];
                    count++;
                }
            }

            zones[zone] = Saturate(new KeyboardColor(
                (byte)(red / count), (byte)(green / count), (byte)(blue / count)), saturation);
        }
    }

    internal static KeyboardColor Average(byte[] bgra, float saturation)
    {
        long red = 0, green = 0, blue = 0;
        var count = bgra.Length / 4;
        if (count == 0) return KeyboardColor.White;

        for (var i = 0; i + 3 < bgra.Length; i += 4)
        {
            blue += bgra[i];
            green += bgra[i + 1];
            red += bgra[i + 2];
        }

        return Saturate(new KeyboardColor(
            (byte)(red / count), (byte)(green / count), (byte)(blue / count)), saturation);
    }

    /// <summary>
    /// Software saturation around luminance: 0 is grey, 1 unchanged, 2 twice as saturated. The LEDs
    /// have no saturation control; this changes the RGB values sent to them.
    /// </summary>
    internal static KeyboardColor Saturate(KeyboardColor color, float factor)
    {
        if (Math.Abs(factor - 1f) < 0.001f) return color;

        var luma = 0.299f * color.R + 0.587f * color.G + 0.114f * color.B;
        byte Mix(byte channel) => (byte)Math.Clamp(luma + (channel - luma) * factor, 0, 255);

        return new KeyboardColor(Mix(color.R), Mix(color.G), Mix(color.B));
    }
}

/// <summary>
/// StretchBlt straight from the screen into a tiny 32-bit DIB. Scaling during the copy keeps a
/// 1920x1080 desktop from being copied and then shrunk every frame.
/// </summary>
internal sealed class ScreenCapture : IDisposable
{
    private readonly int _width;
    private readonly int _height;
    private readonly byte[] _buffer;
    private IntPtr _dc;
    private IntPtr _bitmap;
    private IntPtr _previous;
    private IntPtr _bits;
    private bool _failed;

    public ScreenCapture(int width, int height)
    {
        _width = width;
        _height = height;
        _buffer = new byte[width * height * 4];

        var info = new BitmapInfo
        {
            Header = new BitmapInfoHeader
            {
                Size = Marshal.SizeOf<BitmapInfoHeader>(),
                Width = width,
                Height = -height,
                Planes = 1,
                BitCount = 32,
                Compression = 0,
                SizeImage = width * height * 4
            }
        };

        _dc = CreateCompatibleDC(IntPtr.Zero);
        if (_dc == IntPtr.Zero)
        {
            _failed = true;
            return;
        }

        _bitmap = CreateDIBSection(_dc, ref info, 0, out _bits, IntPtr.Zero, 0);
        if (_bitmap == IntPtr.Zero || _bits == IntPtr.Zero)
        {
            _failed = true;
            return;
        }

        _previous = SelectObject(_dc, _bitmap);
        SetStretchBltMode(_dc, HalfTone);
        SetBrushOrgEx(_dc, 0, 0, IntPtr.Zero);
    }

    public bool TryCapture(out byte[] pixels)
    {
        pixels = _buffer;
        if (_failed) return false;

        var screen = GetDC(IntPtr.Zero);
        if (screen == IntPtr.Zero) return false;

        try
        {
            var width = GetSystemMetrics(ScreenWidth);
            var height = GetSystemMetrics(ScreenHeight);
            if (width <= 0 || height <= 0) return false;

            if (!StretchBlt(_dc, 0, 0, _width, _height,
                    screen, 0, 0, width, height, SourceCopy))
                return false;

            Marshal.Copy(_bits, _buffer, 0, _buffer.Length);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            ReleaseDC(IntPtr.Zero, screen);
        }
    }

    public void Dispose()
    {
        if (_dc == IntPtr.Zero) return;

        if (_previous != IntPtr.Zero) SelectObject(_dc, _previous);
        if (_bitmap != IntPtr.Zero) DeleteObject(_bitmap);
        DeleteDC(_dc);
        _dc = IntPtr.Zero;
        _bitmap = IntPtr.Zero;
        _bits = IntPtr.Zero;
    }

    private const int ScreenWidth = 0;
    private const int ScreenHeight = 1;
    private const int HalfTone = 4;
    private const uint SourceCopy = 0x00CC0020;

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public int Size;
        public int Width;
        public int Height;
        public short Planes;
        public short BitCount;
        public int Compression;
        public int SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public int ColorsUsed;
        public int ColorsImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public BitmapInfoHeader Header;
        public uint Color;
    }

    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr window);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr window, IntPtr dc);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(
        IntPtr dc, ref BitmapInfo info, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")]
    private static extern bool StretchBlt(
        IntPtr destination, int x, int y, int width, int height,
        IntPtr source, int sourceX, int sourceY, int sourceWidth, int sourceHeight, uint rop);
    [DllImport("gdi32.dll")] private static extern int SetStretchBltMode(IntPtr dc, int mode);
    [DllImport("gdi32.dll")] private static extern bool SetBrushOrgEx(IntPtr dc, int x, int y, IntPtr previous);
}
