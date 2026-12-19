using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace Winky;

internal readonly record struct Upscale(string Output, PixelSize Size, bool OnGpu);

internal enum UpscaleModel { Fast, Detailed }

// Local upscaling with the WinkyUpscaler models (PLKSR ×4 in ONNX, input "lr" RGB 0..1),
// on the GPU (DirectML) or on the CPU. Fast = PLKSR-lite (0.55 M parameters, distilled from 3M),
// Detailed = PLKSR-3M. Reading and writing go through the app's codec (Convert's decoders and EXIF handling).
internal static class Upscaler
{
    public static readonly string[] Targets = { "png", "jpg", "webp" };
    public const long MaxPixels = 150_000_000;
    // Fixed tiles (same shape for the GPU) with a context margin that is then discarded: no seams.
    // 384 px tiles as in the tests on a GTX 1660 Ti (FP32).
    private static readonly (string File, string Input, int Core, int Margin)[] Models =
    {
        ("WinkyUpscaler-Fast_x4.onnx", "lr", 384, 32),
        ("WinkyUpscaler-Detailed_x4.onnx", "lr", 384, 32)
    };
    public static bool PreferCpu { get => AiSession.Upscaling.PreferCpu; set => AiSession.Upscaling.PreferCpu = value; }

    public static bool Supports(string path) => FileKinds.IsImage(path) && FileKinds.KindOf(path) != "svg";

    public static bool Fits(PixelSize size, int factor) =>
        (long)size.Width * factor <= FileKinds.MaxSide && (long)size.Height * factor <= FileKinds.MaxSide
        && (long)size.Width * size.Height * factor * factor <= MaxPixels;

    // Time estimate measured on a GTX 1660 Ti and its CPU: only meant to give an idea before starting.
    public static int EstimateSeconds(PixelSize size, int factor, UpscaleModel model)
    {
        double megapixels = (double)size.Width * size.Height / 1e6;
        double perMegapixel = (model, PreferCpu) switch
        {
            (UpscaleModel.Fast, false) => 0.6,
            (UpscaleModel.Detailed, false) => 2.8,
            (UpscaleModel.Fast, true) => 8,
            _ => 55
        };
        return (int)Math.Ceiling(1 + megapixels * perMegapixel + megapixels * factor * factor * 0.06);
    }

    // Opens the model while options and destination are chosen (as Remove background does), so after the click
    // only the work is left. On the GPU the first run of a tile shape also compiles shaders: one blank tile does it now.
    public static Task Warm(UpscaleModel model, CancellationToken cancellationToken) => Task.Run(async () =>
    {
        if ((uint)model >= (uint)Models.Length)
            return;
        try { await AiSession.Gate.WaitAsync(cancellationToken); }
        catch (OperationCanceledException) { return; }
        try
        {
            var (file, inputName, core, margin) = Models[(int)model];
            if (AiSession.Upscaling.IsLoaded(file) || cancellationToken.IsCancellationRequested)
                return;
            AiSession.Upscaling.Prepare(file);
            if (AiSession.OnGpu && !cancellationToken.IsCancellationRequested)
            {
                int tile = core + 2 * margin;
                using var warm = AiSession.Upscaling.Run(inputName, new DenseTensor<float>(new[] { 1, 3, tile, tile }));
            }
        }
        catch (Exception error)
        {
            // Only a head start: the real job opens the model again and reports any error.
            System.Diagnostics.Debug.WriteLine(error);
        }
        finally
        {
            AiSession.Done();
            AiSession.Gate.Release();
        }
    });

