using System;
using System.Globalization;

namespace Winky;

// Command-line options, used by the setup:
//   --background            start with Windows: only the tray icon, no palette
//   --tutorial              opens the palette with the tour (last setup page, or "Quick tour")
//   --shortcut=<mod>,<vk>   shortcut chosen in the setup (RegisterHotKey modifiers + virtual key)
//   --updated               started by a quiet update: only the tray icon and a short notice
internal sealed record StartupOptions(bool Background, bool Tutorial, OpeningShortcut? Shortcut, bool Updated = false)
{
    internal static StartupOptions Parse(string[] args)
    {
        bool background = false, tutorial = false, updated = false;
        OpeningShortcut? shortcut = null;
        foreach (string arg in args)
        {
            if (arg.Equals("--background", StringComparison.OrdinalIgnoreCase))
                background = true;
            else if (arg.Equals("--updated", StringComparison.OrdinalIgnoreCase))
                updated = background = true;
            else if (arg.Equals("--tutorial", StringComparison.OrdinalIgnoreCase))
                tutorial = true;
            else if (arg.StartsWith("--shortcut=", StringComparison.OrdinalIgnoreCase))
            {
                string[] parts = arg["--shortcut=".Length..].Split(',');
                if ((parts.Length == 2 || (parts.Length == 3 && parts[2] == "altgr")) &&
                    uint.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out uint modifiers) &&
                    uint.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out uint key))
                    shortcut = new OpeningShortcut(modifiers, key, parts.Length == 3);
            }
        }
        return new StartupOptions(background, tutorial, shortcut is { IsValid: true } ? shortcut : null, updated);
    }
}
