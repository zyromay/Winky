using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace LucaUtils;

internal readonly record struct Cutout(string Output, PixelSize Size, bool OnGpu, int Left, int Top);

// Local background removal with BiRefNet-lite (Swin-T backbone, MIT license, © Zheng Peng), weights stored in FP16
// (92 MB) but computed in FP32. Chosen on a benchmark with real masks against BEN2, InSPyReNet, full BiRefNet
// and a blend with the "matting" version.
// The model sees the photo at 1024 × 1024 and returns the subject mask, which is then scaled back to the original
// size. Semi-transparent edges (hair, fur) are cleaned of the old background color with the
// "blur fusion" foreground estimation used by BiRefNet's own authors, so no halo is left.
// The ONNX file is exported by us from the official weights (tools/export_birefnet_onnx.py): the deformable convolution
// is rewritten with GridSample, otherwise the standard export needs up to 10 GB of memory.
internal static class BackgroundRemover
{
    private const string ModelFile = "BiRefNet-lite.onnx";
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
        double model = (AiSession.IsLoaded(ModelFile) ? 0 : 3) + (AiSession.PreferCpu ? 6 : 0.3);
        return (int)Math.Ceiling(model + megapixels * 0.2);
    }

    // Work done in advance for the photo in the hub: pixels read and model mask.
    // Prepared while the user picks options and destination, so after the click only refinement is left.
    private sealed record Analysis(string Key, byte[] Pixels, int Width, int Height, float[] Mask);
    private static Analysis? ready;

    static BackgroundRemover() => AiSession.Released += () => ready = null;

    private static string KeyOf(string source) => $"{Path.GetFullPath(source)}|{File.GetLastWriteTimeUtc(source).Ticks}";

    // Call when the panel opens: loads the model and analyzes the photo in the background. Errors
    // show up again, with their message, at RemoveAsync time.
    public static Task Prepare(string source, CancellationToken cancellationToken) => Task.Run(async () =>
    {
        try { await AiSession.Gate.WaitAsync(cancellationToken); }
        catch (OperationCanceledException) { return; }
        try
        {
            if (ready?.Key != KeyOf(source))
                ready = await Analyze(source, cancellationToken);
        }
        catch (Exception) { ready = null; }
        finally
        {
            AiSession.Done();
            AiSession.Gate.Release();
        }
    });

    private static async Task<Analysis> Analyze(string source, CancellationToken cancellationToken)
    {
        ready = null;
        cancellationToken.ThrowIfCancellationRequested();
        var (pixels, width, height) = await ImageCodec.Current.ReadAsync(source, Fits,
            "Photo is too large. Reduce its long edge with Compress photo and try again.");
        cancellationToken.ThrowIfCancellationRequested();
        var mask = Predict(pixels, width, height);
        cancellationToken.ThrowIfCancellationRequested();
        return new Analysis(KeyOf(source), pixels, width, height, mask);
    }

    // Progress in words: first finding the subject, then refining edges, then saving.
    public static Task<Cutout> RemoveAsync(string source, bool crop, string destination, IProgress<string>? progress,
        CancellationToken cancellationToken = default, bool overwrite = true) => Task.Run(async () =>
    {
        using var staged = new StagedOutput(source, destination, "png");
        await AiSession.Gate.WaitAsync(cancellationToken);
        try
        {
            var analysis = ready;
            if (analysis?.Key != KeyOf(source))
            {
                progress?.Report("Finding the subject…");
                analysis = await Analyze(source, cancellationToken);
            }
            ready = null;
            var (_, pixels, width, height, mask) = analysis;
            cancellationToken.ThrowIfCancellationRequested();
            var (alpha, hasSubject) = Enlarge(mask, pixels, width, height);
            if (!hasSubject)
                throw new ConversionException("No clear subject found in this photo.");

            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report("Refining edges…");
            var output = EstimateForeground(pixels, alpha, width, height, cancellationToken);
            var area = crop ? Bounds(output, width, height) : (Left: 0, Top: 0, Width: width, Height: height);

            progress?.Report("Saving photo with background removed…");
            cancellationToken.ThrowIfCancellationRequested();
            await ImageCodec.Current.WriteAsync(output, width, height, true, staged.Path, "png", area, cancellationToken);
            staged.GetSize();
            staged.Commit(cancellationToken, overwrite);
            return new Cutout(destination, new PixelSize(area.Width, area.Height), AiSession.OnGpu, area.Left, area.Top);
        }
        catch (Exception error) when (error is not (ConversionException or OperationCanceledException))
        {
            throw new ConversionException(error switch
            {
                OutOfMemoryException => "Not enough memory. Try a smaller photo.",
                UnauthorizedAccessException => "Cannot write to this folder.",
                FileNotFoundException => "Photo missing. Add it again.",
                _ => "Background removal failed."
            });
        }
        finally
        {
            AiSession.Done();
            AiSession.Gate.Release();
        }
    }, cancellationToken);

    // ---- Model ----

    // As in BiRefNet's code: photo stretched to 1024 × 1024, ImageNet-normalized RGB, sigmoid on the last output.
    private static float[] Predict(byte[] pixels, int width, int height)
    {
        // Already transparent areas are shown to the model on white, not with the hidden colors they contain.
        var flat = Upscaler.HasTransparency(pixels) ? new byte[pixels.LongLength] : pixels;
        if (flat != pixels)
            Upscaler.FlattenOnWhite(pixels, width, height, flat);
        var resized = ImageCodec.Current.Resize(flat, width, height, Side, Side, 4);

        var input = new DenseTensor<float>(new[] { 1, 3, Side, Side });
        var buffer = input.Buffer;
        const int plane = Side * Side;
        Parallel.For(0, Side, y =>
        {
            var span = buffer.Span;
            for (int x = 0, to = y * Side; x < Side; x++, to++)
                for (int channel = 0; channel < 3; channel++)
                    span[channel * plane + to] = (resized[to * 4 + 2 - channel] / 255f - Mean[channel]) / Deviation[channel];
        });

        AiSession.Prepare(ModelFile);
        using var results = AiSession.Run("input_image", input);
        return Sigmoid(results[0]);
    }

    private static float[] Sigmoid(Microsoft.ML.OnnxRuntime.DisposableNamedOnnxValue value)
    {
        var logits = ((DenseTensor<float>)value.AsTensor<float>()).Buffer.Span;
        var mask = new float[logits.Length];
        for (int index = 0; index < mask.Length; index++)
            mask[index] = 1f / (1f + MathF.Exp(-logits[index]));
        return mask;
    }

    // Mask from 1024 × 1024 to the photo size, bilinear with aligned corners (like the PyTorch original).
    private static (float[] Alpha, bool HasSubject) Enlarge(float[] mask, byte[] pixels, int width, int height)
    {
        var alpha = new float[(long)width * height];
        var subjectRows = new bool[height];
        float scaleX = width > 1 ? (Side - 1f) / (width - 1) : 0, scaleY = height > 1 ? (Side - 1f) / (height - 1) : 0;
        var left = new int[width];
        var right = new int[width];
        var fraction = new float[width];
        for (int x = 0; x < width; x++)
        {
            float sx = x * scaleX;
            left[x] = (int)sx;
            right[x] = Math.Min(left[x] + 1, Side - 1);
            fraction[x] = sx - left[x];
        }
        Parallel.For(0, height, y =>
        {
            float sy = y * scaleY;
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
                opacity *= pixels[index * 4 + 3] / 255f;
                alpha[index] = opacity;
                hasSubject |= opacity >= 0.5f;
            }
            subjectRows[y] = hasSubject;
        });
        return (alpha, Array.IndexOf(subjectRows, true) >= 0);
    }

    // ---- Clean edges ----

    // Two-pass foreground estimation (blur fusion, Forte & Pitas, like BiRefNet's refine_foreground):
    // removes the old background color from semi-transparent pixels. Returns the final BGRA pixels.
    private static byte[] EstimateForeground(byte[] pixels, float[] alpha, int width, int height,
        CancellationToken cancellationToken)
    {
        long count = alpha.LongLength;
        float[] Plane() => new float[count];
        float[] wideAlpha = Plane(), narrowAlpha = Plane(), scratch = Plane();
        BoxBlur(alpha, wideAlpha, scratch, width, height, 45);
        BoxBlur(alpha, narrowAlpha, scratch, width, height, 3);
        float[] product = Plane(), blurred = Plane(), foreground = Plane(), background = Plane();
        var output = new byte[count * 4];
        const float epsilon = 1e-5f;
        int edgeStep = Math.Clamp((Math.Max(width, height) + 899) / 900, 1, 4);
        for (int channel = 0; channel < 3; channel++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Parallel.For(0, height, y =>
            {
                for (long index = (long)y * width, end = index + width; index < end; index++)
                {
                    product[index] = pixels[index * 4 + channel] / 255f * alpha[index];
                }
            });
            BoxBlur(product, blurred, scratch, width, height, 45);
            Parallel.For(0, height, y =>
            {
                for (long index = (long)y * width, end = index + width; index < end; index++)
                {
                    foreground[index] = blurred[index] / (wideAlpha[index] + epsilon);
                    product[index] = pixels[index * 4 + channel] / 255f * (1 - alpha[index]);
                }
            });
            BoxBlur(product, blurred, scratch, width, height, 45);
            Parallel.For(0, height, y =>
            {
                for (long index = (long)y * width, end = index + width; index < end; index++)
                {
                    float a = alpha[index];
                    background[index] = blurred[index] / (1 - wideAlpha[index] + epsilon);
                    foreground[index] = Math.Clamp(foreground[index] + a * (pixels[index * 4 + channel] / 255f - a * foreground[index] - (1 - a) * background[index]), 0, 1);
                    product[index] = foreground[index] * a;
                }
            });
            // Second, narrow pass: refines the foreground just estimated.
            BoxBlur(product, blurred, scratch, width, height, 3);
            Parallel.For(0, height, y =>
            {
                for (long index = (long)y * width, end = index + width; index < end; index++)
                {
                    foreground[index] = blurred[index] / (narrowAlpha[index] + epsilon);
                    product[index] = background[index] * (1 - alpha[index]);
                }
            });
            BoxBlur(product, blurred, scratch, width, height, 3);
            int offset = channel;
            Parallel.For(0, height, y =>
            {
                int row = y * width;
                for (int x = 0; x < width; x++)
                {
                    int index = row + x;
                    int pixel = index * 4;
                    float a = alpha[index];
                    byte opacity = ToChannelByte(a);
                    if (offset == 0)
                        output[pixel + 3] = opacity;
                    if (opacity == 0)
                        continue;

                    if (pixels[pixel + 3] == 255 && a >= 0.999f)
                        output[pixel + offset] = pixels[pixel + offset];
                    else
                    {
                        float back = blurred[index] / (1 - narrowAlpha[index] + epsilon);
                        float value = Math.Clamp(foreground[index] + a *
                            (pixels[pixel + offset] / 255f - a * foreground[index] - (1 - a) * back), 0, 1);
                        output[pixel + offset] = ToChannelByte(value);
                    }

                    // The mask may join several strands even when only background is left between them.
                    bool wideEdge = offset == 2 && a >= 0.95f && wideAlpha[index] is > 0.16f and < 0.92f;
                    if (offset == 2 && a > 0.075f && pixels[pixel + 3] == 255
                        && (a < 0.95f || wideEdge || (narrowAlpha[index] < 0.85f && wideAlpha[index] < 0.9f)))
                        RefineEdgeOpacity(pixels, output, alpha, width, height, x, y, edgeStep, a, wideEdge);
                }
            });
        }
        return output;
    }

    private static byte ToChannelByte(float value) => (byte)Math.Clamp(value * 255f + 0.5f, 0, 255);

    // The model's alpha can be lowered only if the color is explained by a mix
    // of certain foreground and background, sampled near the original pixel.
    private static void RefineEdgeOpacity(byte[] pixels, byte[] output, float[] alpha, int width, int height,
        int x, int y, int step, float opacity, bool wideEdge)
    {
        int pixel = (y * width + x) * 4;
        int foreground = -1, background = -1;
        int closestForeground = int.MaxValue, closestBackground = int.MaxValue, backgroundMatches = 0;
        int secondBackground = -1, secondDistance = int.MaxValue;
        int maxRadius = wideEdge ? Math.Max(24, step * 8) : step * 4;
        for (int radius = step; radius <= maxRadius; radius *= 2)
        {
            for (int dy = -1; dy <= 1; dy++)
            {
                int py = y + dy * radius;
                if ((uint)py >= (uint)height)
                    continue;
                for (int dx = -1; dx <= 1; dx++)
                {
                    int px = x + dx * radius;
                    if ((dx == 0 && dy == 0) || (uint)px >= (uint)width)
                        continue;
                    int sample = py * width + px;
                    int color = sample * 4;
                    if (pixels[color + 3] != 255)
                        continue;
                    float certainty = alpha[sample];
                    if (certainty <= 0.035f)
                    {
                        int distance = ColorDistanceSquared(pixels, pixel, pixels, color);
                        if (distance <= 100)
                            backgroundMatches++;
                        if (distance < closestBackground)
                        {
                            secondDistance = closestBackground;
                            secondBackground = background;
                            closestBackground = distance;
                            background = color;
                        }
                        else if (distance < secondDistance)
                        {
                            secondDistance = distance;
                            secondBackground = color;
                        }
                    }
                    else if (certainty >= 0.975f)
                    {
                        int distance = ColorDistanceSquared(output, pixel, pixels, color);
                        if (wideEdge && certainty < 0.995f)
                            distance += 3 * 255 * 255 + 1;
                        if (distance < closestForeground)
                        {
                            closestForeground = distance;
                            foreground = color;
                        }
                    }
                }
            }

            if (foreground >= 0 && background >= 0 && (!wideEdge || alpha[foreground / 4] >= 0.995f)
                && (backgroundMatches >= 2 || (opacity < 0.95f && (!wideEdge || radius >= step * 4))))
                break;
        }

        if (background < 0 || foreground < 0)
            return;

        int b = pixels[foreground] - pixels[background];
        int g = pixels[foreground + 1] - pixels[background + 1];
        int r = pixels[foreground + 2] - pixels[background + 2];
        int contrast = b * b + g * g + r * r;
        if (contrast < 1600)
            return;

        int dot = (pixels[pixel] - pixels[background]) * b +
            (pixels[pixel + 1] - pixels[background + 1]) * g +
            (pixels[pixel + 2] - pixels[background + 2]) * r;
        float projected = Math.Clamp((float)dot / contrast, 0, 1);
        bool exactBackground = backgroundMatches >= 2 && projected <= 0.08f;
        bool coherentBackground = wideEdge && secondBackground >= 0 && contrast >= 6400 && projected <= 0.58f
            && ColorDistanceSquared(pixels, background, pixels, secondBackground) <= 300;
        if (opacity - projected < 0.075f || (opacity >= 0.95f && !exactBackground && !coherentBackground))
            return;

        float error = closestBackground - 2 * projected * dot + projected * projected * contrast;
        float tolerance = 180 + 0.008f * contrast;
        if (error >= tolerance)
            return;

        float confidence = 1 - error / tolerance;
        float strength = closestBackground <= 100 && projected <= 0.05f ? 0.99f : 0.8f * confidence;
        byte refined = ToChannelByte(opacity - (opacity - projected) * strength);
        if (refined > 3 && coherentBackground && opacity - projected > 0.25f)
        {
            // Along with alpha it corrects the gray left in the strand's color.
            for (int c = 0; c < 3; c++)
            {
                float previous = output[pixel + c];
                output[pixel + c] = (byte)(previous + (pixels[foreground + c] - previous) * strength + 0.5f);
            }
        }
        if (refined <= 3)
        {
            output[pixel] = output[pixel + 1] = output[pixel + 2] = 0;
            refined = 0;
        }
        output[pixel + 3] = refined;
    }

    private static int ColorDistanceSquared(byte[] first, int a, byte[] second, int b)
    {
        int blue = first[a] - second[b], green = first[a + 1] - second[b + 1], red = first[a + 2] - second[b + 2];
        return blue * blue + green * green + red * red;
    }

    // Mean over a square of side 2r + 1, in two passes with running sums; at the edges only what exists is averaged.
    private static void BoxBlur(float[] source, float[] target, float[] scratch, int width, int height, int radius)
    {
        Parallel.For(0, height, y =>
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
        Parallel.For(0, (width + strip - 1) / strip, block =>
        {
            int from = block * strip, to = Math.Min(width, from + strip);
            var sums = new double[to - from];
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
