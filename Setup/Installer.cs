using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace WinkySetup;

// What the setup does on disk and in the registry, without UI. Everything for the current user (no administrator).
internal static class Installer
{
    internal const string AppExe = "Winky.exe";
    internal const string ProcessName = "Winky";
    internal const string UninstallExe = "Winky-Uninstall.exe";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Winky";

    internal static string Version =>
        Assembly.GetExecutingAssembly().GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{v.Build}" : "1.0.0";

    internal static string InstallFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Winky");

    internal static string StartMenuLink => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Winky.lnk");
    internal static string DesktopLink => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Winky.lnk");

    internal static bool HasPayload => Assembly.GetExecutingAssembly().GetManifestResourceNames().Contains("app.zip");

    internal static bool IsWinkyRunning() => Process.GetProcessesByName(ProcessName).Length > 0;

    // onlyIn: closes only the Winky started from that folder (uninstalling doesn't touch other copies).
    internal static void CloseWinky(string onlyIn = null)
    {
        foreach (var process in Process.GetProcessesByName(ProcessName))
        {
            try
            {
                if (onlyIn is not null && !(process.MainModule?.FileName ?? "").StartsWith(
                        Path.GetFullPath(onlyIn).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
                    continue;
                process.Kill();
                process.WaitForExit(8000);
            }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            finally { process.Dispose(); }
        }
    }

    // Extracts the app from the embedded package. progress: 0..1
    internal static void Extract(string folder, IProgress<double> progress, CancellationToken cancel)
    {
        string root = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        Directory.CreateDirectory(root);
        using var data = Assembly.GetExecutingAssembly().GetManifestResourceStream("app.zip")
            ?? throw new IOException("The setup package is incomplete. Download Winky-Setup.exe again.");
        using var zip = new ZipArchive(data, ZipArchiveMode.Read);
        long total = Math.Max(1, zip.Entries.Sum(entry => entry.Length)), done = 0;
        foreach (var entry in zip.Entries)
        {
            cancel.ThrowIfCancellationRequested();
            string path = Path.GetFullPath(Path.Combine(root, entry.FullName));
            if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                throw new IOException("The setup package contains an invalid path.");
            if (entry.Name.Length == 0)
            {
                Directory.CreateDirectory(path);
                continue;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    entry.ExtractToFile(path, overwrite: true);
                    break;
                }
                catch (IOException) when (attempt < 5)
                {
                    // A file still locked by a Winky that just closed: retry shortly.
                    Thread.Sleep(400);
                }
            }
            done += entry.Length;
            progress.Report((double)done / total);
        }
        if (!File.Exists(Path.Combine(root, AppExe)))
            throw new IOException($"{AppExe} is missing from the setup package.");
    }

    internal static void Register(string folder, bool startWithWindows, bool desktopIcon)
    {
        string exe = Path.Combine(folder, AppExe);
        using (var run = Registry.CurrentUser.CreateSubKey(RunKey))
        {
            if (startWithWindows)
                run.SetValue("Winky", $"\"{exe}\" --background");
            else
                run.DeleteValue("Winky", throwOnMissingValue: false);
        }

        CreateLink(StartMenuLink, exe, folder);
        if (desktopIcon)
            CreateLink(DesktopLink, exe, folder);
        else if (File.Exists(DesktopLink))
            File.Delete(DesktopLink);

        long sizeKb = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Sum(file => new FileInfo(file).Length) / 1024;
        using var uninstall = Registry.CurrentUser.CreateSubKey(UninstallKey);
        uninstall.SetValue("DisplayName", "Winky");
        uninstall.SetValue("DisplayVersion", Version);
        uninstall.SetValue("Publisher", "Winky");
        uninstall.SetValue("DisplayIcon", exe);
        uninstall.SetValue("InstallLocation", folder);
        uninstall.SetValue("UninstallString", $"\"{Path.Combine(folder, UninstallExe)}\"");
        uninstall.SetValue("QuietUninstallString", $"\"{Path.Combine(folder, UninstallExe)}\" --quiet");
        uninstall.SetValue("URLInfoAbout", "https://github.com/zyromay/Winky");
        uninstall.SetValue("NoModify", 1, RegistryValueKind.DWord);
        uninstall.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        uninstall.SetValue("EstimatedSize", (int)Math.Min(int.MaxValue, sizeKb), RegistryValueKind.DWord);
    }

    // Quiet update: autostart, shortcuts and icons stay as the user left them; only the version shown in Windows changes.
    internal static void RefreshVersion(string folder)
    {
        long sizeKb = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Sum(file => new FileInfo(file).Length) / 1024;
        using var uninstall = Registry.CurrentUser.CreateSubKey(UninstallKey);
        uninstall.SetValue("DisplayVersion", Version);
        uninstall.SetValue("EstimatedSize", (int)Math.Min(int.MaxValue, sizeKb), RegistryValueKind.DWord);
    }

    private static void CreateLink(string link, string target, string folder)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
        dynamic shortcut = shell.CreateShortcut(link);
        shortcut.TargetPath = target;
        shortcut.WorkingDirectory = folder;
        shortcut.IconLocation = target + ",0";
        shortcut.Description = "Photo and video tools, one shortcut away";
        shortcut.Save();
    }

