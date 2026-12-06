using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;

namespace WinkySetup;

// Winky-Uninstall.exe: the same program without the package. An exe can't delete itself,
// so it copies itself to temp and restarts from there with --remove <folder>.
internal static class Uninstaller
{
    internal static int Run(string[] args)
    {
        bool quiet = args.Contains("--quiet");
        int remove = Array.IndexOf(args, "--remove");
        if (remove >= 0 && remove + 1 < args.Length)
            return Remove(args[remove + 1], quiet);

        string folder = Path.GetDirectoryName(Process.GetCurrentProcess().MainModule!.FileName)!;
        if (!File.Exists(Path.Combine(folder, Installer.AppExe)))
            folder = Installer.InstalledFolder();
        if (!quiet && MessageBox.Show(
                "Remove Winky from this PC?\n\nYour settings and styles stay in your user folder, in case you install it again.",
                "Uninstall Winky", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return 0;

        string copy = Path.Combine(Path.GetTempPath(), "Winky-Uninstall-" + Guid.NewGuid().ToString("N") + ".exe");
        File.Copy(Process.GetCurrentProcess().MainModule!.FileName, copy);
        Process.Start(new ProcessStartInfo(copy, $"--remove \"{folder}\"" + (quiet ? " --quiet" : "")) { UseShellExecute = false });
        return 0;
    }

    private static int Remove(string folder, bool quiet)
    {
        try
        {
            Thread.Sleep(600); // let the original uninstaller close
            Installer.CloseWinky(folder);
            // The registry is cleaned only if it points to this folder (not to another install).
            if (string.Equals(Path.GetFullPath(Installer.InstalledFolder()).TrimEnd('\\'), Path.GetFullPath(folder).TrimEnd('\\'),
                    StringComparison.OrdinalIgnoreCase))
                Installer.Unregister(folder);
            // Only a folder that really contains Winky is deleted.
            if (Directory.Exists(folder) && File.Exists(Path.Combine(folder, Installer.AppExe)))
            {
                for (int attempt = 0; ; attempt++)
                {
                    try
                    {
                        Directory.Delete(folder, recursive: true);
                        break;
                    }
                    catch (Exception error) when ((error is IOException or UnauthorizedAccessException) && attempt < 6)
                    {
                        Thread.Sleep(500);
                    }
                }
            }
            if (!quiet)
                MessageBox.Show("Winky was removed.", "Uninstall Winky", MessageBoxButton.OK, MessageBoxImage.Information);
            return 0;
        }
        catch (Exception error)
        {
            Installer.Log(error);
            if (!quiet)
                MessageBox.Show("Some files couldn't be removed:\n" + error.Message, "Uninstall Winky", MessageBoxButton.OK, MessageBoxImage.Warning);
            return 1;
        }
    }
}
