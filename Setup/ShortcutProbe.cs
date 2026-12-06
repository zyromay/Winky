using System;
using System.Runtime.InteropServices;
using System.Windows.Input;
using LucaUtils;

namespace WinkySetup;

// Checks live whether a shortcut is free: registers it for an instant and releases it right away.
internal static class ShortcutProbe
{
    internal const uint Alt = 1, Control = 2, Shift = 4;

    internal static bool IsFree(uint modifiers, uint key)
    {
        const int id = 0x5717;
        if (!RegisterHotKey(IntPtr.Zero, id, modifiers | 0x4000, key))
            return false;
        UnregisterHotKey(IntPtr.Zero, id);
        return true;
    }

    internal static uint ModifiersFrom(ModifierKeys keys) =>
        ((keys & ModifierKeys.Alt) != 0 ? Alt : 0) |
        ((keys & ModifierKeys.Control) != 0 ? Control : 0) |
        ((keys & ModifierKeys.Shift) != 0 ? Shift : 0);

    internal static bool IsModifierKey(Key key) => key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift
        or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin or Key.System;

    internal static OpeningShortcut Default => OpeningShortcut.Default;

    [DllImport("user32.dll")]
    private static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr window, int id);
}
