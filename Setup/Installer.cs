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
using System.Runtime.Serialization.Json;
using System.Xml;
using System.Xml.Linq;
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

        // Models renamed or dropped in this version: an update over an older install leaves no stale model behind.
        var packaged = new HashSet<string>(zip.Entries.Select(entry => entry.FullName.Replace('/', '\\')), StringComparer.OrdinalIgnoreCase);
        string models = Path.Combine(root, "Models");
        if (Directory.Exists(models))
            foreach (string model in Directory.EnumerateFiles(models, "*.onnx"))
                if (!packaged.Contains(model.Substring(root.Length)))
                {
                    try { File.Delete(model); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Log(error); }
                }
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
        uninstall.SetValue("URLInfoAbout", "https://github.com/zyromay/Winky-Releases");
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
        RemovePhotoshopPlugin();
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

    // Photoshop loads the UXP plugins listed in %APPDATA%\Adobe\UXP\PluginsInfo\v1\PS.json from
    // %APPDATA%\Adobe\UXP\Plugins\External. Creative Cloud's installer (UPIA) writes exactly these two things, but it
    // refuses (-631) whenever the Creative Cloud app isn't signed in, so the setup writes them itself: no Creative Cloud needed.
    internal const string PluginId = "com.winky.photoshop";
    private const string PluginPackage = "Winky-Photoshop.ccx";
    private const string PluginChoice = "PhotoshopPlugin";

    private static string UxpFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Adobe", "UXP");
    private static string PluginList => Path.Combine(UxpFolder, "PluginsInfo", "v1", "PS.json");
    private static string ExternalPlugins => Path.Combine(UxpFolder, "Plugins", "External");

    internal static bool PhotoshopInstalled
    {
        get
        {
            try
            {
                string programs = Environment.GetEnvironmentVariable("ProgramW6432") ?? Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                string adobe = Path.Combine(programs, "Adobe");
                if (Directory.Exists(adobe) && Directory.EnumerateDirectories(adobe, "Adobe Photoshop*").Any())
                    return true;
                using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var key = machine.OpenSubKey(@"SOFTWARE\Adobe\Photoshop");
                return key is not null;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                return false;
            }
        }
    }

    internal static bool PhotoshopRunning => Process.GetProcessesByName("Photoshop").Length > 0;

    // The user's choice in the full setup; quiet updates follow it. Never asked (older installs) counts as yes.
    internal static bool PluginWanted
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(UninstallKey);
            return key?.GetValue(PluginChoice) is not int choice || choice != 0;
        }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(UninstallKey);
            key.SetValue(PluginChoice, value ? 1 : 0, RegistryValueKind.DWord);
        }
    }

    // Installs or updates the plugin from the .ccx next to Winky.exe. Photoshop picks it up at its next start.
    internal static void InstallPhotoshopPlugin(string folder)
    {
        string package = Path.Combine(folder, PluginPackage);
        if (!File.Exists(package))
            throw new FileNotFoundException($"{PluginPackage} is missing from the Winky folder.", package);
        XElement manifest;
        using (var zip = ZipFile.OpenRead(package))
        {
            var entry = zip.GetEntry("manifest.json") ?? throw new IOException("The Photoshop plugin has no manifest.");
            using var stream = new MemoryStream();
            using (var source = entry.Open())
                source.CopyTo(stream);
            manifest = ReadJson(stream.ToArray());
        }
        string version = manifest.Element("version")?.Value;
        if (version is null || !Regex.IsMatch(version, @"^\d+(\.\d+){0,3}$"))
            throw new IOException("The Photoshop plugin manifest has no valid version.");
        string name = manifest.Element("name")?.Value ?? "Winky";
        string minVersion = manifest.Element("host")?.Element("minVersion")?.Value ?? "25.0.0";

        // Fresh copy of this version (ExtractToDirectory refuses paths outside the target), then drop older versions.
        string folderName = $"{PluginId}_{version}";
        string target = Path.Combine(ExternalPlugins, folderName);
        if (Directory.Exists(target))
            Directory.Delete(target, recursive: true);
        Directory.CreateDirectory(ExternalPlugins);
        ZipFile.ExtractToDirectory(package, target);
        DeleteOldPluginFolders(keep: folderName);

        var list = ReadPluginList();
        static XElement Text(string key, string value) => new(key, new XAttribute("type", "string"), value);
        list.Element("plugins")!.Add(new XElement("item", new XAttribute("type", "object"),
            Text("hostMinVersion", minVersion),
            Text("name", name),
            Text("path", $"$localPlugins\\External\\{folderName}"),
            Text("pluginId", PluginId),
            Text("status", "enabled"),
            Text("type", "uxp"),
            Text("versionString", version)));
        WritePluginList(list);
    }

    // Uninstall: takes Winky out of Photoshop's list and deletes its files. Other plugins are left alone.
    internal static void RemovePhotoshopPlugin()
    {
        try
        {
            if (File.Exists(PluginList))
                WritePluginList(ReadPluginList());
            DeleteOldPluginFolders(keep: null);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or XmlException)
        {
            Log(error);
        }
    }

    // JSON as XML (the .NET Framework mapping: <root type="object">, arrays of <item>), so unknown fields round-trip untouched.
    private static XElement ReadJson(byte[] bytes)
    {
        using var reader = JsonReaderWriterFactory.CreateJsonReader(bytes, XmlDictionaryReaderQuotas.Max);
        return XElement.Load(reader);
    }

    // Photoshop's list without Winky's entries (the caller re-adds the current one when installing).
    private static XElement ReadPluginList()
    {
        XElement list = null;
        if (File.Exists(PluginList))
        {
            try { list = ReadJson(File.ReadAllBytes(PluginList)); }
            catch (XmlException error) { Log(error); } // unreadable: Photoshop rebuilds the rest when it starts
        }
        list ??= new XElement("root", new XAttribute("type", "object"));
        var plugins = list.Element("plugins");
        if (plugins is null || (string)plugins.Attribute("type") != "array")
        {
            plugins?.Remove();
            list.Add(plugins = new XElement("plugins", new XAttribute("type", "array")));
        }
        plugins.Elements().Where(item => item.Element("pluginId")?.Value == PluginId).Remove();
        return list;
    }

    private static void WritePluginList(XElement list)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(PluginList)!);
        string temporary = PluginList + ".winky-tmp";
        using (var file = File.Create(temporary))
        using (var writer = JsonReaderWriterFactory.CreateJsonWriter(file, new System.Text.UTF8Encoding(false), ownsStream: false))
        {
            list.WriteTo(writer);
            writer.Flush();
        }
        if (File.Exists(PluginList))
            File.Replace(temporary, PluginList, null);
        else
            File.Move(temporary, PluginList);
    }

    private static void DeleteOldPluginFolders(string keep)
    {
        if (!Directory.Exists(ExternalPlugins))
            return;
        foreach (string old in Directory.EnumerateDirectories(ExternalPlugins, PluginId + "_*"))
        {
            if (keep is not null && string.Equals(Path.GetFileName(old), keep, StringComparison.OrdinalIgnoreCase))
                continue;
            try { Directory.Delete(old, recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Log(error); }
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
