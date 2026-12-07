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

// Automatic updates from the GitHub releases: a check shortly after startup and then once a day.
// A newer release only shows a dot on the update icon; the setup is downloaded when the user clicks it,
// checked against the release's SHA256SUMS.txt (no checksum, no update), and installed with a second click.
// What the update icon in the palette shows.
internal enum UpdateStage { None, Checking, UpToDate, Failed, Available, Downloading, Ready }

internal static class Updater
{
    // Releases must be readable without signing in: while the repository is private, GitHub answers 404 and Winky stays quiet.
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
        try
        {
            using var response = await Http.GetAsync(Feed, cancellationToken);
            if (!response.IsSuccessStatusCode)
                return new Check(false, null);
            using var release = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            var root = release.RootElement;
            if (root.TryGetProperty("draft", out var draft) && draft.GetBoolean()
                || root.TryGetProperty("prerelease", out var pre) && pre.GetBoolean())
                return new Check(true, null);
            var match = Regex.Match(root.GetProperty("tag_name").GetString() ?? "", @"(\d+)\.(\d+)\.(\d+)");
            if (!match.Success)
                return new Check(true, null);
            var latest = new Version(int.Parse(match.Groups[1].Value), int.Parse(match.Groups[2].Value), int.Parse(match.Groups[3].Value));
            if (latest <= Current)
                return new Check(true, null);

            var assets = root.GetProperty("assets").EnumerateArray()
                .Select(asset => (Name: asset.GetProperty("name").GetString() ?? "", Url: asset.GetProperty("browser_download_url").GetString() ?? ""))
                .ToList();
            var setup = assets.FirstOrDefault(asset => Regex.IsMatch(asset.Name, @"^Winky-Setup-[\d.]+\.exe$", RegexOptions.IgnoreCase));
            var sums = assets.FirstOrDefault(asset => asset.Name.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase));
            if (setup.Url.Length == 0 || sums.Url.Length == 0)
                return new Check(true, null);

            string list = await Http.GetStringAsync(sums.Url, cancellationToken);
            var expected = Regex.Match(list, @"(?im)^([0-9a-f]{64})\s+\*?" + Regex.Escape(setup.Name) + @"\s*$");
            return new Check(true, expected.Success ? new Release(latest, setup.Name, setup.Url, expected.Groups[1].Value) : null);
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or IOException
            or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            System.Diagnostics.Debug.WriteLine(error);
            return new Check(false, null);
        }
    }

    private static string Target(Release release) => Path.Combine(AppPaths.Temp, "Updates", release.Name);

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
        string target = Target(release);
        string partial = target + ".part";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using (var response = await Http.GetAsync(release.Url, HttpCompletionOption.ResponseHeadersRead, cancellationToken))
            {
                response.EnsureSuccessStatusCode();
                long total = response.Content.Headers.ContentLength ?? 0;
                await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
                await using var file = File.Create(partial);
                var buffer = new byte[81920];
                long done = 0;
                int lastPercent = -1, read;
                while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    done += read;
                    int percent = total > 0 ? (int)(done * 100 / total) : 0;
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
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or IOException or UnauthorizedAccessException)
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
