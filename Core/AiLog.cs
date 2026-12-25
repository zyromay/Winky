using System;
using System.IO;

namespace Winky;

// Small local log of where the time goes (opening models, waiting, first tile), to explain slow starts on other PCs.
// It never contains file names or anything about the photos, and never leaves the PC.
internal static class AiLog
{
    private const long MaxBytes = 128 * 1024;
    private static readonly object Sync = new();

    internal static string File { get; set; } = AppPaths.LocalFile("ai-timing.log");

    internal static void Write(string line)
    {
        try
        {
            lock (Sync)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(File)!);
                if (new FileInfo(File) is { Exists: true, Length: > MaxBytes })
                    System.IO.File.Delete(File);
                System.IO.File.AppendAllText(File, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}  {line}{Environment.NewLine}");
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}