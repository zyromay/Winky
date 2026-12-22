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
                using var warm = AiSession.Upscaling.Run(inputName, new DenseTensor<float>(new[] { 1, 3, tile, tile }), OutputName(2));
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

    // The model always works at ×4. Its last nodes (tools/upscaler_tail.py) drop the context margin, average each 2×2 block
    // for ×2 and round to bytes, so the graphics card hands back finished pixels instead of 4–20 times as much raw data.
    // While it works on a tile, the processor prepares the next one and places the previous one.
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
        int columns = (width + coreWidth - 1) / coreWidth, rows = (height + coreHeight - 1) / coreHeight, count = columns * rows;
        int plane = tileWidth * tileHeight, bigWidth = coreWidth * factor, bigPlane = bigWidth * coreHeight * factor;
        const float inv255 = 1f / 255f;

        void Fill(int tile, DenseTensor<float> input)
        {
            int left = tile % columns * coreWidth, top = tile / columns * coreHeight;
            var buffer = input.Buffer;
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
        }

        void Place(int tile, IDisposableReadOnlyCollection<DisposableNamedOnnxValue> results)
        {
            using (results)
            {
                int left = tile % columns * coreWidth, top = tile / columns * coreHeight;
                var result = ((DenseTensor<byte>)results[0].AsTensor<byte>()).Buffer;
                int outRows = Math.Min(coreHeight, height - top) * factor, outCols = Math.Min(coreWidth, width - left) * factor;
                Parallel.For(0, outRows, y =>
                {
                    var big = result.Span;
                    int from = y * bigWidth;
                    long to = ((long)(top * factor + y) * outWidth + left * factor) * 4;
                    for (int x = 0; x < outCols; x++, from++, to += 4)
                    {
                        output[to] = big[2 * bigPlane + from];
                        output[to + 1] = big[bigPlane + from];
                        output[to + 2] = big[from];
                        output[to + 3] = 255;
                    }
                });
            }
        }

        var input = new DenseTensor<float>(new[] { 1, 3, tileHeight, tileWidth });
        var next = count > 1 ? new DenseTensor<float>(new[] { 1, 3, tileHeight, tileWidth }) : input;
        Fill(0, input);
        Task placing = Task.CompletedTask, filling = Task.CompletedTask;
        try
        {
            for (int tile = 0; tile < count; tile++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (tile + 1 < count)
                {
                    int following = tile + 1;
                    var free = next;
                    filling = Task.Run(() => Fill(following, free));
                }
                var results = AiSession.Upscaling.Run(inputName, input, OutputName(factor));
                int current = tile;
                try { placing.GetAwaiter().GetResult(); }
                catch { results.Dispose(); throw; }
                placing = Task.Run(() => Place(current, results));
                filling.GetAwaiter().GetResult();
                (input, next) = (next, input);
                progress?.Report(Math.Min(0.99, (tile + 1) / (double)count));
            }
        }
        finally
        {
            // Canceled or failed: nothing may still be using the results or the photo once this returns.
            Task.WaitAll(placing, filling);
        }
        progress?.Report(1);
        return output;
    }

    private static string OutputName(int factor) => factor == 2 ? "x2" : "x4";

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
