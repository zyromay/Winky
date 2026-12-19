using System;
using System.Text.RegularExpressions;

namespace Winky;

// Only a single, case-sensitive video ID can cross the browser/app boundary.
internal static class YouTubeLink
{
    internal static string? Parse(string[] args)
    {
        if (args is not ["--youtube", var uri] || uri.Length > 32) return null;
        var match = Regex.Match(uri, @"\Awinky://youtube/([A-Za-z0-9_-]{11})/?\z");
        return match.Success ? match.Groups[1].Value : null;
    }

    // Winky is x64. Send the 11 ASCII bytes inline in one window message,
    // avoiding pointers, shared files and any use of the user's clipboard.
    internal static nint Pack(ReadOnlySpan<char> chars)
    {
        nint value = 0;
        foreach (char c in chars) value = (value << 8) | c;
        return value;
    }

    internal static string? Unpack(nint first, nint second)
    {
        if (first >> 48 != 0 || second >> 40 != 0) return null;
        Span<char> id = stackalloc char[11];
        for (int i = 10; i >= 0; i--)
        {
            ref nint part = ref (i < 6 ? ref first : ref second);
            char c = (char)(part & 255);
            if (!char.IsAsciiLetterOrDigit(c) && c != '-' && c != '_') return null;
            id[i] = c;
            part >>= 8;
        }
        return new string(id);
    }
}
