using System;
using System.IO;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace Winky;

internal readonly record struct Cutout(string Output, PixelSize Size, bool OnGpu, int Left, int Top);

// Local background removal with BiRefNet-lite (Swin-T backbone, MIT license, © Zheng Peng), weights stored in FP16
// (92 MB) but computed in FP32. Chosen on a benchmark with real masks against BEN2, InSPyReNet, full BiRefNet
// and a blend with the "matting" version.
// The model sees the photo at 1024 × 1024 and returns the subject mask, which is then scaled back to the original
// size. Refine the mask with original-resolution colors before estimating the foreground
// with BiRefNet's two-pass blur fusion, so recovered strands also get color correction.
// The ONNX file is exported by us from the official weights (tools/export_birefnet_onnx.py): the deformable convolution
// is rewritten with GridSample, otherwise the standard export needs up to 10 GB of memory.
internal static class BackgroundRemover
{
    private const string ModelFile = "BiRefNet-lite.onnx";
    public static bool PreferCpu { get => AiSession.Cutout.PreferCpu; set => AiSession.Cutout.PreferCpu = value; }
    private const int Side = 1024;
    public const long MaxPixels = 50_000_000;
    private static readonly float[] Mean = { 0.485f, 0.456f, 0.406f }, Deviation = { 0.229f, 0.224f, 0.225f };

    public static bool Supports(string path) => FileKinds.IsImage(path) && FileKinds.KindOf(path) != "svg";

    public static bool Fits(PixelSize size) => (long)size.Width * size.Height <= MaxPixels;

    // Estimate measured on a GTX 1660 Ti and its CPU: opening and running the model has a fixed cost,
    // reading, edge refinement and saving grow with the photo.
    public static int EstimateSeconds(PixelSize size)
    {
        double megapixels = (double)size.Width * size.Height / 1e6;
        bool loaded = AiSession.Cutout.IsLoaded(ModelFile) || (AiSession.Cutout.UseGpu && D3D12Cutout.IsOpen);
        double model = AiSession.Cutout.UseGpu ? (loaded ? 0.5 : 2) : (loaded ? 6 : 9);
        return (int)Math.Ceiling(model + megapixels * 0.2);
    }

    // Work done in advance for the photo in the hub: pixels read and model mask.
    // Prepared while the user picks options and destination, so after the click only refinement is left.
    private sealed record Analysis(string Key, byte[] Pixels, int Width, int Height, float[] Mask, bool OnGpu);
    private static Analysis? ready;

    static BackgroundRemover() => AiSession.Released += () => ready = null;

