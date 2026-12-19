using System;
using System.IO;
using Microsoft.Win32;

namespace Winky;

// "Start with Windows": the same Run entry the setup writes, so the two always agree.
internal static class Startup
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Name = "Winky";

    internal static bool IsEnabled
    {
        get
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunKey);
                return key?.GetValue(Name) is string value && !string.IsNullOrWhiteSpace(value);
            }
            catch (Exception error) when (error is System.Security.SecurityException or UnauthorizedAccessException or IOException)
            {
                return false;
            }
        }
    }

    // Returns false if Windows refused the change.
    internal static bool Set(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (key is null)
                return false;
            if (enabled)
            {
                string? exe = Environment.ProcessPath;
                if (string.IsNullOrEmpty(exe))
                    return false;
                string expected = $"\"{exe}\" --background";
                if (string.Equals(key.GetValue(Name) as string, expected, StringComparison.OrdinalIgnoreCase))
                    return true;
                key.SetValue(Name, expected);
            }
            else if (IsEnabled)
                key.DeleteValue(Name, throwOnMissingValue: false);
            return true;
        }
        catch (Exception error) when (error is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }
}
