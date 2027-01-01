using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Xml;
using SharpVectors.Converters;
using SharpVectors.Renderers.Wpf;

namespace Winky;

// ConversionException and PixelSize live in Core/FileKinds.cs.

// Quality per format. PngColors = 0 means lossless PNG. Compact = Compress mode:
// 8 bits per channel, PNG optimized with FFmpeg, AVIF in 4:2:0, no metadata.
internal sealed record ImageQuality(int Jpeg, int Webp, int AvifCrf, int PngColors, bool Compact)
{
    public static readonly ImageQuality Convert = new(92, 90, 28, 0, false);
    public static readonly ImageQuality High = new(88, 85, 22, 0, true);
    public static readonly ImageQuality Medium = new(76, 75, 30, 256, true);
    public static readonly ImageQuality Low = new(60, 60, 38, 64, true);
}

internal readonly record struct Compression(string Output, long Before, long After);
internal readonly record struct ImageTraits(bool Readable, bool? Transparent, bool Animated);

internal sealed record VideoQuality(int H264Crf, int Vp9Crf, int AacKbps, int OpusKbps)
{
    public static readonly VideoQuality High = new(20, 28, 192, 128);
    public static readonly VideoQuality Medium = new(25, 34, 128, 96);
    public static readonly VideoQuality Low = new(31, 41, 96, 64);
}

internal readonly record struct VideoInfo(PixelSize Size, double? DurationSeconds);
internal readonly record struct VideoSizeEstimate(long Bytes, long Minimum, long Maximum);

// Photo conversion and compression. Images with WPF (WIC), SVG with SharpVectors, WebP, AVIF and video with FFmpeg.
internal static class Converter
{
    public static readonly string[] CompressTargets = { "jpg", "png", "webp", "avif" };
    public const int MaxSide = FileKinds.MaxSide;
    public static readonly string[] ImageTargets = { "png", "jpg", "webp", "avif", "gif", "bmp", "tiff", "ico" };
    public static readonly string[] VideoTargets = { "mp4", "mov", "webm" };

    // Shared file kinds: see Core/FileKinds.cs.
    public static readonly string[] PhotoExtensions = FileKinds.PhotoExtensions;

    private static string Kind(string path) => FileKinds.KindOf(path);

    public static string KindOf(string path) => FileKinds.KindOf(path);
    public static bool IsRaw(string kind) => FileKinds.IsRaw(kind);
    public static bool IsVideo(string path) => FileKinds.IsVideo(path);
    public static bool IsImage(string path) => FileKinds.IsImage(path);

    public static IReadOnlyList<string> TargetsFor(string path)
    {
        string kind = Kind(path);
        string[] targets = IsVideo(path) ? VideoTargets : IsImage(path) ? ImageTargets : Array.Empty<string>();
        return targets.Where(target => target != kind).ToArray();
    }

