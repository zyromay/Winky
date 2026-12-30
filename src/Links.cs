using System.ComponentModel;
using System.Diagnostics;

namespace Winky;

// Pages opened from Settings and What's new, in the user's browser.
internal static class Links
{
    internal const string Discord = "https://discord.gg/vNf93RhwEU";
    internal const string Support = "https://ko-fi.com/winkyupscale";

    // False when Windows has no browser to open them with.
    internal static bool Open(string address)
    {
        try
        {
            Process.Start(new ProcessStartInfo(address) { UseShellExecute = true });
            return true;
        }
        catch (Win32Exception)
        {
            return false;
        }
    }
}
