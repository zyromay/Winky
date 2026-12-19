using System;
using System.Threading;
using System.Threading.Tasks;

namespace Winky;

// Reading, writing and resizing photos, the only part of the AI engines that depends on the platform
// (WIC/WPF on Windows). Pixels always travel as 8-bit BGRA, non-premultiplied alpha.
internal interface IImageCodec
{
    // Photo already rotated per EXIF. If fits rejects the size, throws ConversionException(tooLarge).
    Task<(byte[] Pixels, int Width, int Height)> ReadAsync(string source, Func<PixelSize, bool> fits, string tooLarge,
        CancellationToken cancellationToken = default);

    // Smooth resize of a BGRA image, or of a single channel (gray) if channels = 1.
    byte[] Resize(byte[] pixels, int width, int height, int newWidth, int newHeight, int channels);

    // target: png, jpg or webp. alpha = false writes without an alpha channel. area crops (null = whole photo).
    Task WriteAsync(byte[] pixels, int width, int height, bool alpha, string path, string target,
        (int Left, int Top, int Width, int Height)? area, CancellationToken cancellationToken);
}

internal static class ImageCodec
{
    private static IImageCodec? current;

    // Set by the app at startup (WpfImageCodec).
    public static IImageCodec Current
    {
        get => current ?? throw new InvalidOperationException("No image codec is registered.");
        set => current = value;
    }
}