    internal static void Unregister(string folder)
    {
        using (var run = Registry.CurrentUser.OpenSubKey(RunKey, writable: true))
            run?.DeleteValue("Winky", throwOnMissingValue: false);
        Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, throwOnMissingSubKey: false);
        foreach (string link in new[] { StartMenuLink, DesktopLink })
            if (File.Exists(link))
                File.Delete(link);
    }

    internal static string InstalledFolder()
    {
        using var key = Registry.CurrentUser.OpenSubKey(UninstallKey);
        return key?.GetValue("InstallLocation") as string ?? InstallFolder;
    }

    // ---- Video tools: FFmpeg (gyan.dev "essentials" build) and yt-dlp, verified against the published SHA-256. ----

    private const string FfmpegZip = "https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip";
    private const string YtDlp = "https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe";
    private const string YtDlpSums = "https://github.com/yt-dlp/yt-dlp/releases/latest/download/SHA2-256SUMS";

    internal sealed record ToolProgress(string Text, double Fraction);

    // Downloads into the app folder, where Winky looks first. Returns the tools that weren't installed.
    internal static async Task<List<string>> InstallVideoTools(string folder, IProgress<ToolProgress> progress, CancellationToken cancel)
    {
        System.Net.ServicePointManager.SecurityProtocol |= System.Net.SecurityProtocolType.Tls12;
        var failed = new List<string>();
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(20) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("WinkySetup/" + Version);
        string temp = Path.Combine(Path.GetTempPath(), "WinkySetup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            try
            {
                string expected = FirstHash(await http.GetStringAsync(FfmpegZip + ".sha256"));
                string zipPath = Path.Combine(temp, "ffmpeg.zip");
                await Download(http, FfmpegZip, zipPath, "Downloading FFmpeg", 0, .85, progress, cancel);
                Verify(zipPath, expected);
                progress.Report(new ToolProgress("Unpacking FFmpeg", .87));
                using var zip = ZipFile.OpenRead(zipPath);
                foreach (string name in new[] { "ffmpeg.exe", "ffprobe.exe" })
                {
                    var entry = zip.Entries.FirstOrDefault(item => item.FullName.EndsWith("/bin/" + name, StringComparison.OrdinalIgnoreCase))
                        ?? throw new IOException(name + " not found in the FFmpeg package.");
                    entry.ExtractToFile(Path.Combine(folder, name), overwrite: true);
                }
            }
            catch (Exception error) when (error is not OperationCanceledException || !cancel.IsCancellationRequested)
            {
                Log(error);
                failed.Add("FFmpeg");
            }

            try
            {
                string sums = await http.GetStringAsync(YtDlpSums);
                var line = Regex.Match(sums, @"^([0-9a-fA-F]{64})\s+\*?yt-dlp\.exe\s*$", RegexOptions.Multiline);
                if (!line.Success)
                    throw new IOException("No checksum for yt-dlp.exe.");
                string target = Path.Combine(temp, "yt-dlp.exe");
                await Download(http, YtDlp, target, "Downloading yt-dlp", .9, .1, progress, cancel);
                Verify(target, line.Groups[1].Value);
                File.Copy(target, Path.Combine(folder, "yt-dlp.exe"), overwrite: true);
            }
            catch (Exception error) when (error is not OperationCanceledException || !cancel.IsCancellationRequested)
            {
                Log(error);
                failed.Add("yt-dlp");
            }
            progress.Report(new ToolProgress("Video tools ready", 1));
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        return failed;
    }

    private static string FirstHash(string text)
    {
        var match = Regex.Match(text, "[0-9a-fA-F]{64}");
        return match.Success ? match.Value : throw new IOException("Checksum not found.");
    }

    private static void Verify(string file, string expected)
    {
        using var sha = SHA256.Create();
        using var stream = File.OpenRead(file);
        string actual = BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "");
        if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new IOException("The download did not match its published checksum.");
    }

    private static async Task Download(HttpClient http, string url, string target, string label, double start, double span,
        IProgress<ToolProgress> progress, CancellationToken cancel)
    {
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancel);
        response.EnsureSuccessStatusCode();
        long? total = response.Content.Headers.ContentLength;
        using var input = await response.Content.ReadAsStreamAsync();
        using var output = File.Create(target);
        var buffer = new byte[81920];
        long read = 0;
        int count;
        var clock = Stopwatch.StartNew();
        while ((count = await input.ReadAsync(buffer, 0, buffer.Length, cancel)) > 0)
        {
            await output.WriteAsync(buffer, 0, count, cancel);
            read += count;
            if (clock.ElapsedMilliseconds > 120)
            {
                clock.Restart();
                double part = total is long size && size > 0 ? (double)read / size : 0;
                string amount = total is long all ? $"{read / 1048576.0:0} of {all / 1048576.0:0} MB" : $"{read / 1048576.0:0} MB";
                progress.Report(new ToolProgress($"{label} · {amount}", start + span * part));
            }
        }
    }

    // ---- Photoshop plugin ----

    internal enum PluginResult { Installed, ConfirmInCreativeCloud, Failed }

    // Creative Cloud's plugin installer (UPIA). The setup may run as a 32-bit process: CommonProgramW6432 is the real folder.
    internal static string PluginInstaller
    {
        get
        {
            string common = Environment.GetEnvironmentVariable("CommonProgramW6432")
                ?? Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles);
            string path = Path.Combine(common, @"Adobe\Adobe Desktop Common\RemoteComponents\UPI\UnifiedPluginInstallerAgent\UnifiedPluginInstallerAgent.exe");
            return File.Exists(path) ? path : null;
        }
    }

    // Silent install works when the Creative Cloud app is signed in (otherwise UPIA answers -631).
    // If it doesn't, the plugin is opened as with a double-click: Creative Cloud shows its own install window.
    internal static async Task<PluginResult> InstallPhotoshopPlugin(string folder)
    {
        string plugin = Path.Combine(folder, "Winky-Photoshop.ccx");
        if (PluginInstaller is not string upia || !File.Exists(plugin))
            return PluginResult.Failed;
        try
        {
            string output = await Task.Run(() =>
            {
                var start = new ProcessStartInfo(upia, $"/install \"{plugin}\"")
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
                };
                using var process = Process.Start(start);
                var text = process.StandardOutput.ReadToEndAsync();
                if (!process.WaitForExit(90_000))
                {
                    try { process.Kill(); } catch (InvalidOperationException) { }
                    return "";
                }
                return text.Result;
            });
            if (Regex.IsMatch(output, @"success", RegexOptions.IgnoreCase) && !Regex.IsMatch(output, @"Failed to install"))
                return PluginResult.Installed;
            Log(new InvalidOperationException("Photoshop plugin: " + output.Trim()));
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Log(error);
        }
        try
        {
            Process.Start(new ProcessStartInfo(plugin) { UseShellExecute = true })?.Dispose();
            return PluginResult.ConfirmInCreativeCloud;
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Log(error);
            return PluginResult.Failed;
        }
    }

    internal static void Log(Exception error)
    {
        try
        {
            File.AppendAllText(Path.Combine(Path.GetTempPath(), "Winky-Setup.log"), $"{DateTime.Now:s} {error}{Environment.NewLine}");
        }
        catch (Exception) { }
    }

    // Shortcut already saved by Winky (theme.json), read without changing it: only used to suggest it in the setup.
    internal static (uint Modifiers, uint Key)? SavedShortcut()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        foreach (string folder in new[] { "Winky" })
        {
            try
            {
                string file = Path.Combine(local, folder, "theme.json");
                if (!File.Exists(file))
                    continue;
                var match = Regex.Match(File.ReadAllText(file),
                    "\"Shortcut\"\\s*:\\s*\\{\\s*\"Modifiers\"\\s*:\\s*(\\d+)\\s*,\\s*\"VirtualKey\"\\s*:\\s*(\\d+)");
                return match.Success ? (uint.Parse(match.Groups[1].Value), uint.Parse(match.Groups[2].Value)) : null;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or OverflowException) { }
        }
        return null;
    }
}