    private static string? KeyOf(string source)
    {
        try
        {
            var info = new FileInfo(source);
            return info.Exists ? $"{AiSession.Cutout.UseGpu}|{info.FullName}|{info.LastWriteTimeUtc.Ticks}|{info.Length}" : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    // Call when the panel opens: loads the model and analyzes the photo in the background. Errors
    // show up again, with their message, at RemoveAsync time.
    public static Task Prepare(string source, CancellationToken cancellationToken) => Task.Run(async () =>
    {
        try { await AiSession.EnterAsync(cancellationToken); }
        catch (OperationCanceledException) { return; }
        using var background = BackgroundWork.Begin();
        try
        {
            string? key = KeyOf(source);
            if (key is null || ready?.Key != key)
                ready = await Analyze(source, cancellationToken);
        }
        catch (Exception) { ready = null; }
        finally
        {
            AiSession.Done(heavy: !D3D12Cutout.IsOpen);
            AiSession.Gate.Release();
        }
    });

    private static async Task<Analysis> Analyze(string source, CancellationToken cancellationToken)
    {
        ready = null;
        cancellationToken.ThrowIfCancellationRequested();
        string? key = KeyOf(source);
        var (pixels, width, height) = await ImageCodec.Current.ReadAsync(source, Fits,
            "Photo is too large. Reduce its long edge with Compress photo and try again.", cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var mask = Predict(pixels, width, height, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return new Analysis(KeyOf(source) ?? key ?? $"{Path.GetFullPath(source)}", pixels, width, height, mask, AiSession.OnGpu);
    }

    // Progress in words: first finding the subject, then refining edges, then saving.
    public static Task<Cutout> RemoveAsync(string source, bool crop, string destination, IProgress<string>? progress,
        CancellationToken cancellationToken = default, bool overwrite = true) => Task.Run(async () =>
    {
        await AiSession.EnterAsync(cancellationToken);
        using var background = BackgroundWork.Begin();
        try
        {
            using var staged = new StagedOutput(source, destination, "png");
            var analysis = ready;
            string? key = KeyOf(source);
            if (key is null || analysis?.Key != key)
            {
                progress?.Report("Finding the subject…");
                analysis = await Analyze(source, cancellationToken);
            }
            ready = null;
            var (_, pixels, width, height, mask, onGpu) = analysis;
            analysis = null!;
            cancellationToken.ThrowIfCancellationRequested();
            var (alpha, hasSubject) = Enlarge(mask, pixels, width, height);
            mask = null!;
            if (!hasSubject)
                throw new ConversionException("No clear subject found in this photo.");

            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report("Refining edges…");
            var output = EstimateForeground(pixels, alpha, width, height, cancellationToken);
            pixels = null!;
            alpha = null!;
            var area = crop ? Bounds(output, width, height) : (Left: 0, Top: 0, Width: width, Height: height);

            progress?.Report("Saving photo with background removed…");
            cancellationToken.ThrowIfCancellationRequested();
            await ImageCodec.Current.WriteAsync(output, width, height, true, staged.Path, "png", area, cancellationToken);
            staged.GetSize();
            staged.Commit(cancellationToken, overwrite);
            return new Cutout(destination, new PixelSize(area.Width, area.Height), onGpu, area.Left, area.Top);
        }
        catch (Exception error) when (error is not (ConversionException or OperationCanceledException))
        {
            throw new ConversionException(error switch
            {
                OutOfMemoryException => "Not enough memory. Try a smaller photo.",
                UnauthorizedAccessException => "Cannot write to this folder.",
                FileNotFoundException => "Photo missing. Add it again.",
                IOException => "Could not save the photo. Check available disk space and close the destination file if it is open.",
                _ => "Background removal failed."
            });
        }
        finally
        {
            AiSession.Done(heavy: !D3D12Cutout.IsOpen);
            AiSession.Gate.Release();
        }
    }, cancellationToken);

    // Fast in-memory cutout mask for the Photoshop bridge: skips PNG disk round-trips and RGB foreground estimation.
    public static Task<byte[]> RemoveMaskAsync(byte[] pixels, int width, int height, IProgress<string>? progress,
        CancellationToken cancellationToken = default) => Task.Run(async () =>
    {
        if (!Fits(new PixelSize(width, height)))
            throw new ConversionException("This layer is too large (over 50 MP).");
        await AiSession.EnterAsync(cancellationToken);
        using var background = BackgroundWork.Begin();
        try
        {
            progress?.Report("Finding the subject…");
            cancellationToken.ThrowIfCancellationRequested();
            var mask = Predict(pixels, width, height, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var (alpha, hasSubject) = Enlarge(mask, pixels, width, height);
            mask = null!;
            if (!hasSubject)
                throw new ConversionException("No clear subject found in this photo.");

            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report("Refining edges…");
            long count = alpha.LongLength;
            float[] refined = new float[count], narrowAlpha = new float[count], scratch = new float[count];
            BoxBlur(alpha, narrowAlpha, scratch, width, height, 3, cancellationToken);
            RefineMatte(pixels, alpha, narrowAlpha, refined, width, height, cancellationToken);
            var opacity = new byte[count];
            Parallel.For(0, height, new ParallelOptions { CancellationToken = cancellationToken }, y =>
            {
                long row = (long)y * width;
                for (int x = 0; x < width; x++)
                    opacity[row + x] = ToChannelByte(refined[row + x]);
            });
            return opacity;
        }
        catch (Exception error) when (error is not (ConversionException or OperationCanceledException))
        {
            throw new ConversionException(error switch
            {
                OutOfMemoryException => "Not enough memory. Try a smaller layer.",
                _ => "Background removal failed."
            });
        }
        finally
        {
            AiSession.Done(heavy: !D3D12Cutout.IsOpen);
            AiSession.Gate.Release();
        }
    }, cancellationToken);

    // ---- Model ----

    // As in BiRefNet's code: photo stretched to 1024 × 1024, ImageNet-normalized RGB, sigmoid on the last output.
    private static float[] Predict(byte[] pixels, int width, int height, CancellationToken cancellationToken)
    {
        // Already transparent areas are shown to the model on white, not with the hidden colors they contain.
        var flat = Upscaler.HasTransparency(pixels) ? new byte[pixels.LongLength] : pixels;
        if (flat != pixels)
            Upscaler.FlattenOnWhite(pixels, width, height, flat);
        var resized = ImageCodec.Current.Resize(flat, width, height, Side, Side, 4);

        const int plane = Side * Side;
        var buffer = new float[3 * plane];
        Parallel.For(0, Side, y =>
        {
            for (int x = 0, to = y * Side; x < Side; x++, to++)
                for (int channel = 0; channel < 3; channel++)
                    buffer[channel * plane + to] = (resized[to * 4 + 2 - channel] / 255f - Mean[channel]) / Deviation[channel];
        });

        if (D3D12Cutout.TryPredict(ModelFile, buffer, cancellationToken, out bool cpuOnly) is { } native)
            return Sigmoid(native)!;
        cancellationToken.ThrowIfCancellationRequested();
        var input = new DenseTensor<float>(buffer, new[] { 1, 3, Side, Side });
        if (cpuOnly)
            AiSession.Cutout.PrepareCpuOnly(ModelFile);
        else
            AiSession.Cutout.Prepare(ModelFile);
        // With the video memory full the GPU has once returned a mask made almost only of zeros, without any error.
        // Once more on a fresh GPU session, then on the CPU: a damaged photo must never be saved.
        for (int attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using (var results = AiSession.Cutout.Run("input_image", input))
                if (Sigmoid(((DenseTensor<float>)results[0].AsTensor<float>()).Buffer.Span) is { } mask)
                    return mask;
            if (!AiSession.OnGpu)
                throw new ConversionException("Background removal failed. Close other programs and try again.");
            AiSession.Cutout.Reopen(ModelFile, gpu: attempt == 0);
        }
    }

    // A real mask has no value that is exactly 0 before the sigmoid: more than a few mean the model didn't finish.
    internal static bool IsBroken(ReadOnlySpan<float> logits)
    {
        int wrong = 0;
        foreach (float value in logits)
            if (value == 0 || !float.IsFinite(value))
                wrong++;
        return wrong > logits.Length / 1000;
    }

    // null: the output is damaged.
    private static float[]? Sigmoid(ReadOnlySpan<float> logits)
    {
        if (IsBroken(logits))
            return null;
        var mask = new float[logits.Length];
        for (int index = 0; index < mask.Length; index++)
            mask[index] = 1f / (1f + MathF.Exp(-logits[index]));
        return mask;
    }

    // Mask from 1024 × 1024 to the photo size, map pixel centers back to the original sampling grid.
    private static (float[] Alpha, bool HasSubject) Enlarge(float[] mask, byte[] pixels, int width, int height)
    {
        var alpha = new float[(long)width * height];
        var subjectRows = new bool[height];
        float scaleX = (float)Side / width, scaleY = (float)Side / height;
        var left = new int[width];
        var right = new int[width];
        var fraction = new float[width];
        for (int x = 0; x < width; x++)
        {
            float sx = Math.Clamp((x + 0.5f) * scaleX - 0.5f, 0, Side - 1);
            left[x] = (int)sx;
            right[x] = Math.Min(left[x] + 1, Side - 1);
            fraction[x] = sx - left[x];
        }
        const float inv255 = 1f / 255f;
        Parallel.For(0, height, y =>
        {
            float sy = Math.Clamp((y + 0.5f) * scaleY - 0.5f, 0, Side - 1);
            int y0 = (int)sy, y1 = Math.Min(y0 + 1, Side - 1);
            float fy = sy - y0;
            bool hasSubject = false;
            int row = y * width;
            for (int x = 0; x < width; x++)
            {
                int x0 = left[x], x1 = right[x];
                float fx = fraction[x];
                float top = mask[y0 * Side + x0] * (1 - fx) + mask[y0 * Side + x1] * fx;
                float bottom = mask[y1 * Side + x0] * (1 - fx) + mask[y1 * Side + x1] * fx;
                float opacity = top * (1 - fy) + bottom * fy;
                int index = row + x;
                opacity *= pixels[index * 4 + 3] * inv255;
                alpha[index] = opacity;
                hasSubject |= opacity >= 0.5f;
            }
            subjectRows[y] = hasSubject;
        });
        return (alpha, Array.IndexOf(subjectRows, true) >= 0);
    }

    // ---- Clean edges ----

    // Two-pass foreground estimation (blur fusion, Forte & Pitas, like BiRefNet's refine_foreground):
    // removes the old background color from semi-transparent pixels. Updates pixels in place and returns it.
    private static byte[] EstimateForeground(byte[] pixels, float[] alpha, int width, int height,
        CancellationToken cancellationToken)
    {
        long count = alpha.LongLength;
        float[] Plane() => new float[count];
        float[] wideAlpha = Plane(), narrowAlpha = Plane(), scratch = Plane();
        // Reuse the blur buffers: all neighborhoods must see the same unmodified network mask.
        BoxBlur(alpha, narrowAlpha, scratch, width, height, 3, cancellationToken);
        RefineMatte(pixels, alpha, narrowAlpha, wideAlpha, width, height, cancellationToken);
        (alpha, wideAlpha) = (wideAlpha, alpha);
        BoxBlur(alpha, wideAlpha, scratch, width, height, 45, cancellationToken);
        BoxBlur(alpha, narrowAlpha, scratch, width, height, 3, cancellationToken);
        // BoxBlur writes pass 1 to scratch and pass 2 to target, so product can be blurred in place.
        float[] product = Plane(), foreground = Plane(), background = Plane();
        const float epsilon = 1e-5f;
        const float inv255 = 1f / 255f;
        var parallel = new ParallelOptions { CancellationToken = cancellationToken };
        for (int channel = 0; channel < 3; channel++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int offset = channel;
            Parallel.For(0, height, parallel, y =>
            {
                for (long index = (long)y * width, end = index + width; index < end; index++)
                    product[index] = pixels[index * 4 + offset] * inv255 * alpha[index];
            });
            BoxBlur(product, product, scratch, width, height, 45, cancellationToken);
            Parallel.For(0, height, parallel, y =>
            {
                for (long index = (long)y * width, end = index + width; index < end; index++)
                {
                    foreground[index] = product[index] / (wideAlpha[index] + epsilon);
                    product[index] = pixels[index * 4 + offset] * inv255 * (1 - alpha[index]);
                }
            });
            BoxBlur(product, product, scratch, width, height, 45, cancellationToken);
            Parallel.For(0, height, parallel, y =>
            {
                for (long index = (long)y * width, end = index + width; index < end; index++)
                {
                    float a = alpha[index];
                    background[index] = product[index] / (1 - wideAlpha[index] + epsilon);
                    foreground[index] = Math.Clamp(foreground[index] + a * (pixels[index * 4 + offset] * inv255 - a * foreground[index] - (1 - a) * background[index]), 0, 1);
                    product[index] = foreground[index] * a;
                }
            });
            // Second, narrow pass: refines the foreground just estimated.
            BoxBlur(product, product, scratch, width, height, 3, cancellationToken);
            Parallel.For(0, height, parallel, y =>
            {
                for (long index = (long)y * width, end = index + width; index < end; index++)
                {
                    foreground[index] = product[index] / (narrowAlpha[index] + epsilon);
                    product[index] = background[index] * (1 - alpha[index]);
                }
            });
            BoxBlur(product, product, scratch, width, height, 3, cancellationToken);
            Parallel.For(0, height, parallel, y =>
            {
                int row = y * width;
                for (int x = 0; x < width; x++)
                {
                    int index = row + x;
                    int pixel = index * 4;
                    float a = alpha[index];
                    byte opacity = ToChannelByte(a);
                    if (opacity == 0)
                        pixels[pixel + offset] = 0;
                    else if (!(pixels[pixel + 3] == 255 && a >= 0.999f))
                    {
                        float back = product[index] / (1 - narrowAlpha[index] + epsilon);
                        float value = Math.Clamp(foreground[index] + a *
                            (pixels[pixel + offset] * inv255 - a * foreground[index] - (1 - a) * back), 0, 1);
                        pixels[pixel + offset] = ToChannelByte(value);
                    }
                    // Write the new alpha only on the final RGB channel so earlier channels still see the original alpha.
                    if (offset == 2)
                        pixels[pixel + 3] = opacity;
                }
            });
        }
        return pixels;
    }

    private static byte ToChannelByte(float value) => (byte)Math.Clamp(value * 255f + 0.5f, 0, 255);

    // A strand crossing a contrasting background changes color and opacity together.
    // Estimate that direction from the local covariance, then project the original pixel
    // onto it. This can both recover fine strands and clear gaps between them.
    private static void RefineMatte(byte[] pixels, float[] mask, float[] localMean, float[] result,
        int width, int height, CancellationToken token)
    {
        // Keep the sample count bounded even on very large photos.
        int stepX = Math.Clamp((width + Side / 2) / Side, 1, 4);
        int stepY = Math.Clamp((height + Side / 2) / Side, 1, 4);
        Parallel.For(0, height, new ParallelOptions { CancellationToken = token }, y =>
        {
            for (int x = 0, i = y * width; x < width; x++, i++)
            {
                float a = mask[i];
                result[i] = a;
                if (pixels[4 * i + 3] != 255 || localMean[i] is < 0.002f or > 0.998f)
                    continue;

                // Favor the neighborhood whose colors best explain the mask. A wider
                // context can see across several strands where a small window cannot.
                var small = EstimateOpacity(pixels, mask, width, height, x, y, stepX, stepY);
                var large = EstimateOpacity(pixels, mask, width, height, x, y, stepX * 3, stepY * 3);
                // Only clear a gap outright with multiple matching background samples,
                // a distinct opaque foreground and some uncertainty in the mask.
                if (large.Gap && a is > 0.5f and < 0.999f)
                {
                    result[i] = 0;
                    continue;
                }
                float blend = Math.Clamp(0.45f + 1.5f * (large.Confidence - small.Confidence), 0, 1);
                float near = small.Confidence * (1 - blend);
                float far = large.Confidence * blend;
                // Preserve firm edges and avoid turning texture into transparent speckles.
                // Softness is the neighborhood average of a * (1 - a).
                float trust = Math.Min(1, 0.1f + 16 * Math.Min(a, 1 - a));
                trust *= Math.Clamp(large.Softness * 13, 0.3f, 1);
                float gain = trust / Math.Max(0.42f, near + far);
                result[i] = a + gain * ((small.Alpha - a) * near + (large.Alpha - a) * far);
            }
        });
    }

    private static (float Alpha, float Confidence, float Softness, bool Gap) EstimateOpacity(byte[] pixels, float[] mask,
        int width, int height, int x, int y, int stepX, int stepY)
    {
        int i = y * width + x;
        // Work relative to the center color to avoid cancellation on nearly flat areas.
        var center = ColorAt(pixels, i);
        var colorSum = Vector3.Zero;
        var product = Vector3.Zero;
        float alphaSum = 0, alphaSquared = 0, colorSquared = 0;
        float closestSolid = float.MaxValue;
        int backgroundMatches = 0, count = 0;
        for (int dy = -3; dy <= 3; dy++)
        {
            int py = y + dy * stepY;
            if ((uint)py >= (uint)height)
                continue;
            for (int dx = -3; dx <= 3; dx++)
            {
                int px = x + dx * stepX;
                if ((uint)px >= (uint)width)
                    continue;
                int j = py * width + px;
                if (pixels[4 * j + 3] != 255)
                    continue;
                var color = ColorAt(pixels, j) - center;
                float opacity = mask[j];
                alphaSum += opacity;
                alphaSquared += opacity * opacity;
                colorSum += color;
                float distance = color.LengthSquared();
                colorSquared += distance;
                if (opacity < 0.035f && distance < 100)
                    backgroundMatches++;
                if (opacity >= 0.999f)
                    closestSolid = Math.Min(closestSolid, distance);
                product += color * opacity;
                count++;
            }
        }
        float scale = 1f / count;
        float mean = alphaSum * scale;
        var colorMean = colorSum * scale;
        float alphaVar = alphaSquared * scale - mean * mean;
        float colorVar = colorSquared * scale - colorMean.LengthSquared();
        var covariance = product * scale - colorMean * mean;
        float energy = covariance.LengthSquared();
        // Regularize low contrast and suppress unrelated texture. Flat masks stay intact.
        bool gap = backgroundMatches >= 3 && closestSolid is > 3600 and < float.MaxValue;
        if (alphaVar <= 0.0005f || colorVar <= 0)
            return (0, 0, 0, gap);
        // Squared correlation, with noise floors for opacity and 8-bit RGB.
        float confidence = energy / ((alphaVar + 0.0005f) * (colorVar + 160));
        float projection = Vector3.Dot(colorMean, covariance);
        float slope = alphaVar / (energy + 85 * alphaVar + 0.01f);
        float estimate = Math.Clamp(mean - projection * slope, 0, 1);
        return (estimate, confidence, mean - alphaSquared * scale, gap);
    }

    private static Vector3 ColorAt(byte[] pixels, int i) =>
        new(pixels[i * 4], pixels[i * 4 + 1], pixels[i * 4 + 2]);

    // Mean over a square of side 2r + 1, in two passes with running sums; at the edges only what exists is averaged.
    private static void BoxBlur(float[] source, float[] target, float[] scratch, int width, int height, int radius,
        CancellationToken cancellationToken)
    {
        var parallel = new ParallelOptions { CancellationToken = cancellationToken };
        Parallel.For(0, height, parallel, y =>
        {
            long row = (long)y * width;
            double sum = 0;
            for (int x = 0; x <= Math.Min(radius, width - 1); x++)
                sum += source[row + x];
            for (int x = 0; x < width; x++)
            {
                int first = Math.Max(0, x - radius), last = Math.Min(width - 1, x + radius);
                scratch[row + x] = (float)(sum / (last - first + 1));
                if (x + radius + 1 < width)
                    sum += source[row + x + radius + 1];
                if (x - radius >= 0)
                    sum -= source[row + x - radius];
            }
        });
        const int strip = 64;
        Parallel.For(0, (width + strip - 1) / strip, parallel, block =>
        {
            int from = block * strip, to = Math.Min(width, from + strip);
            Span<double> sums = stackalloc double[to - from];
            sums.Clear();
            for (int y = 0; y <= Math.Min(radius, height - 1); y++)
                for (int x = from; x < to; x++)
                    sums[x - from] += scratch[(long)y * width + x];
            for (int y = 0; y < height; y++)
            {
                int first = Math.Max(0, y - radius), last = Math.Min(height - 1, y + radius);
                float share = 1f / (last - first + 1);
                long row = (long)y * width;
                for (int x = from; x < to; x++)
                    target[row + x] = (float)(sums[x - from] * share);
                if (y + radius + 1 < height)
                {
                    long add = (long)(y + radius + 1) * width;
                    for (int x = from; x < to; x++)
                        sums[x - from] += scratch[add + x];
                }
                if (y - radius >= 0)
                {
                    long remove = (long)(y - radius) * width;
                    for (int x = from; x < to; x++)
                        sums[x - from] -= scratch[remove + x];
                }
            }
        });
    }

    // ---- Output ----

    // Rectangle containing the subject (pixels with visible opacity), for the "Subject only" option.
    private static (int Left, int Top, int Width, int Height) Bounds(byte[] pixels, int width, int height)
    {
        int left = width, top = height, right = -1, bottom = -1;
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
                if (pixels[((long)y * width + x) * 4 + 3] > 8)
                {
                    left = Math.Min(left, x);
                    right = Math.Max(right, x);
                    top = Math.Min(top, y);
                    bottom = y;
                }
        return right < 0 ? (0, 0, width, height) : (left, top, right - left + 1, bottom - top + 1);
    }
}