    // Progress: from 0 to 1 while enlarging, then 1 while saving.
    public static Task<Upscale> UpscaleAsync(string source, int factor, string target, string destination, UpscaleModel model,
        IProgress<double>? progress, CancellationToken cancellationToken = default, bool overwrite = true) => Task.Run(async () =>
    {
        if (factor is not (2 or 4))
            throw new ConversionException("Choose ×2 or ×4.");
        if ((uint)model >= (uint)Models.Length)
            throw new ConversionException("Unsupported upscaling model.");
        await AiSession.Gate.WaitAsync(cancellationToken);
        try
        {
            using var output = new StagedOutput(source, destination, target);
            string tooLarge = factor == 4 ? "Photo is too large for ×4. Try ×2." : "Photo is too large to upscale.";
            var (pixels, width, height) = await ImageCodec.Current.ReadAsync(source, size => Fits(size, factor), tooLarge, cancellationToken);

            var result = Enlarge(pixels, width, height, factor, model, progress, cancellationToken);
            var size = new PixelSize(width * factor, height * factor);
            bool alpha = HasTransparency(pixels);
            if (alpha)
                CopyAlpha(pixels, width, height, result, size);
            pixels = null!;

            cancellationToken.ThrowIfCancellationRequested();
            // JPG has no transparency: as in Convert, transparent areas become white.
            if (target == "jpg" && alpha)
                FlattenOnWhite(result, size.Width, size.Height, result);
            await ImageCodec.Current.WriteAsync(result, size.Width, size.Height, alpha && target != "jpg", output.Path, target,
                null, cancellationToken);
            output.GetSize();
            output.Commit(cancellationToken, overwrite);
            return new Upscale(destination, size, AiSession.OnGpu);
        }
        catch (Exception error) when (error is not (ConversionException or OperationCanceledException))
        {
            throw new ConversionException(error switch
            {
                OutOfMemoryException => "Not enough memory. Try ×2 or a smaller photo.",
                UnauthorizedAccessException => "Cannot write to this folder.",
                FileNotFoundException => "Photo missing. Add it again.",
                IOException => "Could not save the photo. Check available disk space and close the destination file if it is open.",
                _ => "Upscaling failed."
            });
        }
        finally
        {
            AiSession.Done();
            AiSession.Gate.Release();
        }
    }, cancellationToken);

    // ---- Model ----

