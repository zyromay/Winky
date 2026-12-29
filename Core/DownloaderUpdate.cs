using System;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Winky;

// Keeps yt-dlp current: sites change often and only its latest version follows them. Winky's own updates don't touch it.
// Same source and check as the setup: the official release, accepted only if its SHA-256 matches the published one.
internal static class DownloaderUpdate
{
    internal static string Source { get; set; } = "https://github.com/yt-dlp/yt-dlp/releases/latest/download/";
    internal static string Folder { get; set; } = AppContext.BaseDirectory;
    internal static string Stamp { get; set; } = AppPaths.LocalFile("yt-dlp-check.txt");

    private static readonly TimeSpan Regular = TimeSpan.FromDays(1), AfterFailure = TimeSpan.FromMinutes(10);
    private static readonly Lazy<HttpClient> Http = new(() => new HttpClient { Timeout = Timeout.InfiniteTimeSpan });
    private static readonly SemaphoreSlim Checking = new(1);

    // Held while yt-dlp runs: the program is never replaced under a download.
    internal static readonly SemaphoreSlim InUse = new(1);

    // Only the copy the setup put next to Winky. One from WinGet, Homebrew or PATH belongs to whoever installed it.
    private static string? Own()
    {
        if (!OperatingSystem.IsWindows())
            return null;
        string own = Path.Combine(Folder, "yt-dlp.exe");
        return string.Equals(ExternalTools.Find("yt-dlp.exe"), own, StringComparison.OrdinalIgnoreCase) ? own : null;
    }

    // After a download, at most once a day, in the background.
    public static void CheckLater() => _ = Task.Run(() => TryAsync(Regular, CancellationToken.None));

    // After a failed download. True if there is a new version, so trying again makes sense.
    public static Task<bool> TryNowAsync(CancellationToken cancellationToken) => TryAsync(AfterFailure, cancellationToken);

    private static async Task<bool> TryAsync(TimeSpan every, CancellationToken cancellationToken)
    {
        if (Own() is not string program)
            return false;
        await Checking.WaitAsync(cancellationToken).ConfigureAwait(false);
        string? fresh = null;
        try
        {
            if (!Due(every))
                return false;
            string sums;
            using (var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                limit.CancelAfter(TimeSpan.FromSeconds(10));
                sums = await Http.Value.GetStringAsync(Source + "SHA2-256SUMS", limit.Token).ConfigureAwait(false);
            }
            var line = Regex.Match(sums, @"^([0-9a-fA-F]{64})\s+\*?yt-dlp\.exe\s*$", RegexOptions.Multiline);
            if (!line.Success)
                return false;
            string wanted = line.Groups[1].Value;
            if (Matches(program, wanted))
            {
                Remember();
                return false;
            }

            fresh = Path.Combine(Folder, $".yt-dlp-{Guid.NewGuid():N}.exe");
            Unfinished.Add(fresh);
            using (var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                limit.CancelAfter(TimeSpan.FromMinutes(3));
                using var response = await Http.Value.GetAsync(Source + "yt-dlp.exe", HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                await using var file = new FileStream(fresh, FileMode.CreateNew);
                await response.Content.CopyToAsync(file, limit.Token).ConfigureAwait(false);
            }
            if (!Matches(fresh, wanted))
                return false;
            // It must also start on this PC before it takes the place of one that works.
            var (code, _, _) = await ExternalTools.Run(fresh, new[] { "--version" }, cancellationToken, killTree: true).ConfigureAwait(false);
            if (code != 0)
                return false;

            await InUse.WaitAsync(cancellationToken).ConfigureAwait(false);
            try { await ReplaceAsync(fresh, program, cancellationToken).ConfigureAwait(false); }
            finally { InUse.Release(); }
            Remember();
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        // No connection, no space, folder not writable: the version already there keeps working.
        catch (Exception error) when (error is HttpRequestException or IOException or UnauthorizedAccessException
            or OperationCanceledException or ConversionException)
        {
            System.Diagnostics.Debug.WriteLine(error);
            return false;
        }
        finally
        {
            if (fresh is not null)
            {
                ExternalTools.Delete(fresh);
                Unfinished.Remove(fresh);
            }
            Checking.Release();
        }
    }

    // A program that has just ended, or the antivirus reading the new one, may hold the file for a moment.
    private static async Task ReplaceAsync(string fresh, string program, CancellationToken cancellationToken)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(fresh, program, overwrite: true);
                return;
            }
            catch (Exception error) when (attempt < 6 && (error is IOException or UnauthorizedAccessException))
            {
                await Task.Delay(200 * attempt, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static bool Matches(string file, string wanted)
    {
        using var stream = File.OpenRead(file);
        return Convert.ToHexString(SHA256.HashData(stream)).Equals(wanted, StringComparison.OrdinalIgnoreCase);
    }

    // The date of the file is the last completed check. One in the future (clock moved back) counts as none.
    private static bool Due(TimeSpan every)
    {
        var since = DateTime.UtcNow - File.GetLastWriteTimeUtc(Stamp);
        return since >= every || since < TimeSpan.Zero;
    }

    private static void Remember()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Stamp)!);
        File.WriteAllText(Stamp, "");
        File.SetLastWriteTimeUtc(Stamp, DateTime.UtcNow);
    }
}