#nullable enable
using System;
using System.Collections.Generic;
using System.Windows.Input;

namespace Winky;

internal sealed record OpeningShortcut(uint Modifiers, uint VirtualKey, bool AltGr = false)
{
    internal static readonly OpeningShortcut Default = new(6, 0x20);

    // Windows reports AltGr as Ctrl+Alt. Keep the physical key for display only.
    internal static OpeningShortcut Capture(Key key, ModifierKeys modifiers, bool rightAlt)
    {
        bool altGr = rightAlt && (modifiers & (ModifierKeys.Alt | ModifierKeys.Control)) ==
            (ModifierKeys.Alt | ModifierKeys.Control);
        return new OpeningShortcut((uint)modifiers, (uint)KeyInterop.VirtualKeyFromKey(key), altGr);
    }

    internal bool SameBinding(OpeningShortcut other) =>
        Modifiers == other.Modifiers && VirtualKey == other.VirtualKey;

    internal bool IsValid => (!AltGr || (Modifiers & 3) == 3) && VirtualKey <= 255 && (Modifiers & 7) != 0 && (Modifiers & ~7u) == 0 &&
        MainKeyAllowed(KeyInterop.KeyFromVirtualKey((int)VirtualKey));

    // A global shortcut never reaches the app below, so Shift with a typing key makes that character impossible to
    // write: Shift+C swallows every capital C and opens the palette instead. Allowed, but the user must know.
    internal string? TypingWarning
    {
        get
        {
            if (Modifiers != 4) return null;
            var key = KeyInterop.KeyFromVirtualKey((int)VirtualKey);
            if (key is >= Key.A and <= Key.Z) return $"You can't type a capital {key} while Winky is running. Add Ctrl or Alt.";
            bool types = key is Key.Space or >= Key.D0 and <= Key.D9 or >= Key.Oem1 and <= Key.OemBackslash;
            return types ? "You can't type this character while Winky is running. Add Ctrl or Alt." : null;
        }
    }

    // Screen selection inside the palette: a function key alone, or a combination that text fields don't need.
    internal static readonly OpeningShortcut DefaultScreenshot = new(0, 0x77);

    internal bool IsPaletteKey
    {
        get
        {
            var key = VirtualKey <= 255 ? KeyInterop.KeyFromVirtualKey((int)VirtualKey) : Key.None;
            if (AltGr || (Modifiers & ~7u) != 0 || !MainKeyAllowed(key)) return false;
            if (key is >= Key.F1 and <= Key.F24) return true;
            bool reserved = Modifiers == 2 && key is (Key.A or Key.C or Key.O or Key.V or Key.X or Key.Y or Key.Z);
            return (Modifiers & 3) != 0 && !reserved;
        }
    }

    internal static bool MainKeyAllowed(Key key) => key is
        >= Key.A and <= Key.Z or >= Key.D0 and <= Key.D9 or
        >= Key.F1 and <= Key.F24 and not Key.F12 or Key.Space or
        Key.Left or Key.Up or Key.Right or Key.Down or
        Key.Home or Key.End or Key.PageUp or Key.PageDown or
        Key.Insert or Key.Delete or >= Key.NumPad0 and <= Key.NumPad9 or
        >= Key.Oem1 and <= Key.OemBackslash and not Key.DeadCharProcessed;

    internal IEnumerable<string> Labels()
    {
        if (AltGr) yield return "AltGr";
        else if ((Modifiers & 2) != 0) yield return "Ctrl";
        if ((Modifiers & 4) != 0) yield return "Shift";
        if (!AltGr && (Modifiers & 1) != 0) yield return "Alt";
        var key = KeyInterop.KeyFromVirtualKey((int)VirtualKey);
        yield return key switch
        {
            Key.Space => "Space",
            >= Key.D0 and <= Key.D9 => (key - Key.D0).ToString(),
            _ => new KeyConverter().ConvertToString(key) ?? key.ToString()
        };
    }

    public override string ToString() => string.Join(" + ", Labels());
}
