using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Winky;

internal static class LinkDownloader
{
    private const string ProgressPrefix = "WINKYPROGRESS:";

    internal static bool IsWebLink(Uri? link) =>
        link is { IsAbsoluteUri: true, Scheme: "http" or "https", Host.Length: > 0, UserInfo.Length: 0 };

    internal static string DownloaderSetup => ExternalTools.DownloaderSetup;

    internal static string? SetupMessage
    {
        get
        {
            string? downloader = ExternalTools.Find("yt-dlp.exe") is null ? DownloaderSetup : null;
            string? ffmpeg = ExternalTools.VideoSetupMessage;
            return downloader is null ? ffmpeg : ffmpeg is null ? downloader : $"{downloader}\n{ffmpeg}";
        }
    }

    internal static string SuggestedSource(Uri link)
    {
        string downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        if (!Directory.Exists(downloads))
            downloads = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        return Path.Combine(downloads, $"Download-{link.IdnHost.Trim('[', ']').Replace(':', '-').Replace('.', '-')}");
    }

    internal static async Task<string> DownloadAsync(Uri link, string format, string destination,
        IProgress<int>? progress, CancellationToken cancellationToken, IProgress<string>? status = null)
    {
        if (!IsWebLink(link) || format is not ("mp4" or "mp3"))
            throw new ConversionException("Paste a web link and choose MP4 or MP3.");
        if (!string.Equals(Path.GetExtension(destination), "." + format, StringComparison.OrdinalIgnoreCase))
            throw new ConversionException($"Use the .{format} extension for this format.");
        cancellationToken.ThrowIfCancellationRequested();

        string downloader = ExternalTools.Find("yt-dlp.exe") ??
            throw new ConversionException(DownloaderSetup);
        string ffmpeg = ExternalTools.Find("ffmpeg.exe") ??
            throw new ConversionException("FFmpeg is required. " + ExternalTools.FfmpegSetup);
        string ffprobe = ExternalTools.Find("ffprobe.exe") ??
            throw new ConversionException("The FFmpeg installation must include ffprobe.");

        string? staging = null;
        try
        {
            string fullDestination = Path.GetFullPath(destination);
            string? parent = Path.GetDirectoryName(fullDestination);
            if (string.IsNullOrEmpty(parent) || Directory.Exists(fullDestination))
                throw new ConversionException("Choose a valid destination file.");
            staging = Path.Combine(parent, ".winky-download-" + Guid.NewGuid().ToString("N"));
            Unfinished.Add(staging);
            Directory.CreateDirectory(staging);
            var arguments = new List<string>
            {
                "--ignore-config", "--no-playlist", "--playlist-items", "1", "--no-simulate",
                "--newline", "--color", "never", "--progress", "--progress-template",
                "download:" + ProgressPrefix + "%(info.vcodec)s|%(info.acodec)s|%(progress._percent_str)s",
                "--ffmpeg-location", ffmpeg, "-o", Path.Combine(staging.Replace("%", "%%"), "media.%(ext)s")
            };
            if (ExternalTools.Find("node.exe") is string node)
                arguments.AddRange(new[] { "--js-runtimes", "node:" + node });
            arguments.AddRange(format == "mp3"
                ? new[] { "-f", "bestaudio/best", "--extract-audio", "--audio-format", "mp3", "--audio-quality", "192K" }
                : new[] { "-f", "bv*[ext=mp4][vcodec^=avc1]+ba[ext=m4a]/b[ext=mp4][vcodec^=avc1]/bv*+ba/b",
                    "--merge-output-format", "mp4", "--recode-video", "mp4" });
            arguments.Add("--");
            arguments.Add(link.AbsoluteUri);

            var (code, errors) = await RunAsync().ConfigureAwait(false);
            // The site may have changed since this yt-dlp came out: once more, if there is a newer one.
            if (code != 0 && !errors.Contains("DRM", StringComparison.OrdinalIgnoreCase))
            {
                status?.Report("Checking for a newer downloader…");
                if (await DownloaderUpdate.TryNowAsync(cancellationToken).ConfigureAwait(false))
                {
                    // Clear any leftover partial files from the failed first attempt before retrying.
                    foreach (string leftover in Directory.EnumerateFiles(staging))
                        ExternalTools.Delete(leftover);
                    status?.Report("Trying again…");
                    (code, errors) = await RunAsync().ConfigureAwait(false);
                }
            }
            if (code != 0)
                throw new ConversionException(ExplainError(errors));

            async Task<(int Code, string Errors)> RunAsync()
            {
                await DownloaderUpdate.InUse.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    int shown = -1;
                    var (exit, _, text) = await ExternalTools.Run(downloader, arguments, cancellationToken, line => ReadProgress(line, ref shown), killTree: true).ConfigureAwait(false);
                    return (exit, text);
                }
                finally { DownloaderUpdate.InUse.Release(); }
            }

            void ReadProgress(string line, ref int shown)
            {
                if (!line.StartsWith(ProgressPrefix, StringComparison.Ordinal))
                    return;
                string[] parts = line[ProgressPrefix.Length..].Split('|');
                string percent = parts[^1].Trim().TrimEnd('%');
                if (double.TryParse(percent, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) &&
                    double.IsFinite(value) && value is >= 0 and <= 100)
                {
                    // MP4 often arrives as two files, video then audio: one bar for both instead of filling it twice.
                    if (format == "mp4" && parts.Length == 3 && parts[1].Trim() == "none")
                        value *= 0.9;
                    else if (format == "mp4" && parts.Length == 3 && parts[0].Trim() == "none")
                        value = 90 + value * 0.1;
                    // Streams in many pieces correct their total as they go: the bar only moves forward.
                    if ((int)value > shown)
                        progress?.Report(shown = (int)value);
                }
            }

            string result = Path.Combine(staging, "media." + format);
            if (ExternalTools.Weight(result) is not long bytes || bytes <= 0)
                throw new ConversionException($"The link did not produce a {format.ToUpperInvariant()} file.");
            var (probeCode, codec, _) = await ExternalTools.Run(ffprobe, new[]
            {
                "-v", "error", "-select_streams", format == "mp4" ? "V:0" : "a:0",
                "-show_entries", "stream=codec_name", "-of", "default=nw=1:nk=1", result
            }, cancellationToken).ConfigureAwait(false);
            if (probeCode != 0 || (format == "mp3" ? codec.Trim() != "mp3" : string.IsNullOrWhiteSpace(codec)))
                throw new ConversionException(format == "mp4" ? "The downloaded file does not contain video." : "The downloaded file is not a valid MP3.");
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(result, destination, overwrite: true);
            return destination;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new ConversionException("Could not save the download to this folder.");
        }
        finally
        {
            if (staging is not null)
            {
                try
                {
                    if (Directory.Exists(staging))
                        Directory.Delete(staging, recursive: true);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                Unfinished.Remove(staging);
            }
        }
    }

    private static string ExplainError(string errors)
    {
        if (errors.Contains("Unsupported URL", StringComparison.OrdinalIgnoreCase))
            return "This site or link is unsupported.";
        if (errors.Contains("DRM", StringComparison.OrdinalIgnoreCase))
            return "This content is protected by DRM.";
        if (errors.Contains("not a bot", StringComparison.OrdinalIgnoreCase))
            return "The site is blocking downloads from your connection for now. Try again later or from another network.";
        if (errors.Contains("Sign in", StringComparison.OrdinalIgnoreCase))
            return "The site requires sign-in or verification. Try a public link.";
        if (errors.Contains("JavaScript runtime", StringComparison.OrdinalIgnoreCase))
            return "This link requires Deno or Node.js 22 or later.";
        return "Download failed. Check the link and your connection.";
    }
}
