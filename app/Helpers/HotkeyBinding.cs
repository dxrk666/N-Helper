using System;
using System.Windows.Forms;

namespace NHelper.Helpers;

/// <summary>
/// Single source of truth for the "modifiers|virtualKey" hotkey format stored in the registry.
/// Pure WinForms implementation with no WPF KeyInterop dependency.
/// </summary>
public static class HotkeyBinding
{
    public const uint ModAlt = 0x0001;
    public const uint ModControl = 0x0002;
    public const uint ModShift = 0x0004;
    public const uint ModWin = 0x0008;

    public static string Create(uint modifiers, uint virtualKey) => $"{modifiers}|{virtualKey}";

    public static bool TryParse(string? value, out uint modifiers, out uint virtualKey)
    {
        modifiers = 0;
        virtualKey = 0;

        if (string.IsNullOrWhiteSpace(value)) return false;

        var parts = value.Split('|');
        if (parts.Length != 2) return false;

        return uint.TryParse(parts[0], out modifiers) &&
               uint.TryParse(parts[1], out virtualKey) &&
               virtualKey > 0;
    }

    public static string Format(string? value) => Format(value, "None");

    public static string Format(string? value, string? noneLabel)
    {
        var fallback = string.IsNullOrWhiteSpace(noneLabel) ? "None" : noneLabel;
        if (!TryParse(value, out var modifiers, out var virtualKey)) return fallback;

        var label = string.Empty;
        if ((modifiers & ModControl) != 0) label += "Ctrl + ";
        if ((modifiers & ModShift) != 0) label += "Shift + ";
        if ((modifiers & ModAlt) != 0) label += "Alt + ";
        if ((modifiers & ModWin) != 0) label += "Win + ";

        var keyName = FormatVirtualKey(virtualKey);
        return string.IsNullOrEmpty(keyName) ? fallback : label + keyName;
    }

    public static string FormatVirtualKey(uint virtualKey)
    {
        var key = (Keys)virtualKey;
        if (key == Keys.None) return string.Empty;

        return key switch
        {
            >= Keys.D0 and <= Keys.D9 => ((char)('0' + (key - Keys.D0))).ToString(),
            Keys.Oemtilde => "`",
            Keys.OemMinus => "-",
            Keys.Oemplus => "=",
            Keys.OemOpenBrackets => "[",
            Keys.OemCloseBrackets => "]",
            Keys.OemPipe => "\\",
            Keys.OemSemicolon => ";",
            Keys.OemQuotes => "'",
            Keys.Oemcomma => ",",
            Keys.OemPeriod => ".",
            Keys.OemQuestion => "/",
            Keys.Back => "Backspace",
            Keys.Return => "Enter",
            Keys.Escape => "Esc",
            Keys.Next => "PageDown",
            Keys.Prior => "PageUp",
            _ => key.ToString()
        };
    }

    public static uint ModifiersFromKeys(Keys modifiers)
    {
        uint mod = 0;
        if (modifiers.HasFlag(Keys.Control)) mod |= ModControl;
        if (modifiers.HasFlag(Keys.Shift)) mod |= ModShift;
        if (modifiers.HasFlag(Keys.Alt)) mod |= ModAlt;
        return mod;
    }

    public static bool IsModifierKey(Keys keyCode) =>
        keyCode is Keys.ControlKey or Keys.LControlKey or Keys.RControlKey
            or Keys.ShiftKey or Keys.LShiftKey or Keys.RShiftKey
            or Keys.Menu or Keys.LMenu or Keys.RMenu
            or Keys.LWin or Keys.RWin;
}
