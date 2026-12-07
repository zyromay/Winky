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
                return key?.GetValue(Name) is string;
            }
            catch (Exception error) when (error is System.Security.SecurityException or UnauthorizedAccessException)
            {
                return false;
            }
        }
    }

    // Returns false if Windows refused the change.
    internal static bool Set(bool enabled)
    {
        if (enabled == IsEnabled)
            return true;
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (enabled)
                key.SetValue(Name, $"\"{Environment.ProcessPath}\" --background");
            else
                key.DeleteValue(Name, throwOnMissingValue: false);
            return true;
        }
        catch (Exception error) when (error is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }
}
