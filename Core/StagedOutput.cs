using System;
using System.IO;
using System.Threading;

namespace Winky;

internal sealed class StagedOutput : IDisposable
{
    private readonly string destination;
    private bool committed;
    public string Path { get; }

    public StagedOutput(string source, string destination, string extension)
    {
        this.destination = System.IO.Path.GetFullPath(destination);
        if (string.Equals(this.destination, System.IO.Path.GetFullPath(source), StringComparison.OrdinalIgnoreCase))
            throw new ConversionException("Choose a different name from the original.");
        string? folder = System.IO.Path.GetDirectoryName(this.destination);
        if (string.IsNullOrEmpty(folder) || Directory.Exists(this.destination))
            throw new ConversionException("Choose a valid destination file.");
        Path = System.IO.Path.Combine(folder, $".winky-{Guid.NewGuid():N}.{extension}");
        Unfinished.Add(Path);
    }

    public long GetSize() => ExternalTools.Weight(Path) is > 0 and long size
        ? size : throw new ConversionException("The export did not produce a valid file.");

    public void Commit(CancellationToken cancellationToken, bool overwrite = true)
    {
        cancellationToken.ThrowIfCancellationRequested();
        File.Move(Path, destination, overwrite);
        committed = true;
    }

    public void Dispose()
    {
        Unfinished.Remove(Path);
        if (committed)
            return;
        try { File.Delete(Path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
