using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.ML.OnnxRuntime;

namespace LucaUtils;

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
            options.AppendExecutionProvider_DML(0);
        };
    }

    // Direct WIC read for compatible formats, otherwise through a PNG made by Convert.
    public async Task<(byte[] Pixels, int Width, int Height)> ReadAsync(string source, Func<PixelSize, bool> fits, string tooLarge)
    {
        var direct = await Converter.TryReadAiPixelsAsync(source, fits, tooLarge);
        if (direct is { } pixels)
            return pixels;

        var temporary = new List<string>();
        try
        {
            string normalized = ExternalTools.Temporary(temporary, "png");
            await Converter.ConvertAsync(source, "png", null, normalized);
            return ReadBgra(normalized, fits, tooLarge);
        }
        finally
        {
            foreach (string file in temporary)
                ExternalTools.Delete(file);
        }
    }

    internal static (byte[] Pixels, int Width, int Height) ReadBgra(string path) => ReadBgra(path, _ => true, "");

    private static (byte[] Pixels, int Width, int Height) ReadBgra(string path, Func<PixelSize, bool> fits, string tooLarge)
    {
        using var stream = File.OpenRead(path);
        var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
        var converted = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
        int width = converted.PixelWidth, height = converted.PixelHeight;
        if (!fits(new PixelSize(width, height)))
            throw new ConversionException(tooLarge);
        var pixels = new byte[(long)width * height * 4];
        converted.CopyPixels(pixels, width * 4, 0);
        return (pixels, width, height);
    }

    public byte[] Resize(byte[] pixels, int width, int height, int newWidth, int newHeight, int channels)
    {
        var format = channels == 1 ? PixelFormats.Gray8 : PixelFormats.Bgra32;
        var image = BitmapSource.Create(width, height, 96, 96, format, null, pixels, width * channels);
        var scaled = new TransformedBitmap(image, new ScaleTransform((double)newWidth / width, (double)newHeight / height));
        var result = new byte[(long)newWidth * newHeight * channels];
        scaled.CopyPixels(result, newWidth * channels, 0);
        return result;
    }

    public async Task WriteAsync(byte[] pixels, int width, int height, bool alpha, string path, string target,
        (int Left, int Top, int Width, int Height)? area, CancellationToken cancellationToken)
    {
        if (target == "webp")
        {
            // WPF has no WebP encoder: temporary PNG, then FFmpeg as in Convert.
            var temporary = new List<string>();
            try
            {
                string png = ExternalTools.Temporary(temporary, "png");
                Encode(pixels, width, height, alpha, png, "png", area);
                await Converter.ConvertAsync(png, "webp", null, path, cancellationToken: cancellationToken);
            }
            finally
            {
                foreach (string file in temporary)
                    ExternalTools.Delete(file);
            }
        }
        else
            Encode(pixels, width, height, alpha, path, target, area);
    }

    private static void Encode(byte[] pixels, int width, int height, bool alpha, string path, string target,
        (int Left, int Top, int Width, int Height)? area)
    {
        BitmapSource image = BitmapSource.Create(width, height, 96, 96, alpha ? PixelFormats.Bgra32 : PixelFormats.Bgr32,
            null, pixels, width * 4);
        if (area is { } crop && (crop.Left != 0 || crop.Top != 0 || crop.Width != width || crop.Height != height))
            image = new CroppedBitmap(image, new System.Windows.Int32Rect(crop.Left, crop.Top, crop.Width, crop.Height));
        BitmapEncoder encoder = target == "jpg" ? new JpegBitmapEncoder { QualityLevel = 92 } : new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var file = new FileStream(path, FileMode.CreateNew);
        encoder.Save(file);
    }
}
