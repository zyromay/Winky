using System;
using System.IO;
using System.Threading;

namespace LucaUtils;

internal sealed class StagedOutput : IDisposable
{
    private readonly string destination;
    public string Path { get; }

    public StagedOutput(string source, string destination, string extension)
    {
        this.destination = System.IO.Path.GetFullPath(destination);
        if (string.Equals(this.destination, System.IO.Path.GetFullPath(source), StringComparison.OrdinalIgnoreCase))
            throw new ConversionException("Choose a different name from the original.");
        Path = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(this.destination)!,
            $".lucautils-{Guid.NewGuid():N}.{extension}");
    }

    public long GetSize() => ExternalTools.Weight(Path) is > 0 and long size
        ? size : throw new ConversionException("The export did not produce a valid file.");

    public void Commit(CancellationToken cancellationToken, bool overwrite = true)
    {
        cancellationToken.ThrowIfCancellationRequested();
        File.Move(Path, destination, overwrite);
    }

    public void Dispose()
    {
        try { File.Delete(Path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
