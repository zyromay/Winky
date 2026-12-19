using System;
using System.IO;
using System.Threading.Tasks;

namespace Winky;

internal sealed record PhotoshopTransfer(string Source, DateTime SourceTime, string Output, DateTime OutputTime,
    PixelSize Size, int Left, int Top)
{
    private const string ClipboardHeader = "Winky Photoshop 2";
    private readonly object prepareSync = new();
    private Task<string>? preparedTask;
    private string? preparedFolder;

    public static PhotoshopTransfer FromCutout(string source, DateTime sourceTime, Cutout cutout) =>
        new(source, sourceTime, cutout.Output, File.GetLastWriteTimeUtc(cutout.Output), cutout.Size, cutout.Left, cutout.Top);

    // Memoized so PhotoshopBridge.Offer and "Copy for Photoshop" share the same prepared transfer folder.
    public Task<string> PrepareAsync()
    {
        lock (prepareSync)
        {
            if (preparedTask is { } existing)
            {
                if (!existing.IsCompleted)
                    return existing;
                if (existing.IsCompletedSuccessfully && preparedFolder is { } dir &&
                    File.Exists(Path.Combine(dir, "photo.png")) && File.Exists(Path.Combine(dir, "mask.bin")))
                {
                    try
                    {
                        CheckFiles();
                        return existing;
                    }
                    catch (ConversionException) { }
                }
                preparedTask = null;
                preparedFolder = null;
            }
            var task = PrepareCoreAsync();
            preparedTask = task;
            return task;
        }
    }

    private Task<string> PrepareCoreAsync() => Task.Run(async () =>
    {
        CheckFiles();
        // The Winky plugin (2.0+) only accepts folders under .../Winky/Photoshop/.
        string root = Path.Combine(AppPaths.Temp, "Photoshop");
        Directory.CreateDirectory(root);
        RemoveExpiredTransfers(root);
        string folder = Path.Combine(root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        string photo = Path.Combine(folder, "photo.png");
        string mask = Path.Combine(folder, "mask.bin");
        try
        {
            await Converter.ConvertAsync(Source, "png", null, photo);
            var (original, width, height) = WpfImageCodec.ReadBgra(photo);
            var (cutout, cutoutWidth, cutoutHeight) = WpfImageCodec.ReadBgra(Output);
            CheckFiles();
            if (Left < 0 || Top < 0 || cutoutWidth != Size.Width || cutoutHeight != Size.Height ||
                Left + cutoutWidth > width || Top + cutoutHeight > height ||
                !BackgroundRemover.Fits(new PixelSize(width, height)))
                throw new ConversionException("The photo and mask do not match. Run Remove background again.");

            SaveMask(mask, original, width, height, cutout, cutoutWidth, cutoutHeight, Left, Top);
            preparedFolder = folder;
            return ClipboardHeader + "\n" + new Uri(folder + Path.DirectorySeparatorChar).AbsoluteUri;
        }
        catch
        {
            DeleteTransfer(folder);
            throw;
        }
    });

    private void CheckFiles()
    {
        if (!File.Exists(Source) || !File.Exists(Output) ||
            File.GetLastWriteTimeUtc(Source) != SourceTime || File.GetLastWriteTimeUtc(Output) != OutputTime)
            throw new ConversionException("The original photo or PNG has changed. Run Remove background again.");
    }

    internal static void SaveMask(string path, byte[] original, int width, int height,
        byte[] cutout, int cutoutWidth, int cutoutHeight, int left, int top)
    {
        using var stream = new FileStream(path, FileMode.CreateNew);
        using var writer = new BinaryWriter(stream);
        writer.Write(width);
        writer.Write(height);
        var row = new byte[width];
        for (int y = 0; y < height; y++)
        {
            int cutoutY = y - top;
            if (cutoutY >= 0 && cutoutY < cutoutHeight)
            {
                int sourceIndex = (y * width + left) * 4 + 3;
                int outputIndex = cutoutY * cutoutWidth * 4 + 3;
                for (int x = 0; x < cutoutWidth; x++, sourceIndex += 4, outputIndex += 4)
                {
                    int alpha = original[sourceIndex];
                    // The original alpha stays on the layer and must not be applied twice.
                    row[left + x] = alpha == 0 ? (byte)0 :
                        (byte)Math.Min(255, (cutout[outputIndex] * 255 + alpha / 2) / alpha);
                }
            }
            writer.Write(row);
            if (cutoutY == cutoutHeight - 1)
                Array.Clear(row);
        }
    }

    internal static void SaveMaskFromAlpha(string path, byte[] original, byte[] alphaMask, int width, int height)
    {
        using var stream = new FileStream(path, FileMode.CreateNew);
        using var writer = new BinaryWriter(stream);
        writer.Write(width);
        writer.Write(height);
        var row = new byte[width];
        for (int y = 0; y < height; y++)
        {
            int maskIndex = y * width;
            int sourceIndex = maskIndex * 4 + 3;
            for (int x = 0; x < width; x++, maskIndex++, sourceIndex += 4)
            {
                int alpha = original[sourceIndex];
                row[x] = alpha == 0 ? (byte)0 :
                    (byte)Math.Min(255, (alphaMask[maskIndex] * 255 + alpha / 2) / alpha);
            }
            writer.Write(row);
        }
    }

    private static void RemoveExpiredTransfers(string root)
    {
        foreach (var folder in new DirectoryInfo(root).EnumerateDirectories())
            if (Guid.TryParseExact(folder.Name, "N", out _) &&
                (folder.Attributes & FileAttributes.ReparsePoint) == 0 &&
                folder.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-1))
                DeleteTransfer(folder.FullName);
    }

    private static void DeleteTransfer(string folder)
    {
        try
        {
            File.Delete(Path.Combine(folder, "photo.png"));
            File.Delete(Path.Combine(folder, "mask.bin"));
            Directory.Delete(folder);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
