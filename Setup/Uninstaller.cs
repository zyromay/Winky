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

        string currentExe;
        using (var current = Process.GetCurrentProcess())
            currentExe = current.MainModule!.FileName;
        string folder = Path.GetDirectoryName(currentExe)!;
        if (!File.Exists(Path.Combine(folder, Installer.AppExe)))
            folder = Installer.InstalledFolder();
        folder = folder.TrimEnd('\\', '/');
        if (!quiet && MessageBox.Show(
                "Remove Winky from this PC?\n\nYour settings and styles stay in your user folder, in case you install it again.",
                "Uninstall Winky", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return 0;

        try
        {
            CleanOldCopies();
            string copy = Path.Combine(Path.GetTempPath(), "Winky-Uninstall-" + Guid.NewGuid().ToString("N") + ".exe");
            File.Copy(currentExe, copy);
            Process.Start(new ProcessStartInfo(copy, $"--remove \"{folder}\"" + (quiet ? " --quiet" : "")) { UseShellExecute = false })?.Dispose();
            return 0;
        }
        catch (Exception error)
        {
            Installer.Log(error);
            if (!quiet)
                MessageBox.Show("Could not start the uninstaller:\n" + error.Message, "Uninstall Winky", MessageBoxButton.OK, MessageBoxImage.Warning);
            return 1;
        }
    }

    private static void CleanOldCopies()
    {
        try
        {
            string temp = Path.GetTempPath();
            foreach (string file in Directory.EnumerateFiles(temp, "Winky-Uninstall-*.exe"))
                try { File.Delete(file); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static int Remove(string folder, bool quiet)
    {
        try
        {
            Thread.Sleep(600); // let the original uninstaller close
            folder = folder.TrimEnd('\\', '/');
            Installer.CloseWinky(folder);
            // Only a folder that really contains Winky is deleted; delete files before removing the registry entry
            // so a failed removal never leaves Winky orphaned outside Windows "Installed apps".
            if (Directory.Exists(folder) && File.Exists(Path.Combine(folder, Installer.AppExe)))
            {
                for (int attempt = 0; ; attempt++)
                {
                    try
                    {
                        foreach (string file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
                        {
                            var attr = File.GetAttributes(file);
                            if ((attr & FileAttributes.ReadOnly) != 0)
                                File.SetAttributes(file, attr & ~FileAttributes.ReadOnly);
                        }
                        Directory.Delete(folder, recursive: true);
                        break;
                    }
                    catch (Exception error) when ((error is IOException or UnauthorizedAccessException) && attempt < 6)
                    {
                        Thread.Sleep(500);
                    }
                }
            }
            // The registry is cleaned only if it points to this folder (not to another install).
            if (string.Equals(Path.GetFullPath(Installer.InstalledFolder()).TrimEnd('\\'), Path.GetFullPath(folder).TrimEnd('\\'),
                    StringComparison.OrdinalIgnoreCase))
                Installer.Unregister(folder);
            // Schedule this temporary uninstaller copy for deletion on reboot.
            using (var current = Process.GetCurrentProcess())
                MoveFileEx(current.MainModule!.FileName, null, 4); // MOVEFILE_DELAY_UNTIL_REBOOT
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

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern bool MoveFileEx(string existingFileName, string newFileName, int flags);
}
