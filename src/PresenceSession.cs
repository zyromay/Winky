using System;
using System.Globalization;
using System.IO;

namespace Winky;

// The presence code is random and short lived. If Winky is closed and reopened while the server still counts
// the previous code, the same one is used again, so one person is not counted twice.
internal static class PresenceSession
{
    // Same lifetime as the server: after this the old code has expired and a new random one is made.
    internal static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(90);

    internal static string Resume(string file, DateTime now)
    {
        try
        {
            var age = now - File.GetLastWriteTimeUtc(file);
            if (File.Exists(file) && age >= TimeSpan.Zero && age < Lifetime
                && Guid.TryParseExact(File.ReadAllText(file).Trim(), "N", out var previous))
                return previous.ToString("N", CultureInfo.InvariantCulture);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return Guid.NewGuid().ToString("N");
    }

    // Called after each successful renewal: the file's time says until when the server still knows the code.
    internal static void Keep(string file, string session)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, session);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
