using System;
using System.Collections.Generic;
using System.IO;

namespace Winky;

internal class ConversionException(string message) : Exception(message);

// Nothing went wrong: the file is already as small as it gets with these settings.
internal sealed class NoGainException(string message) : ConversionException(message);

internal readonly record struct PixelSize(int Width, int Height);

// File kinds recognized by the palette.
internal static class FileKinds
{
    public const int MaxSide = 16384;

    // Every photo format you may come across. First WIC is tried (Windows codecs, including the
    // HEIF, RAW, WebP and AV1 Store extensions), then FFmpeg; SVGs go through SharpVectors.
    public static readonly string[] PhotoExtensions =
    {
        "png", "jpg", "jpeg", "jpe", "jfif", "gif", "bmp", "dib", "tif", "tiff", "ico", "webp", "avif", "heic", "heif",
        "jxr", "wdp", "hdp", "svg", "tga", "qoi", "exr", "hdr", "ppm", "pgm", "pbm", "pnm", "pcx", "jp2", "j2k", "psd",
        "sgi", "ras", "dds", "xbm",
        "dng", "cr2", "cr3", "crw", "nef", "nrw", "arw", "srf", "sr2", "orf", "rw2", "raf", "pef", "srw", "3fr", "erf",
        "kdc", "mrw", "x3f", "rwl", "iiq"
    };
    private static readonly HashSet<string> Photos = new(PhotoExtensions, StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> RawPhotos = new(StringComparer.OrdinalIgnoreCase) { "dng", "cr2", "cr3", "crw", "nef", "nrw", "arw", "srf", "sr2",
        "orf", "rw2", "raf", "pef", "srw", "3fr", "erf", "kdc", "mrw", "x3f", "rwl", "iiq" };
    private static readonly HashSet<string> Videos = new(StringComparer.OrdinalIgnoreCase) { "mp4", "m4v", "wmv", "avi", "mov", "webm", "mkv" };

    public static string KindOf(string path) => Path.GetExtension(path).TrimStart('.').ToLowerInvariant() switch
    {
        "jpeg" or "jpe" or "jfif" => "jpg",
        "tif" => "tiff",
        "heif" => "heic",
        var extension => extension
    };

    public static bool IsRaw(string kind) => RawPhotos.Contains(kind);
    public static bool IsVideo(string path) => Videos.Contains(KindOf(path));
    public static bool IsImage(string path) => Photos.Contains(Path.GetExtension(path).TrimStart('.').ToLowerInvariant());
}
