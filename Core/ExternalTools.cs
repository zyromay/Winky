using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace LucaUtils;

// External programs (FFmpeg, ffprobe, yt-dlp, Node): where to find them and how to start them.
internal static class ExternalTools
{
    public const string FfmpegSetup = "Run the Winky setup again to add the video tools, or install FFmpeg with: winget install ffmpeg";
    public const string DownloaderSetup =
        "Downloading needs yt-dlp, a free helper. Run the Winky setup again to add it, or install it with: winget install yt-dlp.yt-dlp";

    public static bool HasFfmpeg => Find("ffmpeg.exe") is not null;
    public static string? VideoSetupMessage => HasFfmpeg && Find("ffprobe.exe") is not null
        ? null : "FFmpeg and ffprobe are required. " + FfmpegSetup;

    // Looks next to the app first (where the setup puts the tools), then in PATH and in the WinGet links folder.
    public static string? Find(string name)
    {
        var folders = new List<string> { AppContext.BaseDirectory };
        folders.AddRange((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries));
        folders.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WinGet", "Links"));
        foreach (string folder in folders)
        {
            try
            {
                string candidate = Path.Combine(folder.Trim('"'), name);
                if (File.Exists(candidate))
                    return candidate;
            }
            catch (ArgumentException) { }
        }
        return null;
    }

    // File size in bytes, or null if it's gone or can't be read.
    public static long? Weight(string path)
    {
        try { return new FileInfo(path).Length; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    public static async Task<(int Code, string Output, string Errors)> Run(string? tool, IEnumerable<string> arguments,
        CancellationToken cancellationToken = default, Action<string>? onOutputLine = null, bool killTree = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (tool is null)
            throw new ConversionException("FFmpeg is required. " + FfmpegSetup);
        var start = new ProcessStartInfo(tool)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };
        foreach (string argument in arguments)
            start.ArgumentList.Add(argument);

        using var process = new Process { StartInfo = start };
        try
        {
            process.Start();
        }
        catch (Win32Exception)
        {
            throw new ConversionException($"Could not start {Path.GetFileNameWithoutExtension(tool)}.");
        }
        using var registration = cancellationToken.Register(() =>
        {
            try { process.Kill(entireProcessTree: killTree); }
            catch (Exception error) when (error is InvalidOperationException or Win32Exception) { }
        });
        Task<string> errors = process.StandardError.ReadToEndAsync();
        Task<string> output = onOutputLine is null
            ? process.StandardOutput.ReadToEndAsync()
            : ReadOutputLines(process.StandardOutput, onOutputLine);
        // Wait even after cancelling: FFmpeg must release the file before it is deleted.
        await process.WaitForExitAsync().ConfigureAwait(false);
        await Task.WhenAll(output, errors).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return (process.ExitCode, output.Result, errors.Result);
    }

    private static async Task<string> ReadOutputLines(StreamReader output, Action<string> onOutputLine)
    {
        while (await output.ReadLineAsync().ConfigureAwait(false) is string line)
            onOutputLine(line);
        return "";
    }

    // Engine temporary files, in the user's temp folder.
    public static string Temporary(List<string> temporary, string extension)
    {
        string folder = AppPaths.Temp;
        Directory.CreateDirectory(folder);
        string file = Path.Combine(folder, $"{Guid.NewGuid():N}.{extension}");
        temporary.Add(file);
        return file;
    }

    public static void Delete(string file)
    {
        try { File.Delete(file); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