    // Original size in pixels, or null if it can't be read.
    public static async Task<PixelSize?> MeasureAsync(string path)
    {
        try
        {
            string kind = Kind(path);
            if (kind == "svg")
                return await OnSta(() => SvgSize(path, ReadSvg(path)));
            if (IsImage(path))
            {
                var measured = await OnSta(() =>
                {
                    try
                    {
                        using var stream = File.OpenRead(path);
                        var frame = MainFrame(BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None));
                        // Phone photos are often stored sideways: what counts is how they should be shown.
                        return (PixelSize?)(Orientation(frame) >= 5
                            ? new PixelSize(frame.PixelHeight, frame.PixelWidth) : new PixelSize(frame.PixelWidth, frame.PixelHeight));
                    }
                    catch (Exception error) when (error is NotSupportedException or FileFormatException or System.Runtime.InteropServices.COMException
                        or ArgumentException or InvalidOperationException)
                    {
                        return null;
                    }
                });
                if (measured is not null)
                    return measured;
            }
            // ffprobe may "recognize" a broken file with a 0 × 0 size: treat it as unreadable.
            return await Probe(path) is { Width: > 0, Height: > 0 } probed ? probed : null;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return null;
        }
    }

    // What the panels need to know about a file before offering formats: can it be read at all,
    // does it really use transparency (null = unknown), is it an animation.
    public static async Task<ImageTraits> InspectAsync(string path)
    {
        if (!IsImage(path))
            return new ImageTraits(true, false, false);
        if (Kind(path) == "svg")
            return new ImageTraits(await MeasureAsync(path) is not null, true, false);
        try
        {
            var traits = await OnSta(() =>
            {
                try
                {
                    using var stream = File.OpenRead(path);
                    var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
                    var frame = MainFrame(decoder);
                    bool transparent = HasAlpha(frame.Format) && HasTransparentPixels(frame);
                    return (ImageTraits?)new ImageTraits(true, transparent, decoder.Frames.Count > 1 && decoder is not IconBitmapDecoder);
                }
                catch (Exception error) when (error is NotSupportedException or FileFormatException or System.Runtime.InteropServices.COMException
                    or ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
                {
                    return null;
                }
            });
            if (traits is ImageTraits found)
                return found;
        }
        catch (Exception error) when (error is not OutOfMemoryException) { }
        // Not readable by Windows (TGA, EXR, PSD…): FFmpeg may still read it, transparency unknown.
        return new ImageTraits(await MeasureAsync(path) is not null, null, false);
    }

    // Checked on a small copy: fast even on large photos, and averaging keeps transparent areas visible.
    private static bool HasTransparentPixels(BitmapSource frame)
    {
        double scale = Math.Min(1, 512.0 / Math.Max(frame.PixelWidth, frame.PixelHeight));
        BitmapSource small = scale < 1 ? ScaleClamped(frame, scale) : frame;
        var (pixels, _, _) = Bgra(small);
        for (int index = 3; index < pixels.Length; index += 4)
            if (pixels[index] < 250)
                return true;
        return false;
    }

    private static BitmapSource ScaleClamped(BitmapSource image, double scale)
    {
        int targetWidth = Math.Max(1, (int)Math.Round(image.PixelWidth * scale));
        int targetHeight = Math.Max(1, (int)Math.Round(image.PixelHeight * scale));
        return new TransformedBitmap(image, new ScaleTransform(
            (double)targetWidth / image.PixelWidth, (double)targetHeight / image.PixelHeight));
    }

    // Compresses a photo: same engine as Convert, with lower quality and no metadata.
    // If the result isn't smaller than the original, the file isn't kept.
    public static Task<Compression> CompressAsync(string source, string target, ImageQuality quality, PixelSize? size,
        string destination, CancellationToken cancellationToken = default, bool overwrite = true)
    {
        if (!IsImage(source) || Kind(source) is "svg" or "gif" or "ico")
            throw new ConversionException("Compress photo does not support SVG, GIF, or ICO.");
        return ExportImageAsync(source, target, size, destination, quality, compress: true, overwrite, cancellationToken);
    }

    public static long? Weight(string path) => ExternalTools.Weight(path);

    public static string FormatBytes(long bytes)
    {
        // The UI is in English: decimal point (1.2 MB), not comma.
        var english = CultureInfo.InvariantCulture;
        return bytes switch
        {
            < 1024 => $"{bytes} B",
            < 1024 * 1024 => (bytes / 1024.0).ToString(bytes < 10 * 1024 ? "0.#" : "0", english) + " KB",
            _ => (bytes / 1048576.0).ToString("0.#", english) + " MB"
        };
    }

    public static async Task<string> ConvertAsync(string source, string target, PixelSize? size = null, string? destination = null,
        ImageQuality? quality = null, CancellationToken cancellationToken = default, bool overwrite = true)
    {
        var result = await ExportImageAsync(source, target, size, destination ?? FreeName(source, target),
            quality ?? ImageQuality.Convert, compress: false, overwrite && destination is not null, cancellationToken).ConfigureAwait(false);
        return result.Output;
    }

    private static Task<Compression> ExportImageAsync(string source, string target, PixelSize? size, string destination,
        ImageQuality quality, bool compress, bool overwrite, CancellationToken cancellationToken) => Task.Run(async () =>
    {
        if (!IsImage(source))
            throw new ConversionException("Unsupported format.");
        long before = Weight(source) ?? throw new ConversionException("Photo missing. Add it again.");
        using var output = new StagedOutput(source, destination, target);
        try
        {
            await ConvertImage(source, output.Path, target, size, quality, cancellationToken);
            long after = output.GetSize();
            if (compress && after >= before)
            {
                string advice = target == "png" && Kind(source) != "png"
                    ? "PNG makes this photo larger. Try JPG or WEBP." : "Try a lower quality setting.";
                throw new NoGainException($"The output would be {FormatBytes(after)}, up from {FormatBytes(before)}. {advice}");
            }
            output.Commit(cancellationToken, overwrite);
            return new Compression(destination, before, after);
        }
        catch (UnauthorizedAccessException)
        {
            throw new ConversionException("Cannot write to this folder.");
        }
        catch (IOException)
        {
            throw new ConversionException("Could not save the photo. Check available disk space and close the destination file if it is open.");
        }
        catch (OutOfMemoryException)
        {
            throw new ConversionException("Not enough memory for this photo. Close other programs and try again.");
        }
        catch (Exception error) when (error is not (ConversionException or OperationCanceledException))
        {
            throw new ConversionException("Conversion failed.");
        }
    }, cancellationToken);

    private static void Delete(string file)
    {
        try { File.Delete(file); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    public static string FreeName(string source, string target, string suffix = "")
    {
        string folder = Path.GetDirectoryName(source)!;
        string name = Path.GetFileNameWithoutExtension(source) + suffix;
        string candidate = Path.Combine(folder, $"{name}.{target}");
        for (int index = 1; File.Exists(candidate); index++)
            candidate = Path.Combine(folder, $"{name} ({index}).{target}");
        return candidate;
    }

    // Reusable STA workers with active Dispatchers so WPF/WIC objects never leak Dispatchers on ThreadPool threads
    // and large batches do not spawn unbounded OS threads.
    private static readonly object staInitLock = new();
    private static Dispatcher[]? staWorkers;
    private static int staNext;
    private static readonly ThreadLocal<bool> isStaWorker = new();

    private static Dispatcher[] EnsureStaWorkers()
    {
        if (staWorkers is { } existing)
            return existing;
        lock (staInitLock)
        {
            if (staWorkers is not null)
                return staWorkers;
            var workers = new Dispatcher[2];
            for (int index = 0; index < workers.Length; index++)
            {
                using var ready = new ManualResetEventSlim();
                Dispatcher? created = null;
                var thread = new Thread(() =>
                {
                    isStaWorker.Value = true;
                    created = Dispatcher.CurrentDispatcher;
                    ready.Set();
                    Dispatcher.Run();
                }) { IsBackground = true, Name = $"Winky-STA-{index}" };
                thread.SetApartmentState(ApartmentState.STA);
                thread.Start();
                ready.Wait();
                workers[index] = created!;
            }
            staWorkers = workers;
            return workers;
        }
    }

    // WPF (SVG drawing, WIC decoding and encoding) runs on a dedicated STA worker, so the UI stays responsive.
    internal static Task<T> OnSta<T>(Func<T> work)
    {
        if (isStaWorker.Value)
        {
            try { return Task.FromResult(work()); }
            catch (Exception error) { return Task.FromException<T>(error); }
        }
        var workers = EnsureStaWorkers();
        var worker = workers[(uint)Interlocked.Increment(ref staNext) % workers.Length];
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        worker.BeginInvoke(() =>
        {
            try { result.SetResult(work()); }
            catch (Exception error) { result.SetException(error); }
        });
        return result.Task;
    }

    public static async Task<long?> EstimateImageAsync(string source, string target, PixelSize? size, ImageQuality quality,
        CancellationToken cancellationToken)
    {
        var temporary = new List<string>();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            string output = TemporaryFile(temporary, target);
            await ConvertImage(source, output, target, size, quality, cancellationToken).ConfigureAwait(false);
            return Weight(output);
        }
        finally
        {
            foreach (string file in temporary)
                Delete(file);
        }
    }

    private static async Task ConvertImage(string source, string output, string target, PixelSize? size, ImageQuality quality,
        CancellationToken cancellationToken = default)
    {
        var temporary = new List<string>();
        try
        {
            string kind = Kind(source);
            // In Compress mode PNG also goes through FFmpeg: WPF can't compress it well.
            bool viaFfmpeg = target is "webp" or "avif" || (target == "png" && quality.Compact);
            if (target == "webp" && size is null && kind == "png" && !quality.Compact && !HasColorProfile(source))
            {
                await RunFfmpeg(FfmpegImageArguments(source, output, target, quality), cancellationToken);
                return;
            }

            // WebP, AVIF and compressed PNG are written by FFmpeg from an intermediate PNG.
            // AVIF here doesn't keep transparency, so like JPG it is flattened on white.
            string encoded = viaFfmpeg ? TemporaryFile(temporary, "png") : output;
            bool softPalette = false; // set below: semi-transparent PNG already reduced to a palette by Winky
            string format = target switch { "webp" => "png", "avif" => "png-white", _ when viaFfmpeg => "png", _ => target };
            bool done = await OnSta(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var image = TryLoad(source, size);
                if (image is null)
                    return false;
                cancellationToken.ThrowIfCancellationRequested();
                Write(image);
                return true;
            });
            cancellationToken.ThrowIfCancellationRequested();
            if (!done)
            {
                // Formats Windows can't open (TGA, EXR, PSD, QOI…): FFmpeg decodes them first.
                string decoded = TemporaryFile(temporary, "png");
                try
                {
                    await RunFfmpeg(new[] { "-i", source, "-frames:v", "1", "-update", "1", decoded }, cancellationToken);
                }
                catch (ConversionException) when (HasFfmpeg)
                {
                    throw new ConversionException(MissingCodec(kind));
                }
                await OnSta(() =>
                {
                    var image = TryLoad(decoded, size) ?? throw new ConversionException(MissingCodec(kind));
                    cancellationToken.ThrowIfCancellationRequested();
                    Write(image);
                    return true;
                });
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (viaFfmpeg)
                await RunFfmpeg(softPalette
                    ? new[] { "-i", encoded, "-frames:v", "1", "-update", "1", "-compression_level", "9", output }
                    : FfmpegImageArguments(encoded, output, target, quality), cancellationToken);

            void Write(BitmapSource image)
            {
                // FFmpeg's palette knows only "visible" and "invisible": soft edges (hair, shadows, cutouts) would turn jagged.
                if (target == "png" && quality.PngColors > 0 && HasAlpha(image.Format))
                {
                    var (pixels, width, height) = Bgra(image);
                    if (AlphaPalette.HasSoftAlpha(pixels))
                    {
                        AlphaPalette.WritePng(pixels, width, height, image.DpiX, image.DpiY, quality.PngColors, encoded, cancellationToken);
                        softPalette = true;
                        return;
                    }
                }
                Encode(image, encoded, format, quality);
            }
        }
        finally
        {
            foreach (string file in temporary)
                Delete(file);
        }
    }

    // PNG with its own color profile (Mac screenshots, wide-gamut photos). FFmpeg would copy the numbers and drop the
    // profile, changing the colors; reading it through Windows converts them.
    private static bool HasColorProfile(string png)
    {
        using var reader = new BinaryReader(File.OpenRead(png));
        var stream = reader.BaseStream;
        if (stream.Length < 8)
            return true; // Truncated or non-PNG file: fall back to WPF decoder rather than sending raw bytes to FFmpeg.
        ReadOnlySpan<byte> signature = new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 };
        if (!reader.ReadBytes(8).AsSpan().SequenceEqual(signature))
            return true;
        while (stream.Position + 8 <= stream.Length)
        {
            uint length = System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(reader.ReadUInt32());
            string name = System.Text.Encoding.ASCII.GetString(reader.ReadBytes(4));
            if (name is "iCCP" or "IDAT")
                return name == "iCCP";
            long next = stream.Position + length + 4L;
            if (next > stream.Length)
                return true;
            stream.Position = next;
        }
        return false;
    }

    private static string[] FfmpegImageArguments(string input, string output, string target, ImageQuality quality) => target switch
    {
        "avif" => new[] { "-i", input, "-frames:v", "1", "-c:v", "libaom-av1", "-still-picture", "1",
            "-crf", quality.AvifCrf.ToString(CultureInfo.InvariantCulture), "-cpu-used", "6",
            "-pix_fmt", quality.Compact ? "yuv420p" : "yuv444p", output },
        // PNG: lossless with maximum compression, or reduced to an N-color palette (like pngquant).
        "png" when quality.PngColors > 0 => new[] { "-i", input, "-frames:v", "1", "-update", "1", "-vf",
            $"split[a][b];[a]palettegen=max_colors={quality.PngColors}:reserve_transparent=1[p];[b][p]paletteuse=dither=sierra2_4a",
            "-compression_level", "9", output },
        "png" => new[] { "-i", input, "-frames:v", "1", "-update", "1", "-compression_level", "9", "-pred", "mixed", output },
        _ => new[] { "-i", input, "-frames:v", "1", "-c:v", "libwebp", "-quality", quality.Webp.ToString(CultureInfo.InvariantCulture),
            "-compression_level", quality.Compact ? "6" : "4", output }
    };

    private static string MissingCodec(string kind) => kind switch
    {
        "heic" => "Install HEIF Image Extensions from the Microsoft Store to open HEIC photos.",
        "avif" => "Install AV1 Video Extension from the Microsoft Store to open AVIF photos.",
        _ when FileKinds.IsRaw(kind) => "Install Raw Image Extension from the Microsoft Store to open RAW files.",
        _ => "Could not read this image."
    };

    private static string TemporaryFile(List<string> temporary, string extension)
    {
        string folder = AppPaths.Temp;
        Directory.CreateDirectory(folder);
        string file = Path.Combine(folder, $"{Guid.NewGuid():N}.{extension}");
        temporary.Add(file);
        return file;
    }

    internal static Task<(byte[] Pixels, int Width, int Height)?> TryReadAiPixelsAsync(
        string source, Func<PixelSize, bool> fits, string tooLarge, CancellationToken cancellationToken = default) => OnSta<(byte[], int, int)?>(() =>
    {
        cancellationToken.ThrowIfCancellationRequested();
        var image = TryLoad(source, null);
        if (image is null)
            return null;

        int width = image.PixelWidth, height = image.PixelHeight;
        if (!fits(new PixelSize(width, height)))
            throw new ConversionException(tooLarge);
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            var pixels = new byte[(long)width * height * 4];
            BitmapSource bgra = image.Format == PixelFormats.Bgra32 ? image :
                new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
            bgra.CopyPixels(pixels, width * 4, 0);
            return (pixels, width, height);
        }
        catch (Exception error) when (error is NotSupportedException or ArgumentException or InvalidOperationException
            or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    });

    // Image ready at the requested size, or null if Windows can't open the file.
    private static BitmapSource? TryLoad(string path, PixelSize? size)
    {
        if (Kind(path) == "svg")
            return RenderSvg(path, size);
        BitmapSource image;
        try
        {
            using var stream = File.OpenRead(path);
            var frame = MainFrame(BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad));
            if (frame.PixelWidth < 1 || frame.PixelHeight < 1)
                return null;
            image = Upright(frame);
        }
        catch (Exception error) when (error is NotSupportedException or FileFormatException or System.Runtime.InteropServices.COMException
            or ArgumentException or InvalidOperationException or OverflowException)
        {
            return null;
        }
        if (size is not PixelSize wanted || (wanted.Width == image.PixelWidth && wanted.Height == image.PixelHeight))
            return image;
        return new TransformedBitmap(image, new ScaleTransform(
            (double)wanted.Width / image.PixelWidth, (double)wanted.Height / image.PixelHeight));
    }

    // An icon holds the same picture at several sizes, smallest first for Windows: the one to use is the largest.
    // Everything else starts from its first frame or page.
    internal static BitmapFrame MainFrame(BitmapDecoder decoder) => decoder is IconBitmapDecoder
        ? decoder.Frames.OrderByDescending(frame => (long)frame.PixelWidth * frame.PixelHeight).ThenByDescending(frame => frame.Format.BitsPerPixel).First()
        : decoder.Frames[0];

    // EXIF orientation (tag 274): 1 = upright, 2–8 = mirrored and/or rotated. WPF doesn't apply it
    // and metadata isn't copied to the new file, so without this fix phone photos would come out sideways.
    internal static int Orientation(BitmapFrame frame)
    {
        try
        {
            return frame.Metadata is BitmapMetadata metadata && metadata.GetQuery("System.Photo.Orientation") is ushort value
                && value is >= 1 and <= 8 ? value : 1;
        }
        catch (Exception error) when (error is NotSupportedException or InvalidOperationException or ArgumentException
            or System.Runtime.InteropServices.COMException)
        {
            return 1;
        }
    }

    private static BitmapSource Upright(BitmapFrame frame) => Upright(frame, Orientation(frame));

    internal static BitmapSource Upright(BitmapSource frame, int orientation)
    {
        if (orientation == 1)
            return frame;
        var steps = new TransformGroup();
        if (orientation is 3 or 5 or 6 or 7 or 8)
            steps.Children.Add(new RotateTransform(orientation switch { 3 => 180, 8 => 270, _ => 90 }));
        if (orientation is 2 or 5)
            steps.Children.Add(new ScaleTransform(-1, 1));
        if (orientation is 4 or 7)
            steps.Children.Add(new ScaleTransform(1, -1));
        return new TransformedBitmap(frame, steps);
    }

    private static void Encode(BitmapSource image, string output, string target, ImageQuality quality)
    {
        // Compress works at 8 bits per channel: a 16-bit PNG or TIFF wouldn't get smaller.
        if (quality.Compact && image.Format != PixelFormats.Bgr32 && image.Format != PixelFormats.Bgra32)
            image = new FormatConvertedBitmap(image, HasAlpha(image.Format) ? PixelFormats.Bgra32 : PixelFormats.Bgr32, null, 0);
        // JPG and BMP have no transparency: without a white background transparent areas would turn black.
        if (target is "jpg" or "bmp" or "png-white")
            image = OnWhite(image);
        if (target == "png-white")
            target = "png";

        using var file = new FileStream(output, FileMode.CreateNew);
        if (target == "ico")
        {
            WriteIcon(image, file);
            return;
        }
        BitmapEncoder encoder = target switch
        {
            "png" => new PngBitmapEncoder(),
            "jpg" => new JpegBitmapEncoder { QualityLevel = quality.Jpeg },
            "bmp" => new BmpBitmapEncoder(),
            "gif" => new GifBitmapEncoder(),
            "tiff" => new TiffBitmapEncoder { Compression = TiffCompressOption.Lzw },
            _ => throw new ConversionException("Unsupported format.")
        };
        encoder.Frames.Add(BitmapFrame.Create(image));
        encoder.Save(file);
    }

    // Palette formats can have transparent colors: when in doubt the alpha channel is kept.
    private static bool HasAlpha(PixelFormat format) =>
        format == PixelFormats.Bgra32 || format == PixelFormats.Pbgra32 || format == PixelFormats.Rgba64 || format == PixelFormats.Prgba64
        || format == PixelFormats.Rgba128Float || format == PixelFormats.Prgba128Float || format == PixelFormats.Indexed1 || format == PixelFormats.Indexed2
        || format == PixelFormats.Indexed4 || format == PixelFormats.Indexed8;

    private static (byte[] Pixels, int Width, int Height) Bgra(BitmapSource image)
    {
        BitmapSource converted = image.Format == PixelFormats.Bgra32 ? image :
            new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
        int width = converted.PixelWidth, height = converted.PixelHeight;
        long total = (long)width * height * 4;
        if (total <= 0 || total > Array.MaxLength || (long)width * 4 > int.MaxValue)
            throw new ConversionException("Photo is too large to process.");
        var pixels = new byte[(int)total];
        converted.CopyPixels(pixels, width * 4, 0);
        return (pixels, width, height);
    }

    private static BitmapSource OnWhite(BitmapSource image)
    {
        if (!HasAlpha(image.Format) && (image.Format == PixelFormats.Bgr24 || image.Format == PixelFormats.Bgr32 ||
            image.Format == PixelFormats.Rgb24 || image.Format == PixelFormats.Gray8))
            return image;
        var (pixels, width, height) = Bgra(image);
        Parallel.For(0, height, y =>
        {
            int start = y * width * 4, end = start + width * 4;
            for (int index = start; index < end; index += 4)
            {
                int alpha = pixels[index + 3];
                if (alpha == 255)
                    continue;
                if (alpha == 0)
                {
                    pixels[index] = 255;
                    pixels[index + 1] = 255;
                    pixels[index + 2] = 255;
                }
                else
                {
                    int inv = 255 * (255 - alpha);
                    for (int channel = 0; channel < 3; channel++)
                    {
                        int v = pixels[index + channel] * alpha + inv;
                        pixels[index + channel] = (byte)((v + 1 + (v >> 8)) >> 8);
                    }
                }
                pixels[index + 3] = 255;
            }
        });
        return BitmapSource.Create(width, height, image.DpiX, image.DpiY, PixelFormats.Bgr32, null, pixels, width * 4);
    }

    // Icon of at most 256 px, square, with the image centered on a transparent background (PNG inside ICO).
    private static void WriteIcon(BitmapSource image, Stream output)
    {
        double scale = Math.Min(1, 256.0 / Math.Max(image.PixelWidth, image.PixelHeight));
        BitmapSource scaled = scale < 1 ? ScaleClamped(image, scale) : image;
        var (pixels, width, height) = Bgra(scaled);
        int side = Math.Max(width, height);
        var square = new byte[side * side * 4];
        int left = (side - width) / 2, top = (side - height) / 2;
        for (int row = 0; row < height; row++)
            Buffer.BlockCopy(pixels, row * width * 4, square, ((row + top) * side + left) * 4, width * 4);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(side, side, 96, 96, PixelFormats.Bgra32, null, square, side * 4)));
        using var png = new MemoryStream();
        encoder.Save(png);

        using var writer = new BinaryWriter(output);
        writer.Write((short)0);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write((byte)(side >= 256 ? 0 : side));
        writer.Write((byte)(side >= 256 ? 0 : side));
        writer.Write((byte)0);
        writer.Write((byte)0);
        writer.Write((short)1);
        writer.Write((short)32);
        writer.Write((int)png.Length);
        writer.Write(22);
        writer.Write(png.ToArray());
    }

    // ---- SVG ----

    private static DrawingGroup ReadSvg(string path)
    {
        try
        {
            var reader = new FileSvgReader(new WpfDrawingSettings { IncludeRuntime = false, TextAsGeometry = false });
            return reader.Read(path) ?? throw new ConversionException("Could not read the SVG.");
        }
        catch (Exception error) when (error is not ConversionException)
        {
            throw new ConversionException("Could not read the SVG.");
        }
    }

    // Area to draw: the file's width/height, otherwise the viewBox, otherwise the drawing bounds.
    private static Rect SvgFrame(string path, DrawingGroup drawing)
    {
        double? width = null, height = null;
        double[]? box = null;
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null };
        try
        {
            using var reader = XmlReader.Create(path, settings);
            if (reader.MoveToContent() == XmlNodeType.Element)
            {
                width = Length(reader.GetAttribute("width"));
                height = Length(reader.GetAttribute("height"));
                var numbers = (reader.GetAttribute("viewBox") ?? "").Split(new[] { ' ', ',', '\t', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries);
                if (numbers.Length == 4 && numbers.All(n => double.TryParse(n, NumberStyles.Float, CultureInfo.InvariantCulture, out _)))
                    box = numbers.Select(n => double.Parse(n, CultureInfo.InvariantCulture)).ToArray();
            }
        }
        catch (XmlException) { }
        if (width > 0 && height > 0)
            return new Rect(0, 0, width.Value, height.Value);
        if (box is { } b && b[2] > 0 && b[3] > 0)
            return new Rect(b[0], b[1], b[2], b[3]);
        var bounds = drawing.Bounds;
        return bounds.IsEmpty || bounds.Width <= 0 || bounds.Height <= 0 ? new Rect(0, 0, 512, 512) : bounds;
    }

    private static double? Length(string? value)
    {
        var match = Regex.Match(value?.Trim() ?? "", @"^([0-9.]+(?:[eE][-+]?[0-9]+)?)\s*(px|pt|mm|cm|in)?$");
        if (!match.Success || !double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double number))
            return null;
        return number * match.Groups[2].Value switch { "pt" => 96 / 72.0, "mm" => 96 / 25.4, "cm" => 96 / 2.54, "in" => 96, _ => 1 };
    }

    private static PixelSize SvgSize(string path, DrawingGroup drawing) => FitFrame(SvgFrame(path, drawing), MaxSide);

    private static PixelSize FitFrame(Rect frame, int maxSide)
    {
        double width = Math.Max(1, double.IsFinite(frame.Width) ? frame.Width : 512);
        double height = Math.Max(1, double.IsFinite(frame.Height) ? frame.Height : 512);
        double scale = Math.Min(1, maxSide / Math.Max(width, height));
        return new PixelSize(Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)));
    }

    private static PixelSize Fit(PixelSize size, int maxSide)
    {
        int width = Math.Max(1, size.Width), height = Math.Max(1, size.Height);
        double scale = Math.Min(1, (double)maxSide / Math.Max(width, height));
        return new PixelSize(Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)));
    }

    // Draws an SVG as a transparent bitmap. Must be called on an STA thread.
    public static BitmapSource RenderSvg(string path, PixelSize? size, int maxSide = MaxSide)
    {
        var drawing = ReadSvg(path);
        var frame = SvgFrame(path, drawing);
        var target = size is PixelSize wanted ? Fit(wanted, maxSide) : FitFrame(frame, maxSide);
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            context.PushTransform(new ScaleTransform(target.Width / frame.Width, target.Height / frame.Height));
            context.PushTransform(new TranslateTransform(-frame.X, -frame.Y));
            context.DrawDrawing(drawing);
        }
        var bitmap = new RenderTargetBitmap(target.Width, target.Height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    // ---- Video and FFmpeg ----

    public static async Task<VideoInfo> ProbeVideoAsync(string path, CancellationToken cancellationToken = default)
    {
        var (code, output, errors) = await Run(FindTool("ffprobe.exe"), new[] { "-v", "error", "-select_streams", "V:0",
            "-show_entries", "stream=width,height,duration:stream_side_data=rotation:format=duration", "-of", "json", Path.GetFullPath(path) },
            cancellationToken).ConfigureAwait(false);
        if (code != 0)
        {
            Debug.WriteLine(errors);
            throw new ConversionException("Could not read the video.");
        }

        try
        {
            using var probe = JsonDocument.Parse(output);
            var root = probe.RootElement;
            if (!root.TryGetProperty("streams", out var streams) || streams.ValueKind != JsonValueKind.Array || streams.GetArrayLength() == 0)
                throw new ConversionException("This file does not contain a video track.");
            var stream = streams[0];
            if (!stream.TryGetProperty("width", out var widthEl) || !stream.TryGetProperty("height", out var heightEl)
                || !widthEl.TryGetInt32(out int width) || !heightEl.TryGetInt32(out int height)
                || width <= 0 || height <= 0)
                throw new ConversionException("Could not read the video dimensions.");

            // Phone videos are stored lying down with a rotation: the size shown is the one people see.
            if (stream.TryGetProperty("side_data_list", out var sides) && sides.ValueKind == JsonValueKind.Array
                && sides.EnumerateArray().Any(side => side.TryGetProperty("rotation", out var turn)
                    && turn.TryGetDouble(out double degrees) && Math.Abs(degrees) % 180 == 90))
                (width, height) = (height, width);
            double? duration = ProbeDuration(stream);
            if (duration is null && root.TryGetProperty("format", out var format))
                duration = ProbeDuration(format);
            return new VideoInfo(new PixelSize(width, height), duration);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            throw new ConversionException("Could not read the video.");
        }
    }

    // Convert only changes the container when the tracks already fit it (H.264 + AAC into MP4/MOV, the usual MOV ↔ MP4):
    // the tracks are copied as they are. Seconds instead of minutes, and no quality lost to re-encoding.
    // Compress always re-encodes, since getting smaller is the point.
    public static async Task<bool> CanRemuxAsync(string source, string target, CancellationToken cancellationToken = default)
    {
        if (target is not ("mp4" or "mov") || KindOf(source) is not ("mp4" or "m4v" or "mov" or "mkv"))
            return false;
        var (code, output, _) = await Run(FindTool("ffprobe.exe"), new[] { "-v", "error",
            "-show_entries", "stream=codec_type,codec_name,pix_fmt,width,height:stream_disposition=attached_pic",
            "-of", "json", Path.GetFullPath(source) }, cancellationToken).ConfigureAwait(false);
        if (code != 0)
            return false;
        try
        {
            using var probe = JsonDocument.Parse(output);
            if (!probe.RootElement.TryGetProperty("streams", out var streams))
                return false;
            JsonElement? video = null, audio = null;
            foreach (var stream in streams.EnumerateArray())
            {
                string? type = stream.TryGetProperty("codec_type", out var value) ? value.GetString() : null;
                bool picture = stream.TryGetProperty("disposition", out var disposition)
                    && disposition.TryGetProperty("attached_pic", out var attached)
                    && attached.TryGetInt32(out int attachedValue) && attachedValue == 1;
                if (type == "video" && !picture)
                    video ??= stream;
                else if (type == "audio")
                    audio ??= stream;
            }
            static string? Text(JsonElement? stream, string key) =>
                stream is JsonElement element && element.TryGetProperty(key, out var value) ? value.GetString() : null;
            static int Number(JsonElement? stream, string key) =>
                stream is JsonElement element && element.TryGetProperty(key, out var value) && value.TryGetInt32(out int number) ? number : 1;
            return Text(video, "codec_name") == "h264" && Text(video, "pix_fmt") is "yuv420p" or "yuvj420p"
                && Number(video, "width") % 2 == 0 && Number(video, "height") % 2 == 0
                && (audio is null || Text(audio, "codec_name") == "aac");
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    private static string[] RemuxArguments(string source, string output) => new[] { "-hide_banner", "-loglevel", "error",
        "-nostdin", "-n", "-xerror", "-nostats", "-progress", "pipe:1", "-i", source, "-map", "0:V:0", "-map", "0:a:0?",
        "-c", "copy", "-movflags", "+faststart", output };

    private static double? ProbeDuration(JsonElement entries) =>
        entries.TryGetProperty("duration", out var value)
        && double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds)
        && double.IsFinite(seconds) && seconds > 0 ? seconds : null;

    public static Task<Compression> ExportVideoAsync(string source, string target, VideoQuality quality,
        bool compress, string destination, IProgress<int>? progress, CancellationToken cancellationToken, bool overwrite = true) => Task.Run(async () =>
    {
        if (!IsVideo(source) || !VideoTargets.Contains(target))
            throw new ConversionException("Unsupported video format.");
        string output = Path.GetFullPath(destination);
        source = Path.GetFullPath(source);
        if (string.Equals(output, source, StringComparison.OrdinalIgnoreCase))
            throw new ConversionException("Choose a different name from the original.");

        long before = Weight(source) ?? throw new ConversionException("Video missing. Add it again.");
        string? outputDir = Path.GetDirectoryName(output);
        if (string.IsNullOrEmpty(outputDir) || Directory.Exists(output))
            throw new ConversionException("Choose a valid destination file.");
        string temporary = Path.Combine(outputDir, $".winky-{Guid.NewGuid():N}.{target}");
        Unfinished.Add(temporary);
        try
        {
            var info = await ProbeVideoAsync(source, cancellationToken).ConfigureAwait(false);
            bool remux = !compress && await CanRemuxAsync(source, target, cancellationToken).ConfigureAwait(false);
            int lastPercent = -1;
            bool wroteVideoFrames = false;
            var (code, _, errors) = await Run(FindTool("ffmpeg.exe"),
                remux ? RemuxArguments(source, temporary) : VideoArguments(source, temporary, target, quality),
                cancellationToken, line =>
                {
                    const string framesKey = "frame=";
                    if (line.StartsWith(framesKey, StringComparison.Ordinal)
                        && long.TryParse(line.AsSpan(framesKey.Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out long frames)
                        && frames > 0)
                        wroteVideoFrames = true;

                    const string key = "out_time_us=";
                    if (progress is null || info.DurationSeconds is not double duration || !line.StartsWith(key, StringComparison.Ordinal)
                        || !long.TryParse(line.AsSpan(key.Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out long microseconds))
                        return;
                    int percent = (int)Math.Clamp(microseconds / (duration * 10_000), 0, 99);
                    if (percent <= lastPercent)
                        return;
                    lastPercent = percent;
                    progress.Report(percent);
                }).ConfigureAwait(false);
            if (code != 0 || !wroteVideoFrames || Weight(temporary) is not long after || after <= 0)
            {
                Debug.WriteLine(errors);
                throw new ConversionException("Video export failed.");
            }
            await ProbeVideoAsync(temporary, cancellationToken).ConfigureAwait(false);
            if (compress && after >= before)
                throw new NoGainException($"The output would be {FormatBytes(after)}, up from {FormatBytes(before)}. Try a lower quality setting.");

            cancellationToken.ThrowIfCancellationRequested();
            // The temporary file is in the same folder: replacing happens with a single rename.
            File.Move(temporary, output, overwrite);
            return new Compression(output, before, after);
        }
        catch (UnauthorizedAccessException)
        {
            throw new ConversionException("Cannot write to this folder or replace the file.");
        }
        catch (IOException)
        {
            throw new ConversionException("Could not save the video. Check available disk space and close the destination file if it is open.");
        }
        finally
        {
            Delete(temporary);
            Unfinished.Remove(temporary);
        }
    }, cancellationToken);

    public static async Task<VideoSizeEstimate?> EstimateVideoAsync(string source, string target, VideoQuality quality,
        VideoInfo info, CancellationToken cancellationToken, bool compress = true)
    {
        // Tracks copied as they are: about the original's size.
        if (!compress && await CanRemuxAsync(source, target, cancellationToken).ConfigureAwait(false) && Weight(source) is long same)
            return new VideoSizeEstimate(same, same, same);
        if (info.DurationSeconds is not double duration)
            return null;

        const double sampleSeconds = 1.5;
        var temporary = new List<string>();
        try
        {
            double[] starts = duration <= 5 ? new[] { 0.0 } : new[] { 1.0 / 6, 0.5, 5.0 / 6 };
            var samples = new List<double>(starts.Length);
            long totalBytes = 0;
            double totalSeconds = 0;
            foreach (double point in starts)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string output = TemporaryFile(temporary, target);
                (double Start, double Duration)? segment = duration <= 5 ? null : (duration * point - sampleSeconds / 2, sampleSeconds);
                var (code, _, _) = await Run(FindTool("ffmpeg.exe"),
                    VideoArguments(source, output, target, quality, segment), cancellationToken).ConfigureAwait(false);
                if (code != 0 || Weight(output) is not long bytes || bytes <= 0)
                    return null;
                if (segment is null)
                    return new VideoSizeEstimate(bytes, bytes, bytes);
                var sample = await ProbeVideoAsync(output, cancellationToken).ConfigureAwait(false);
                if (sample.DurationSeconds is not double encodedSeconds)
                    return null;
                samples.Add(bytes / encodedSeconds * duration);
                totalBytes += bytes;
                totalSeconds += encodedSeconds;
            }

            double lower = samples.Min(), upper = samples.Max();
            return upper < long.MaxValue && lower >= 1
                ? new VideoSizeEstimate((long)Math.Round(totalBytes / totalSeconds * duration),
                    (long)Math.Floor(lower), (long)Math.Ceiling(upper)) : null;
        }
        finally
        {
            foreach (string file in temporary)
                Delete(file);
        }
    }

    private static string[] VideoArguments(string source, string output, string target, VideoQuality quality,
        (double Start, double Duration)? segment = null)
    {
        var arguments = new List<string> { "-hide_banner", "-loglevel", "error", "-nostdin", "-n", "-xerror",
            "-nostats", "-progress", "pipe:1" };
        if (segment is { } sample)
            arguments.AddRange(new[] { "-ss", sample.Start.ToString("0.######", CultureInfo.InvariantCulture) });
        arguments.AddRange(new[] { "-i", source, "-map", "0:V:0", "-map", "0:a:0?",
            "-vf", "scale=ceil(iw/2)*2:ceil(ih/2)*2:flags=lanczos", "-pix_fmt", "yuv420p" });
        if (segment is { } limit)
            arguments.AddRange(new[] { "-t", limit.Duration.ToString(CultureInfo.InvariantCulture) });
        switch (target)
        {
            case "mp4":
            case "mov":
                arguments.AddRange(new[] { "-c:v", "libx264", "-preset", "medium",
                    "-crf", quality.H264Crf.ToString(CultureInfo.InvariantCulture), "-c:a", "aac",
                    "-b:a", quality.AacKbps.ToString(CultureInfo.InvariantCulture) + "k", "-movflags", "+faststart" });
                break;
            case "webm":
                arguments.AddRange(new[] { "-c:v", "libvpx-vp9", "-crf", quality.Vp9Crf.ToString(CultureInfo.InvariantCulture),
                    "-b:v", "0", "-row-mt", "1", "-cpu-used", "4", "-c:a", "libopus",
                    // Opus refuses the "side" surround layout of most films (AC3): the nearest one it knows is used.
                    "-af", "aformat=channel_layouts=mono|stereo|3.0|quad|5.0|5.1|6.1|7.1",
                    "-b:a", quality.OpusKbps.ToString(CultureInfo.InvariantCulture) + "k" });
                break;
            default:
                throw new ConversionException("Unsupported format.");
        }
        arguments.Add(output);
        return arguments.ToArray();
    }

    // Finding and starting external programs: see Core/ExternalTools.cs.
    internal static string? FindTool(string name) => ExternalTools.Find(name);
    internal static string FfmpegSetup => ExternalTools.FfmpegSetup;
    internal static bool HasFfmpeg => ExternalTools.HasFfmpeg;
    internal static string? VideoSetupMessage => ExternalTools.VideoSetupMessage;

    private static async Task<PixelSize?> Probe(string path)
    {
        var (code, text, _) = await Run(FindTool("ffprobe.exe"), new[] { "-v", "error", "-select_streams", "v:0",
            "-show_entries", "stream=width,height", "-of", "csv=p=0:s=x", path });
        var match = Regex.Match(text, @"(\d+)x(\d+)");
        return code == 0 && match.Success
            ? new PixelSize(int.Parse(match.Groups[1].Value), int.Parse(match.Groups[2].Value)) : null;
    }

    // WebP straight from pixels in memory (BGRA): no PNG to write and read back in between.
    internal static Task EncodeWebpAsync(byte[] pixels, int width, int height, bool alpha, string output, CancellationToken cancellationToken) =>
        RunFfmpeg(new[] { "-f", "rawvideo", "-pixel_format", alpha ? "bgra" : "bgr0", "-video_size", $"{width}x{height}", "-i", "pipe:0",
            "-frames:v", "1", "-c:v", "libwebp", "-quality", ImageQuality.Convert.Webp.ToString(CultureInfo.InvariantCulture),
            // Effort 4 takes from 2 to 6 times as long on a large picture, for a file only ~4% smaller.
            "-compression_level", "2", output }, cancellationToken, async input =>
            {
                for (long at = 0; at < pixels.LongLength; at += 1 << 24)
                    await input.WriteAsync(pixels.AsMemory((int)at, (int)Math.Min(1 << 24, pixels.LongLength - at)), cancellationToken).ConfigureAwait(false);
            });

    private static async Task RunFfmpeg(IEnumerable<string> arguments, CancellationToken cancellationToken = default,
        Func<Stream, Task>? writeInput = null)
    {
        var (code, _, errors) = await ExternalTools.Run(FindTool("ffmpeg.exe"),
            new[] { "-hide_banner", "-loglevel", "error", "-nostdin", "-n" }.Concat(arguments), cancellationToken, writeInput: writeInput);
        if (code == 0)
            return;
        Debug.WriteLine(errors);
        throw new ConversionException("Conversion failed.");
    }

    internal static Task<(int Code, string Output, string Errors)> Run(string? tool, IEnumerable<string> arguments,
        CancellationToken cancellationToken = default, Action<string>? onOutputLine = null, bool killTree = false) =>
        ExternalTools.Run(tool, arguments, cancellationToken, onOutputLine, killTree);
}