    // The model always works at ×4; for ×2 each 2×2 block of the result is averaged.
    private static byte[] Enlarge(byte[] source, int width, int height, int factor, UpscaleModel model, IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        AiSession.Upscaling.Prepare(Models[(int)model].File);
        var (_, inputName, core, margin) = Models[(int)model];
        // A small photo isn't stretched to the full tile: it's processed at its own size.
        int coreWidth = Math.Min(core, width), coreHeight = Math.Min(core, height);
        int tileWidth = coreWidth + 2 * margin, tileHeight = coreHeight + 2 * margin;
        int outWidth = width * factor;
        var output = new byte[(long)outWidth * height * factor * 4];
        int columns = (width + coreWidth - 1) / coreWidth, rows = (height + coreHeight - 1) / coreHeight;
        int step = 4 / factor, plane = tileWidth * tileHeight, bigWidth = tileWidth * 4, bigPlane = bigWidth * tileHeight * 4;
        var input = new DenseTensor<float>(new[] { 1, 3, tileHeight, tileWidth });
        var buffer = input.Buffer;
        int done = 0;
        const float inv255 = 1f / 255f;
        float outputScale = 255f / (step * step);
        for (int row = 0; row < rows; row++)
            for (int column = 0; column < columns; column++)
            {
                int left = column * coreWidth, top = row * coreHeight;
                Parallel.For(0, tileHeight, y =>
                {
                    var span = buffer.Span;
                    int sy = Math.Clamp(top - margin + y, 0, height - 1);
                    for (int x = 0; x < tileWidth; x++)
                    {
                        int sx = Math.Clamp(left - margin + x, 0, width - 1);
                        long at = ((long)sy * width + sx) * 4;
                        int to = y * tileWidth + x;
                        span[to] = source[at + 2] * inv255;
                        span[plane + to] = source[at + 1] * inv255;
                        span[2 * plane + to] = source[at] * inv255;
                    }
                });
                cancellationToken.ThrowIfCancellationRequested();
                using (var results = AiSession.Upscaling.Run(inputName, input))
                {
                    var result = ((DenseTensor<float>)results[0].AsTensor<float>()).Buffer;
                    int usedWidth = Math.Min(coreWidth, width - left), usedHeight = Math.Min(coreHeight, height - top);
                    int outRows = usedHeight * factor, outCols = usedWidth * factor;
                    if (step == 1)
                    {
                        Parallel.For(0, outRows, y =>
                        {
                            var big = result.Span;
                            int by = margin * 4 + y;
                            int baseIndex = by * bigWidth + margin * 4;
                            long rowStart = ((long)(top * factor + y) * outWidth + left * factor) * 4;
                            for (int x = 0; x < outCols; x++)
                            {
                                int idx = baseIndex + x;
                                long to = rowStart + x * 4L;
                                output[to + 2] = (byte)Math.Clamp(big[idx] * 255f + 0.5f, 0, 255);
                                output[to + 1] = (byte)Math.Clamp(big[bigPlane + idx] * 255f + 0.5f, 0, 255);
                                output[to] = (byte)Math.Clamp(big[2 * bigPlane + idx] * 255f + 0.5f, 0, 255);
                                output[to + 3] = 255;
                            }
                        });
                    }
                    else
                    {
                        Parallel.For(0, outRows, y =>
                        {
                            var big = result.Span;
                            int by = margin * 4 + y * step;
                            long rowStart = ((long)(top * factor + y) * outWidth + left * factor) * 4;
                            for (int x = 0; x < outCols; x++)
                            {
                                int bx = margin * 4 + x * step;
                                long to = rowStart + x * 4L;
                                for (int channel = 0; channel < 3; channel++)
                                {
                                    float sum = 0;
                                    int offset = channel * bigPlane;
                                    for (int dy = 0; dy < step; dy++)
                                        for (int dx = 0; dx < step; dx++)
                                            sum += big[offset + (by + dy) * bigWidth + bx + dx];
                                    output[to + 2 - channel] = (byte)Math.Clamp(sum * outputScale + 0.5f, 0, 255);
                                }
                                output[to + 3] = 255;
                            }
                        });
                    }
                }
                progress?.Report(Math.Min(0.99, ++done / (double)(rows * columns)));
            }
        progress?.Report(1);
        return output;
    }

    // ---- Pixels ----

    internal static bool HasTransparency(byte[] pixels)
    {
        for (long index = 3; index < pixels.LongLength; index += 4)
            if (pixels[index] != 255)
                return true;
        return false;
    }

    // Transparent areas on white (for JPG and to show the photo to the model). target may be source itself.
    internal static void FlattenOnWhite(byte[] source, int width, int height, byte[] target) =>
        Parallel.For(0, height, y =>
        {
            for (long index = (long)y * width * 4, end = index + width * 4L; index < end; index += 4)
            {
                int opacity = source[index + 3];
                for (int channel = 0; channel < 3; channel++)
                    target[index + channel] = (byte)((source[index + channel] * opacity + 255 * (255 - opacity)) / 255);
                target[index + 3] = 255;
            }
        });

    // The model only sees colors: transparency is enlarged separately, in a classic smooth way.
    private static void CopyAlpha(byte[] source, int width, int height, byte[] output, PixelSize size)
    {
        var alpha = new byte[(long)width * height];
        Parallel.For(0, height, y =>
        {
            long row = (long)y * width;
            for (int x = 0; x < width; x++)
                alpha[row + x] = source[(row + x) * 4 + 3];
        });
        var large = ImageCodec.Current.Resize(alpha, width, height, size.Width, size.Height, 1);
        int outWidth = size.Width;
        Parallel.For(0, size.Height, y =>
        {
            long row = (long)y * outWidth;
            for (int x = 0; x < outWidth; x++)
                output[(row + x) * 4 + 3] = large[row + x];
        });
    }

    internal static string Temporary(List<string> temporary, string extension) => ExternalTools.Temporary(temporary, extension);

    internal static void Delete(string file) => ExternalTools.Delete(file);
}
