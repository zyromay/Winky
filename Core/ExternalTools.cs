using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Winky;

// External programs (FFmpeg, ffprobe, yt-dlp, Node): where to find them and how to start them.
internal static class ExternalTools
{
    public static string FfmpegSetup => OperatingSystem.IsWindows()
        ? "Run the Winky setup again to add the video tools, or install FFmpeg with: winget install ffmpeg"
        : "Install FFmpeg with Homebrew: brew install ffmpeg";
    public static string DownloaderSetup => OperatingSystem.IsWindows()
        ? "Downloading needs yt-dlp, a free helper. Run the Winky setup again to add it, or install it with: winget install yt-dlp.yt-dlp"
        : "Downloading needs yt-dlp, a free helper. Install it with Homebrew: brew install yt-dlp ffmpeg";
    private const int MaxErrorChars = 64 * 1024;
    private static readonly ConcurrentDictionary<string, string> FoundCache = new(StringComparer.OrdinalIgnoreCase);

    public static bool HasFfmpeg => Find("ffmpeg.exe") is not null;
    public static string? VideoSetupMessage => HasFfmpeg && Find("ffprobe.exe") is not null
        ? null : "FFmpeg and ffprobe are required. " + FfmpegSetup;

    // Looks next to the app first (where the setup puts the tools), then in PATH and in the WinGet links folder.
    public static string? Find(string name)
    {
        // Callers ask for "ffmpeg.exe": on macOS the tools have no extension.
        if (!OperatingSystem.IsWindows() && name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            name = name[..^4];
        if (FoundCache.TryGetValue(name, out string? cached) && File.Exists(cached))
            return cached;

        var folders = new List<string> { AppContext.BaseDirectory };
        folders.AddRange((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries));
        if (OperatingSystem.IsWindows())
            folders.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WinGet", "Links"));
        else
            // Apps opened from Finder don't get the shell PATH: look where Homebrew installs (Apple Silicon, then Intel).
            folders.AddRange(new[] { "/opt/homebrew/bin", "/usr/local/bin", "/opt/local/bin" });
        foreach (string folder in folders)
        {
            try
            {
                string trimmed = folder.Trim().Trim('"').Trim();
                if (trimmed.Length == 0 || !Path.IsPathRooted(trimmed))
                    continue;
                string candidate = Path.Combine(trimmed, name);
                if (File.Exists(candidate))
                {
                    FoundCache[name] = candidate;
                    return candidate;
                }
            }
            catch (ArgumentException) { }
        }
        FoundCache.TryRemove(name, out _);
        return null;
    }

    // File size in bytes, or null if it's gone or can't be read.
    public static long? Weight(string path)
    {
        try { return new FileInfo(path).Length; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    public static async Task<(int Code, string Output, string Errors)> Run(string? tool, IEnumerable<string> arguments,
        CancellationToken cancellationToken = default, Action<string>? onOutputLine = null, bool killTree = false,
        Func<Stream, Task>? writeInput = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (tool is null)
            throw new ConversionException("FFmpeg is required. " + FfmpegSetup);
        var start = new ProcessStartInfo(tool)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            RedirectStandardInput = writeInput is not null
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
        ToolJob.Add(process);
        Running[process] = killTree;
        using var finished = new Finished(process);
        using var registration = cancellationToken.Register(() =>
        {
            try { process.Kill(entireProcessTree: killTree); }
            catch (Exception error) when (error is InvalidOperationException or Win32Exception or NotSupportedException or AggregateException) { }
        });
        Task<string> errors = ReadCappedAsync(process.StandardError, MaxErrorChars);
        Task<string> output = onOutputLine is null
            ? process.StandardOutput.ReadToEndAsync()
            : ReadOutputLines(process.StandardOutput, onOutputLine);
        if (writeInput is not null)
        {
            try
            {
                await writeInput(process.StandardInput.BaseStream).ConfigureAwait(false);
                process.StandardInput.Close();
            }
            catch (Exception error) when (error is IOException or OperationCanceledException) { } // stopped early: handled below
        }
        // Wait even after cancelling: FFmpeg must release the file before it is deleted,
        // but bound the wait so orphaned child handles can never hang the operation forever.
        if (cancellationToken.IsCancellationRequested)
        {
            using var drain = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await process.WaitForExitAsync(drain.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            await Task.WhenAny(Task.WhenAll(output, errors), Task.Delay(TimeSpan.FromSeconds(2))).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
        }
        else
        {
            await process.WaitForExitAsync().ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested)
            {
                await Task.WhenAny(Task.WhenAll(output, errors), Task.Delay(TimeSpan.FromSeconds(2))).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
            }
            await Task.WhenAll(output, errors).ConfigureAwait(false);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return (process.ExitCode, output.Result, errors.Result);
    }

    private static async Task<string> ReadOutputLines(StreamReader output, Action<string> onOutputLine)
    {
        Exception? callbackError = null;
        while (await output.ReadLineAsync().ConfigureAwait(false) is string line)
        {
            if (callbackError is not null)
                continue;
            try { onOutputLine(line); }
            catch (Exception error) { callbackError = error; }
        }
        if (callbackError is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(callbackError).Throw();
        return "";
    }

    // Keeps the tail of stderr up to maxChars so noisy/corrupt media files cannot exhaust memory.
    private static async Task<string> ReadCappedAsync(StreamReader reader, int maxChars)
    {
        var text = new StringBuilder();
        var buffer = new char[4096];
        int read;
        while ((read = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
        {
            text.Append(buffer, 0, read);
            if (text.Length > maxChars * 2)
                text.Remove(0, text.Length - maxChars);
        }
        if (text.Length > maxChars)
            text.Remove(0, text.Length - maxChars);
        return text.ToString();
    }

    // Programs at work right now, to stop them when Winky closes.
    private static readonly ConcurrentDictionary<Process, bool> Running = new();

    private readonly struct Finished(Process process) : IDisposable
    {
        public void Dispose() => Running.TryRemove(process, out _);
    }

    public static void StopAll()
    {
        foreach (var (process, tree) in Running)
        {
            try
            {
                process.Kill(entireProcessTree: tree);
                process.WaitForExit(2000);
            }
            catch (Exception error) when (error is InvalidOperationException or Win32Exception or NotSupportedException or AggregateException) { }
        }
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
