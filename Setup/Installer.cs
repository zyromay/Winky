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

    private static bool AnyProcessRunning(string name)
    {
        var processes = Process.GetProcessesByName(name);
        try { return processes.Length > 0; }
        finally { foreach (var process in processes) process.Dispose(); }
    }

    internal static bool IsWinkyRunning() => AnyProcessRunning(ProcessName);

    // onlyIn: closes only processes started from that folder (uninstalling doesn't touch other copies).
    internal static void CloseWinky(string onlyIn = null)
    {
        string folderPrefix = onlyIn is null ? null : Path.GetFullPath(onlyIn).TrimEnd('\\') + "\\";
        string installPrefix = Path.GetFullPath(InstallFolder).TrimEnd('\\') + "\\";
        foreach (string name in new[] { ProcessName, "ffmpeg", "ffprobe", "yt-dlp" })
        {
            foreach (var process in Process.GetProcessesByName(name))
            {
                try
                {
                    string exe = process.MainModule?.FileName ?? "";
                    if (name == ProcessName)
                    {
                        if (folderPrefix is not null && !exe.StartsWith(folderPrefix, StringComparison.OrdinalIgnoreCase))
                            continue;
                    }
                    else
                    {
                        string requiredPrefix = folderPrefix ?? installPrefix;
                        if (!exe.StartsWith(requiredPrefix, StringComparison.OrdinalIgnoreCase))
                            continue;
                    }
                    process.Kill();
                    process.WaitForExit(8000);
                }
                catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                finally { process.Dispose(); }
            }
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
        // Stage Models\*.onnx to .tmp files first so paired 32-bit + shared-weight _fp16.onnx models are always swapped together.
        var stagedModels = new List<(string Temp, string Final)>();
        try
        {
            foreach (var entry in zip.Entries)
            {
                cancel.ThrowIfCancellationRequested();
                bool packed = entry.FullName.EndsWith(".dll.lzms", StringComparison.OrdinalIgnoreCase);
                string name = packed ? Path.ChangeExtension(entry.FullName, null) : entry.FullName;
                string path = Path.GetFullPath(Path.Combine(root, name));
                if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("The setup package contains an invalid path.");
                if (entry.Name.Length == 0)
                {
                    Directory.CreateDirectory(path);
                    continue;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                bool isModel = !packed && name.StartsWith("Models/", StringComparison.OrdinalIgnoreCase)
                    && name.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase);
                string target = isModel ? path + ".tmp" : path;
                for (int attempt = 0; ; attempt++)
                {
                    try
                    {
                        if (packed)
                        {
                            using var stream = entry.Open();
                            PackedLibrary.Extract(stream, target);
                        }
                        else entry.ExtractToFile(target, overwrite: true);
                        break;
                    }
                    catch (Exception error) when ((error is IOException or UnauthorizedAccessException) && attempt < 6)
                    {
                        // A file still locked by a Winky that just closed or antivirus: retry shortly while honoring cancel.
                        if (cancel.WaitHandle.WaitOne(400))
                            cancel.ThrowIfCancellationRequested();
                    }
                }
                if (isModel)
                    stagedModels.Add((target, path));
                done += entry.Length;
                progress.Report((double)done / total);
            }
            foreach (var (temp, finalPath) in stagedModels)
            {
                for (int attempt = 0; ; attempt++)
                {
                    try
                    {
                        if (File.Exists(finalPath))
                            File.Delete(finalPath);
                        File.Move(temp, finalPath);
                        break;
                    }
                    catch (Exception error) when ((error is IOException or UnauthorizedAccessException) && attempt < 6)
                    {
                        if (cancel.WaitHandle.WaitOne(400))
                            cancel.ThrowIfCancellationRequested();
                    }
                }
            }
        }
        finally
        {
            foreach (var (temp, _) in stagedModels)
                if (File.Exists(temp))
                    try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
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

    private const string ProtocolKey = @"Software\Classes\winky";
    private const string OpenCommand = @"shell\open\command";
    private static string ProtocolCommand(string folder) =>
        $"\"{Path.Combine(folder, AppExe)}\" --youtube \"%1\"";

    [System.Runtime.InteropServices.DllImport("shell32.dll")]
    private static extern void SHChangeNotify(uint eventId, uint flags, IntPtr item1, IntPtr item2);

    private static void RegisterProtocol(string folder)
    {
        using var key = Registry.CurrentUser.CreateSubKey(ProtocolKey);
        using var previous = key.OpenSubKey(OpenCommand);
        if (previous != null && !string.Equals(previous.GetValue("") as string, ProtocolCommand(folder), StringComparison.OrdinalIgnoreCase))
            return;
        key.SetValue("", "URL:Winky");
        key.SetValue("URL Protocol", "");
        using var command = key.CreateSubKey(OpenCommand);
        command.SetValue("", ProtocolCommand(folder));
        SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero); // SHCNE_ASSOCCHANGED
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

        RegisterProtocol(folder);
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

    // Quiet update: autostart, shortcuts and icons stay as the user left them; refresh the browser protocol and installed version.
    internal static void RefreshVersion(string folder)
    {
        RegisterProtocol(folder);
        long sizeKb = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Sum(file => new FileInfo(file).Length) / 1024;
        using var uninstall = Registry.CurrentUser.CreateSubKey(UninstallKey);
        uninstall.SetValue("DisplayVersion", Version);
        uninstall.SetValue("EstimatedSize", (int)Math.Min(int.MaxValue, sizeKb), RegistryValueKind.DWord);
    }

    private static void CreateLink(string link, string target, string folder)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        Type shellType = Type.GetTypeFromProgID("WScript.Shell")
            ?? throw new InvalidOperationException("Windows Script Host is unavailable.");
        dynamic shell = Activator.CreateInstance(shellType)!;
        dynamic shortcut = null;
        try
        {
            shortcut = shell.CreateShortcut(link);
            shortcut.TargetPath = target;
            shortcut.WorkingDirectory = folder;
            shortcut.IconLocation = target + ",0";
            shortcut.Description = "Photo and video tools, one shortcut away";
            shortcut.Save();
        }
        finally
        {
            if (shortcut is not null)
                System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shortcut);
            System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell);
        }
    }

    internal static void Unregister(string folder)
    {
        using (var run = Registry.CurrentUser.OpenSubKey(RunKey, writable: true))
            run?.DeleteValue("Winky", throwOnMissingValue: false);
        using (var command = Registry.CurrentUser.OpenSubKey(ProtocolKey + "\\" + OpenCommand))
            if (string.Equals(command?.GetValue("") as string, ProtocolCommand(folder), StringComparison.OrdinalIgnoreCase))
                Registry.CurrentUser.DeleteSubKeyTree(ProtocolKey, throwOnMissingSubKey: false);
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
    internal static string YtDlpSource { get; set; } = "https://github.com/yt-dlp/yt-dlp/releases/latest/download/";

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
                string expected = FirstHash(await GetString(http, FfmpegZip + ".sha256", cancel));
                string zipPath = Path.Combine(temp, "ffmpeg.zip");
                await Download(http, FfmpegZip, zipPath, "Downloading FFmpeg", 0, .85, progress, cancel);
                cancel.ThrowIfCancellationRequested();
                Verify(zipPath, expected);
                progress.Report(new ToolProgress("Unpacking FFmpeg", .87));
                using var zip = ZipFile.OpenRead(zipPath);
                foreach (string name in new[] { "ffmpeg.exe", "ffprobe.exe" })
                {
                    cancel.ThrowIfCancellationRequested();
                    var entry = zip.Entries.FirstOrDefault(item => item.FullName.EndsWith("/bin/" + name, StringComparison.OrdinalIgnoreCase))
                        ?? throw new IOException(name + " not found in the FFmpeg package.");
                    entry.ExtractToFile(Path.Combine(folder, name), overwrite: true);
                }
            }
            catch (Exception error) when (error is not OperationCanceledException && !cancel.IsCancellationRequested)
            {
                Log(error);
                failed.Add("FFmpeg");
            }
            cancel.ThrowIfCancellationRequested();

            try
            {
                string expected = await YtDlpHash(http, cancel);
                string target = Path.Combine(temp, "yt-dlp.exe");
                await Download(http, YtDlpSource + "yt-dlp.exe", target, "Downloading yt-dlp", .9, .1, progress, cancel);
                cancel.ThrowIfCancellationRequested();
                Verify(target, expected);
                File.Copy(target, Path.Combine(folder, "yt-dlp.exe"), overwrite: true);
            }
            catch (Exception error) when (error is not OperationCanceledException && !cancel.IsCancellationRequested)
            {
                Log(error);
                failed.Add("yt-dlp");
            }
            cancel.ThrowIfCancellationRequested();
            progress.Report(new ToolProgress("Video tools ready", 1));
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        return failed;
    }

    // Every install and update also brings the latest yt-dlp: sites change often and an old one stops working.
    // Only where it is already installed. Any problem leaves the one that is there and never stops the setup.
    internal static async Task RefreshYtDlp(string folder, IProgress<ToolProgress> progress, CancellationToken cancel)
    {
        string program = Path.Combine(folder, "yt-dlp.exe");
        if (!File.Exists(program))
            return;
        System.Net.ServicePointManager.SecurityProtocol |= System.Net.SecurityProtocolType.Tls12;
        string fresh = Path.Combine(folder, $".yt-dlp-{Guid.NewGuid():N}.exe");
        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("WinkySetup/" + Version);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        try
        {
            limit.CancelAfter(TimeSpan.FromSeconds(10));
            string expected = await YtDlpHash(http, limit.Token);
            if (await Task.Run(() => Hash(program)) == expected)
                return;
            // Winky stays closed meanwhile: on a slow connection it's better to go on with the old one.
            limit.CancelAfter(TimeSpan.FromSeconds(60));
            await Download(http, YtDlpSource + "yt-dlp.exe", fresh, "Updating yt-dlp", 0, 1, progress, limit.Token);
            await Task.Run(() =>
            {
                Verify(fresh, expected);
                if (!Starts(fresh))
                    throw new IOException("The new yt-dlp doesn't start on this PC.");
                for (int attempt = 0; ; attempt++)
                {
                    try
                    {
                        File.Replace(fresh, program, null);
                        break;
                    }
                    catch (Exception error) when ((error is IOException or UnauthorizedAccessException) && attempt < 6)
                    {
                        Thread.Sleep(400); // Antivirus reading the new file.
                    }
                }
            });
        }
        catch (Exception error) when (!cancel.IsCancellationRequested)
        {
            Log(error);
        }
        finally
        {
            try { File.Delete(fresh); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private static bool Starts(string program)
    {
        using var process = Process.Start(new ProcessStartInfo(program, "--version") { UseShellExecute = false, CreateNoWindow = true });
        if (process.WaitForExit(20000))
            return process.ExitCode == 0;
        try { process.Kill(); } catch (InvalidOperationException) { }
        return false;
    }

    private static async Task<string> YtDlpHash(HttpClient http, CancellationToken cancel)
    {
        string sums = await GetString(http, YtDlpSource + "SHA2-256SUMS", cancel);
        var line = Regex.Match(sums, @"^([0-9a-fA-F]{64})\s+\*?yt-dlp\.exe\s*$", RegexOptions.Multiline);
        return line.Success ? line.Groups[1].Value.ToUpperInvariant() : throw new IOException("No checksum for yt-dlp.exe.");
    }

    private static async Task<string> GetString(HttpClient http, string url, CancellationToken cancel)
    {
        using var response = await http.GetAsync(url, cancel);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync();
    }

    private static string FirstHash(string text)
    {
        var match = Regex.Match(text, "[0-9a-fA-F]{64}");
        return match.Success ? match.Value : throw new IOException("Checksum not found.");
    }

    private static string Hash(string file)
    {
        using var sha = SHA256.Create();
        using var stream = File.OpenRead(file);
        return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "");
    }

    private static void Verify(string file, string expected)
    {
        if (!Hash(file).Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new IOException("The download did not match its published checksum.");
    }

    private static async Task Download(HttpClient http, string url, string target, string label, double start, double span,
        IProgress<ToolProgress> progress, CancellationToken cancel)
    {
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancel);
        response.EnsureSuccessStatusCode();
        long? total = response.Content.Headers.ContentLength;
        using var input = await response.Content.ReadAsStreamAsync();
        // On .NET Framework 4.8 NetworkStream.ReadAsync ignores CancellationToken while blocked; closing response unblocks it.
        using var cancelRead = cancel.Register(response.Dispose);
        using var output = File.Create(target);
        var buffer = new byte[81920];
        long read = 0;
        int count;
        var clock = Stopwatch.StartNew();
        try
        {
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
        catch (Exception) when (cancel.IsCancellationRequested)
        {
            cancel.ThrowIfCancellationRequested();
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

    internal static bool PhotoshopRunning => AnyProcessRunning("Photoshop");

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

        // Extract into a staging folder first so a locked existing copy is never left half-deleted.
        string folderName = $"{PluginId}_{version}";
        string target = Path.Combine(ExternalPlugins, folderName);
        string staged = Path.Combine(ExternalPlugins, $"{folderName}.staging-{Guid.NewGuid():N}");
        Directory.CreateDirectory(ExternalPlugins);
        try
        {
            ZipFile.ExtractToDirectory(package, staged);
            if (Directory.Exists(target))
                Directory.Delete(target, recursive: true);
            Directory.Move(staged, target);
        }
        finally
        {
            if (Directory.Exists(staged))
                try { Directory.Delete(staged, recursive: true); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Log(error); }
        }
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
        try
        {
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
        finally
        {
            if (File.Exists(temporary))
                try { File.Delete(temporary); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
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
    internal static (uint Modifiers, uint Key, bool AltGr)? SavedShortcut()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        foreach (string folder in new[] { "Winky" })
        {
            try
            {
                string file = Path.Combine(local, folder, "theme.json");
                if (!File.Exists(file))
                    continue;
                using var reader = JsonReaderWriterFactory.CreateJsonReader(File.ReadAllBytes(file), XmlDictionaryReaderQuotas.Max);
                var binding = XElement.Load(reader).Element("Shortcut");
                if (uint.TryParse(binding?.Element("Modifiers")?.Value, out var modifiers) &&
                    uint.TryParse(binding?.Element("VirtualKey")?.Value, out var key))
                    return (modifiers, key, binding.Element("AltGr")?.Value == "true");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or XmlException or System.Runtime.Serialization.SerializationException) { }
        }
        return null;
    }
}
