using System.Windows.Forms;

namespace NHelper.Ui.Controls;

/// <summary>
/// Double-buffered container <see cref="Panel"/> to eliminate background-erase flicker
/// during child updates and layout changes.
/// </summary>
public sealed class NBufferedPanel : Panel
{
    public NBufferedPanel()
    {
        DoubleBuffered = true;
        SetStyle(
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer,
            true);
        UpdateStyles();
    }
}

/// <summary>
/// Double-buffered <see cref="TableLayoutPanel"/> to eliminate flicker in dynamic tile grids.
/// </summary>
public sealed class NBufferedTableLayoutPanel : TableLayoutPanel
{
    public NBufferedTableLayoutPanel()
    {
        DoubleBuffered = true;
        SetStyle(
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer,
            true);
        UpdateStyles();
    }
}
