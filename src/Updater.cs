using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Winky;

// Automatic updates from the GitHub releases: a check shortly after startup, then every few hours and after sleep.
// A newer release puts a dot on the update icon and is announced once; the setup is downloaded when the user clicks,
// checked against the release's SHA256SUMS.txt (no checksum, no update), and installed with a second click.
// What the update icon in the palette shows.
internal enum UpdateStage { None, Checking, UpToDate, Failed, Available, Downloading, Ready }

// When to look for updates: every three hours, sooner after a check that failed (5, 10, 20... minutes).
internal sealed class UpdateSchedule
{
    internal static readonly TimeSpan Regular = TimeSpan.FromHours(3), FirstRetry = TimeSpan.FromMinutes(5);
    private int failures;

    internal TimeSpan Next(bool reached)
    {
        failures = reached ? 0 : Math.Min(failures + 1, 10);
        var retry = failures == 0 ? Regular : FirstRetry * Math.Pow(2, failures - 1);
        return retry < Regular ? retry : Regular;
    }
}

// The last version announced by itself, kept on the PC so each one is announced once, not at every start.
internal static class UpdateNews
{
    internal static string File { get; set; } = AppPaths.LocalFile("announced.txt");
    private static string? announced;

    internal static bool IsNew(Version version)
    {
        try { announced ??= System.IO.File.ReadAllText(File).Trim(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return announced != version.ToString();
    }

    internal static void Told(Version version)
    {
        announced = version.ToString();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(File)!);
            System.IO.File.WriteAllText(File, announced);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}

internal static class Updater
{
    // Releases must be readable without signing in, so the updater reads from the public Winky repository.
    internal const string Repository = "zyromay/Winky";
    private static readonly HttpClient Http = CreateClient();

    // Where the latest release is read from. Tests point it at a local server to simulate an update without publishing one.
    internal static string Feed { get; set; } = $"https://api.github.com/repos/{Repository}/releases/latest";

    internal sealed record Update(Version Version, string Setup);
    // A newer release found online, not downloaded yet.
    internal sealed record Release(Version Version, string Name, string Url, string Sha256);
    // Reached = the feed answered. Newer = null when Winky is up to date.
    internal sealed record Check(bool Reached, Release? Newer);

    internal static Version Current =>
        Assembly.GetExecutingAssembly().GetName().Version is { } version ? new Version(version.Major, version.Minor, version.Build) : new Version(1, 0, 0);

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Winky-Updater", Current.ToString()));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }

    // Only reads the release: nothing is downloaded until the user asks for it.
    // Not reached: offline, private repository. A release without a matching checksum counts as no update.
    internal static async Task<Check> CheckAsync(CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var token = timeout.Token;
        try
        {
            using var response = await Http.GetAsync(Feed, token);
            if (!response.IsSuccessStatusCode)
                return new Check(false, null);
            using var release = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
            var root = release.RootElement;
            if (root.TryGetProperty("draft", out var draft) && draft.GetBoolean()
                || root.TryGetProperty("prerelease", out var pre) && pre.GetBoolean())
                return new Check(true, null);
            var match = Regex.Match(root.GetProperty("tag_name").GetString() ?? "", @"(\d+)\.(\d+)\.(\d+)");
            if (!match.Success
                || !int.TryParse(match.Groups[1].Value, out int major)
                || !int.TryParse(match.Groups[2].Value, out int minor)
                || !int.TryParse(match.Groups[3].Value, out int build))
                return new Check(true, null);
            var latest = new Version(major, minor, build);
            if (latest <= Current)
                return new Check(true, null);

            var assets = root.GetProperty("assets").EnumerateArray()
                .Select(asset => (Name: asset.GetProperty("name").GetString() ?? "", Url: asset.GetProperty("browser_download_url").GetString() ?? ""))
                .ToList();
            var setup = assets.FirstOrDefault(asset => Regex.IsMatch(asset.Name, @"^Winky-Setup-[\d.]+\.exe$", RegexOptions.IgnoreCase));
            var sums = assets.FirstOrDefault(asset => asset.Name.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase));
            if (string.IsNullOrEmpty(setup.Url) || string.IsNullOrEmpty(sums.Url)
                || !IsAllowedUrl(setup.Url) || !IsAllowedUrl(sums.Url))
                return new Check(true, null);

            string list = await Http.GetStringAsync(sums.Url, token);
            var expected = Regex.Match(list, @"(?im)^([0-9a-f]{64})\s+\*?" + Regex.Escape(setup.Name) + @"\s*$");
            return new Check(true, expected.Success ? new Release(latest, setup.Name, setup.Url, expected.Groups[1].Value) : null);
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or IOException
            or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            System.Diagnostics.Debug.WriteLine(error);
            return new Check(false, null);
        }
    }

    private static bool IsAllowedUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;
        if (uri.Scheme == Uri.UriSchemeHttps)
            return true;
        return uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback
            && Uri.TryCreate(Feed, UriKind.Absolute, out var feedUri) && feedUri.IsLoopback;
    }

