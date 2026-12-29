using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;

namespace Winky;

// Files and folders still being written next to the user's own. Each job removes its own when it ends or is canceled;
// this list is for closing Winky halfway, when that code no longer gets to run.
internal static class Unfinished
{
    private static readonly ConcurrentDictionary<string, bool> Paths = new(StringComparer.OrdinalIgnoreCase);

    public static void Add(string path) => Paths[path] = true;

    public static void Remove(string path) => Paths.TryRemove(path, out _);

    // Call after ExternalTools.StopAll: a program that has just been stopped may hold its file a moment longer.
    public static void Discard()
    {
        for (int attempt = 0; attempt < 10 && !Paths.IsEmpty; attempt++)
        {
            if (attempt > 0)
                Thread.Sleep(100);
            foreach (string path in Paths.Keys)
            {
                try
                {
                    if (Directory.Exists(path))
                        Directory.Delete(path, recursive: true);
                    else
                        File.Delete(path);
                    Remove(path);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
    }
}