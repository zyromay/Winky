using System;
using System.Collections.Generic;
using System.Windows.Input;

namespace LucaUtils;

internal sealed record OpeningShortcut(uint Modifiers, uint VirtualKey)
{
    internal static readonly OpeningShortcut Default = new(6, 0x20);

    internal bool IsValid => (Modifiers & 7) != 0 && (Modifiers & ~7u) == 0 &&
        MainKeyAllowed(KeyInterop.KeyFromVirtualKey((int)VirtualKey));

    internal static bool MainKeyAllowed(Key key) => key is
        >= Key.A and <= Key.Z or >= Key.D0 and <= Key.D9 or
        >= Key.F1 and <= Key.F24 and not Key.F12 or Key.Space or
        Key.Left or Key.Up or Key.Right or Key.Down or
        Key.Home or Key.End or Key.PageUp or Key.PageDown or
        Key.Insert or Key.Delete or >= Key.NumPad0 and <= Key.NumPad9 or
        >= Key.Oem1 and <= Key.OemBackslash and not Key.DeadCharProcessed;

    internal IEnumerable<string> Labels()
    {
        if ((Modifiers & 2) != 0) yield return "Ctrl";
        if ((Modifiers & 4) != 0) yield return "Shift";
        if ((Modifiers & 1) != 0) yield return "Alt";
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