    private static string UpdatesFolder => Path.Combine(AppPaths.Temp, "Updates");
    private static string Target(Release release) => Path.Combine(UpdatesFolder, release.Name);

    internal static void CleanOldDownloads(string? keepFile = null)
    {
        try
        {
            if (!Directory.Exists(UpdatesFolder))
                return;
            foreach (string file in Directory.EnumerateFiles(UpdatesFolder))
            {
                if (keepFile is not null && string.Equals(file, keepFile, StringComparison.OrdinalIgnoreCase))
                    continue;
                string name = Path.GetFileName(file);
                if (name.StartsWith("Winky-Setup-", StringComparison.OrdinalIgnoreCase))
                {
                    try { File.Delete(file); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    // The setup is already in the updates folder and matches the checksum (a download from an earlier session).
    internal static Update? Downloaded(Release release)
    {
        try
        {
            string target = Target(release);
            return File.Exists(target) && Matches(target, release.Sha256) ? new Update(release.Version, target) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // Downloads and verifies the setup; progress goes from 0 to 1. null: the download failed or the checksum didn't match.
    internal static async Task<Update?> DownloadAsync(Release release, IProgress<double>? progress, CancellationToken cancellationToken = default)
    {
        if (!IsAllowedUrl(release.Url))
            return null;
        string target = Target(release);
        string partial = target + ".part";
        try
        {
            Directory.CreateDirectory(UpdatesFolder);
            CleanOldDownloads(target);
            using (var headerTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                headerTimeout.CancelAfter(TimeSpan.FromSeconds(30));
                using var response = await Http.GetAsync(release.Url, HttpCompletionOption.ResponseHeadersRead, headerTimeout.Token);
                response.EnsureSuccessStatusCode();
                long total = response.Content.Headers.ContentLength ?? 0;
                await using var source = await response.Content.ReadAsStreamAsync(headerTimeout.Token);
                await using var file = File.Create(partial);
                var buffer = new byte[81920];
                long done = 0;
                int lastPercent = -1;
                while (true)
                {
                    using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    readTimeout.CancelAfter(TimeSpan.FromSeconds(30));
                    int read = await source.ReadAsync(buffer, readTimeout.Token);
                    if (read == 0)
                        break;
                    await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    done += read;
                    int percent = total > 0 ? Math.Clamp((int)(done * 100 / total), 0, 100) : 0;
                    if (percent != lastPercent)
                    {
                        lastPercent = percent;
                        progress?.Report(percent / 100.0);
                    }
                }
            }
            if (!await Task.Run(() => Matches(partial, release.Sha256), cancellationToken))
            {
                File.Delete(partial);
                return null;
            }
            File.Move(partial, target, true);
            return new Update(release.Version, target);
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine(error);
            try { File.Delete(partial); } catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
            return null;
        }
    }

    private static bool Matches(string file, string sha256)
    {
        using var stream = File.OpenRead(file);
        return Convert.ToHexString(SHA256.HashData(stream)).Equals(sha256, StringComparison.OrdinalIgnoreCase);
    }
}
