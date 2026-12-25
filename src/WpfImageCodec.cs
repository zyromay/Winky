using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.ML.OnnxRuntime;

namespace Winky;

// Windows side of the shared engines (Core): pixels read and written with WIC/WPF, GPU with DirectML.
internal sealed class WpfImageCodec : IImageCodec
{
    // Call at startup, before Upscaling and Remove background.
    public static void Install()
    {
        ImageCodec.Current = new WpfImageCodec();
        AiSession.ConfigureGpu = options =>
        {
            // DirectML needs these two settings; it works on any DirectX 12 card (NVIDIA, AMD, Intel).
            options.EnableMemoryPattern = false;
            options.ExecutionMode = ExecutionMode.ORT_SEQUENTIAL;
            // Laptops often list the integrated graphics first: ask for the fastest card, not simply the first one.
            try
            {
                options.AppendExecutionProvider("DML", new System.Collections.Generic.Dictionary<string, string>
                    { ["performance_preference"] = "high_performance", ["device_filter"] = "gpu" });
            }
            catch (Microsoft.ML.OnnxRuntime.OnnxRuntimeException)
            {
                options.AppendExecutionProvider_DML(0);
            }
        };
        UpscaleBackend.ReadGpuIdentity = GpuAdapter.ReadHighPerformance;
        UpscaleBackend.ReadGpuMemory = GpuAdapter.ReadVideoMemory;
        UpscaleBackend.LoadCached();
    }

    // Direct WIC read for compatible formats, otherwise through a PNG made by Convert.
    public async Task<(byte[] Pixels, int Width, int Height)> ReadAsync(string source, Func<PixelSize, bool> fits, string tooLarge,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var direct = await Converter.TryReadAiPixelsAsync(source, fits, tooLarge, cancellationToken);
        if (direct is { } pixels)
            return pixels;

        var temporary = new List<string>();
        try
        {
            string normalized = ExternalTools.Temporary(temporary, "png");
            await Converter.ConvertAsync(source, "png", null, normalized, cancellationToken: cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            return await Converter.OnSta(() => ReadBgraCore(normalized, fits, tooLarge));
        }
        finally
        {
            foreach (string file in temporary)
                ExternalTools.Delete(file);
        }
    }

    internal static (byte[] Pixels, int Width, int Height) ReadBgra(string path) =>
        Converter.OnSta(() => ReadBgraCore(path, _ => true, "")).GetAwaiter().GetResult();

    private static (byte[] Pixels, int Width, int Height) ReadBgraCore(string path, Func<PixelSize, bool> fits, string tooLarge)
    {
        using var stream = File.OpenRead(path);
        var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
        int width = frame.PixelWidth, height = frame.PixelHeight;
        if (!fits(new PixelSize(width, height)))
            throw new ConversionException(tooLarge);
        BitmapSource converted = frame.Format == PixelFormats.Bgra32 ? frame :
            new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
        var pixels = new byte[(long)width * height * 4];
        converted.CopyPixels(pixels, width * 4, 0);
        return (pixels, width, height);
    }

    public byte[] Resize(byte[] pixels, int width, int height, int newWidth, int newHeight, int channels) =>
        Converter.OnSta(() =>
        {
            var format = channels == 1 ? PixelFormats.Gray8 : PixelFormats.Bgra32;
            var image = BitmapSource.Create(width, height, 96, 96, format, null, pixels, width * channels);
            var scaled = new TransformedBitmap(image, new ScaleTransform((double)newWidth / width, (double)newHeight / height));
            var result = new byte[(long)newWidth * newHeight * channels];
            scaled.CopyPixels(result, newWidth * channels, 0);
            return result;
        }).GetAwaiter().GetResult();

    public async Task WriteAsync(byte[] pixels, int width, int height, bool alpha, string path, string target,
        (int Left, int Top, int Width, int Height)? area, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (target == "webp" && area is null)
            await Converter.EncodeWebpAsync(pixels, width, height, alpha, path, cancellationToken);
        else if (target == "webp")
        {
            // WPF has no WebP encoder: temporary PNG, then FFmpeg as in Convert.
            var temporary = new List<string>();
            try
            {
                string png = ExternalTools.Temporary(temporary, "png");
                await Task.Run(() => WritePng(pixels, width, height, alpha, png, area, cancellationToken), cancellationToken);
                await Converter.ConvertAsync(png, "webp", null, path, cancellationToken: cancellationToken);
            }
            finally
            {
                foreach (string file in temporary)
                    ExternalTools.Delete(file);
            }
        }
        else if (target == "png")
            await Task.Run(() => WritePng(pixels, width, height, alpha, path, area, cancellationToken), cancellationToken);
        else
        {
            await Converter.OnSta(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                EncodeCore(pixels, width, height, alpha, path, target, area);
                return true;
            });
        }
    }

    private static void WritePng(byte[] pixels, int width, int height, bool alpha, string path,
        (int Left, int Top, int Width, int Height)? area, CancellationToken cancellationToken)
    {
        var (left, top, columns, rows) = area ?? (0, 0, width, height);
        using var file = new FileStream(path, FileMode.Create);
        PngWriter.Write(file, pixels, width, left, top, columns, rows, alpha, cancellationToken);
    }

    private static void EncodeCore(byte[] pixels, int width, int height, bool alpha, string path, string target,
        (int Left, int Top, int Width, int Height)? area)
    {
        BitmapEncoder encoder = target switch
        {
            "jpg" => new JpegBitmapEncoder { QualityLevel = 92 },
            _ => throw new ConversionException("Unsupported format.")
        };
        BitmapSource image = BitmapSource.Create(width, height, 96, 96, alpha ? PixelFormats.Bgra32 : PixelFormats.Bgr32,
            null, pixels, width * 4);
        if (area is { } crop && (crop.Left != 0 || crop.Top != 0 || crop.Width != width || crop.Height != height))
            image = new CroppedBitmap(image, new System.Windows.Int32Rect(crop.Left, crop.Top, crop.Width, crop.Height));
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var file = new FileStream(path, FileMode.Create);
        encoder.Save(file);
    }
}
