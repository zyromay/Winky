using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using System.Threading;

namespace Winky;

// A folder given to the palette: the photos and videos inside it, subfolders included.
internal static class MediaFolder
{
    public const int MaxFiles = 10000; // a whole drive dropped by mistake stops here

    // Sorted by path. Hidden and system files, protected folders and folder links (which can loop) are left out.
    public static string[] Find(string root, CancellationToken cancellationToken)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System
        };
        var entries = new FileSystemEnumerable<string>(Path.GetFullPath(root), (ref FileSystemEntry entry) => entry.ToFullPath(), options)
        {
            // "._photo.jpg" is what a Mac leaves next to the real photo.
            ShouldIncludePredicate = (ref FileSystemEntry entry) => !entry.IsDirectory && !entry.FileName.StartsWith("._")
                && IsMedia(entry.FileName),
            // OneDrive folders carry the same attribute as links: only real links are skipped.
            ShouldRecursePredicate = (ref FileSystemEntry entry) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return (entry.Attributes & FileAttributes.ReparsePoint) == 0 || !IsLink(entry.ToFullPath());
            }
        };
        var found = new List<string>();
        foreach (string file in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            found.Add(file);
            if (found.Count == MaxFiles)
                break;
        }
        found.Sort(StringComparer.CurrentCultureIgnoreCase);
        return found.ToArray();
    }

    private static bool IsMedia(ReadOnlySpan<char> fileName)
    {
        string extension = Path.GetExtension(fileName).ToString();
        return FileKinds.IsImage(extension) || FileKinds.IsVideo(extension);
    }

    private static bool IsLink(string folder)
    {
        try { return new DirectoryInfo(folder).LinkTarget is not null; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return true; }
    }

    // "Holidays", or "D" for a whole drive.
    public static string NameOf(string root)
    {
        string name = Path.GetFileName(Path.TrimEndingDirectorySeparator(root));
        return name.Length > 0 ? name : root.TrimEnd('\\', '/', ':') is { Length: > 0 } drive ? drive : "Folder";
    }

    // A new folder for the results, never one that already exists: they don't mix with the originals or an earlier export.
    public static string FreeFolder(string parent, string name)
    {
        string candidate = Path.Combine(parent, name);
        for (int index = 1; Directory.Exists(candidate) || File.Exists(candidate); index++)
            candidate = Path.Combine(parent, $"{name} ({index})");
        return candidate;
    }
}