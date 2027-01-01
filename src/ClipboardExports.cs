using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Winky;

internal static class ClipboardExports
{
    public const long MaxPixels = 150_000_000;
    private static readonly string ResultFolder = Path.Combine(AppPaths.Temp, "Risultati");
    internal static bool IsTemporaryResult(string file) =>
        Path.GetFullPath(file).StartsWith(ResultFolder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    public static string NewPath(string source, string target, string suffix)
    {
        string root = ResultFolder;
        Directory.CreateDirectory(root);
        foreach (var old in new DirectoryInfo(root).EnumerateDirectories())
        {
            if (!Guid.TryParseExact(old.Name, "N", out _) ||
                (old.Attributes & FileAttributes.ReparsePoint) != 0 ||
                old.LastWriteTimeUtc >= DateTime.UtcNow.AddDays(-1))
                continue;
            try
            {
                foreach (var file in old.EnumerateFiles())
                    file.Delete();
                old.Delete();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }

        string folder = Path.Combine(root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        return Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(source)}{suffix}.{target}");
    }

    internal sealed record ClipboardImage(BitmapSource Bitmap, MemoryStream Png, MemoryStream? Pdf)
    {
        public void AddTo(DataObject data)
        {
            data.SetData("PNG", Png, false);
            if (Pdf is not null)
                data.SetData("Portable Document Format", Pdf, false);
            data.SetImage(Bitmap);
        }
    }

    public static async Task<ClipboardImage?> ReadImageAsync(string file)
    {
        try { return await Converter.OnSta(() => ReadBitmap(file)); }
        catch (Exception error) when (error is IOException or ArgumentException or NotSupportedException or OverflowException
            or System.IO.FileFormatException or System.Runtime.InteropServices.COMException)
        {
            string? temporary = null;
            try
            {
                temporary = NewPath(file, "png", "-clipboard");
                await Converter.ConvertAsync(file, "png", null, temporary);
                return await Converter.OnSta(() => ReadBitmap(temporary));
            }
            catch (Exception fallback) when (fallback is ConversionException or IOException or UnauthorizedAccessException
                or ArgumentException or NotSupportedException or OverflowException or System.IO.FileFormatException
                or System.Runtime.InteropServices.COMException)
            {
                return null;
            }
            finally
            {
                if (temporary is not null)
                {
                    Upscaler.Delete(temporary);
                    try
                    {
                        if (Path.GetDirectoryName(temporary) is string dir)
                            Directory.Delete(dir);
                    }
                    catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
                }
            }
        }
    }

    private static ClipboardImage? ReadBitmap(string file)
    {
        using var stream = File.OpenRead(file);
        var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var frame = Converter.MainFrame(decoder);
        if ((long)frame.PixelWidth * frame.PixelHeight > MaxPixels)
            return null;
        int orientation = Converter.Orientation(frame);
        BitmapSource upright = Converter.Upright(frame, orientation);
        BitmapSource pixels = upright.Format == PixelFormats.Bgra32 ? upright :
            new FormatConvertedBitmap(upright, PixelFormats.Bgra32, null, 0);
        int stride = checked(pixels.PixelWidth * 4);
        var bytes = new byte[checked(stride * pixels.PixelHeight)];
        pixels.CopyPixels(bytes, stride, 0);
        // A decoded frame retains thread-affine metadata even after Freeze.
        var image = BitmapSource.Create(pixels.PixelWidth, pixels.PixelHeight, pixels.DpiX, pixels.DpiY,
            PixelFormats.Bgra32, null, bytes, stride);
        image.Freeze();

        // When the file is already a single upright PNG, reuse its bytes directly instead of re-encoding PNG.
        MemoryStream png;
        if (decoder is PngBitmapDecoder && decoder.Frames.Count == 1 && orientation == 1 && stream.CanSeek)
        {
            png = new MemoryStream((int)Math.Min(stream.Length, int.MaxValue));
            stream.Position = 0;
            stream.CopyTo(png);
            png.Position = 0;
        }
        else
        {
            png = new MemoryStream();
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            encoder.Save(png);
            png.Position = 0;
        }
        var pdf = Upscaler.HasTransparency(bytes) ? ClipboardPdf.Encode(bytes, image.PixelWidth, image.PixelHeight) : null;
        return new ClipboardImage(image, png, pdf);
    }

    public static Task SaveAsync(string source, string destination) => Task.Run(() =>
    {
        string staged = Path.Combine(Path.GetDirectoryName(destination)!, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.Copy(source, staged);
            File.Move(staged, destination, overwrite: true);
        }
        finally
        {
            Upscaler.Delete(staged);
        }
    });
}
