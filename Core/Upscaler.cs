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

// Local upscaling with the WinkyUpscaler V2 models (WinkyNet ×4 in ONNX, fixed 512×512 tile on GPU, input "lr" RGB 0..1),
// on the GPU (DirectML 32/16-bit or native D3D12 SM 6.2 half2, chosen per-model by UpscaleBackend) or on the CPU (32-bit;
// small photos <= 384 px on CPU use a lightweight shared-weight dynamic graph so they stay faster than v1).
// Fast = f128x7fine (1.62 M fused, margin 32, blend 16 -> stride 432),
// Detailed = g192fine (10.21 M fused, margin 48, blend 16 -> stride 400).
// Reading and writing go through the app's codec (Convert's decoders and EXIF handling).
internal static class Upscaler
{
    public static readonly string[] Targets = { "png", "jpg", "webp" };
    // Largest result. One BGRA array holds at most ~536 MP, and saving needs about as much again: PCs with little RAM get
    // a lower ceiling, never below 150 MP. The side limit is what JPG can store.
    public const int MaxSide = 65_000, MaxWebpSide = 16_383;
    private const long MaxWebpPixels = 100_000_000;
    public static readonly long MaxPixels = Math.Clamp(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 24, 150_000_000, 500_000_000);
    internal const int TileSize = 512;
    internal const int DetailedMargin = 48;
    internal const int DetailedStrips = 4;
    internal const string FastModelFile32 = "WinkyUpscaler-Fast_x4.onnx";
    internal const string FastModelFile16 = "WinkyUpscaler-Fast_x4_fp16.onnx";
    internal const string FastModelFileCpuDyn = "WinkyUpscaler-Fast_x4_cpu.onnx";
    internal const string DetailedModelFile32 = "WinkyUpscaler-Detailed_x4.onnx";
    internal const string DetailedModelFile16 = "WinkyUpscaler-Detailed_x4_fp16.onnx";
    internal const string DetailedModelFileCpuDyn = "WinkyUpscaler-Detailed_x4_cpu.onnx";
    // Small photos use a smaller tile on our D3D12 engine: less than half the work, what counts on integrated graphics.
    internal const int SmallUsable = 256;
    private const int CpuDynMaxSide = 384;
    private const int CpuDynMargin = 32;

    // Fixed 512×512 tiles with discarded context margin + 16 px linear feathering across adjacent tiles:
    // invisible seams while keeping full-photo s/MP faster than v1 on both GPU and CPU.
    // Vram thresholds include ~550-650 MiB WDDM/DWM headroom above measured process peaks so Windows never pages
    // GPU buffers over PCIe (Fast: D3D12 347 / DML32 634 / DML16 303 MiB; Detailed: D3D12 455 / DML32 912 / DML16 432 MiB).
    private static readonly (string File32, string File16, string FileCpuDyn, string Input, int Usable, int Margin, int Blend, int Strips,
        long Vram32Mb, long Vram16Mb, long VramD3D12Mb)[] Models =
    {
        (FastModelFile32, FastModelFile16, FastModelFileCpuDyn, "lr", 448, 32, 16, 2, 1250, 850, 900),
        (DetailedModelFile32, DetailedModelFile16, DetailedModelFileCpuDyn, "lr", 416, DetailedMargin, 16, DetailedStrips, 1550, 1050, 1050)
    };

    private static volatile bool d3d12Unavailable;

    public static bool PreferCpu
    {
        get => AiSession.Upscaling.PreferCpu;
        set
        {
            if (AiSession.Upscaling.PreferCpu != value)
                d3d12Unavailable = false;
            AiSession.Upscaling.PreferCpu = value;
        }
    }

    public static bool Supports(string path) => FileKinds.IsImage(path) && FileKinds.KindOf(path) != "svg";

    public static bool Fits(PixelSize size, int factor) =>
        (long)size.Width * factor <= MaxSide && (long)size.Height * factor <= MaxSide
        && (long)size.Width * size.Height * factor * factor <= MaxPixels;

    // WebP stops at 16383 px on a side, and its encoder also fails on very large areas (its first partition holds 512 KB):
    // seen at 192 MP, and at 144 MP depending on the content.
    public static bool FitsFormat(PixelSize size, int factor, string target) => target != "webp"
        || ((long)Math.Max(size.Width, size.Height) * factor <= MaxWebpSide
            && (long)size.Width * size.Height * factor * factor <= MaxWebpPixels);

    // Chooses the variant that fits the live VRAM budget (per-model preferred GPU backend -> lower-VRAM GPU -> CPU).
    private static (string GpuFile, string CpuFile, bool UseD3D12, bool ForceCpu) SelectVariant(UpscaleModel model)
    {
        var spec = Models[(int)model];
        if (!AiSession.Upscaling.UseGpu)
            return (spec.File32, spec.File32, false, true);

        bool canD3D12 = UpscaleBackend.UseD3D12For(model) && !d3d12Unavailable && D3D12Upscaler.IsSupported();
        bool pairOk = AiSession.ModelPairMatches(spec.File16, spec.File32);
        string preferredOnnx = UpscaleBackend.UseFp16For(model) && pairOk ? spec.File16 : spec.File32;

        if (canD3D12 && D3D12Upscaler.IsLoaded(spec.File32))
            return (spec.File32, spec.File32, true, false);
        if (!canD3D12 && AiSession.Upscaling.IsLoaded(preferredOnnx, spec.File32))
            return (preferredOnnx, spec.File32, false, false);

        if (UpscaleBackend.SafeReadMemory() is { } mem)
        {
            // Replacing an already-open GPU session releases its local memory before allocating the new one.
            long availMb = mem.AvailableBytes(AiSession.HasOpenGpuSession) / (1024 * 1024);
            if (canD3D12)
            {
                if (availMb >= spec.VramD3D12Mb)
                    return (spec.File32, spec.File32, true, false);
                if (pairOk && availMb >= spec.Vram16Mb)
                    return (spec.File16, spec.File32, false, false);
                return (spec.File32, spec.File32, false, true);
            }
            if (preferredOnnx == spec.File16)
                return availMb >= spec.Vram16Mb ? (spec.File16, spec.File32, false, false) : (spec.File32, spec.File32, false, true);
            if (availMb >= spec.Vram32Mb)
                return (spec.File32, spec.File32, false, false);
            if (pairOk && availMb >= spec.Vram16Mb)
                return (spec.File16, spec.File32, false, false);
            return (spec.File32, spec.File32, false, true);
        }
        return canD3D12
            ? (spec.File32, spec.File32, true, false)
            : (preferredOnnx, spec.File32, false, false);
    }

    // Usable side of the D3D12 tile for a photo: small only if the regular engine is not already open.
    private static int D3D12Usable(UpscaleModel model, int width, int height)
    {
        var spec = Models[(int)model];
        return width <= SmallUsable && height <= SmallUsable && !D3D12Upscaler.IsLoaded(spec.File32, spec.Usable + 2 * spec.Margin)
            ? SmallUsable : spec.Usable;
    }

    // Call inside AiSession.Gate. On a PC without a saved choice, checks our D3D12 engine (leaving it open) before choosing.
    private static (string GpuFile, string CpuFile, bool UseD3D12, bool ForceCpu) ChooseVariant(UpscaleModel model, int usable)
    {
        var spec = Models[(int)model];
        if (!d3d12Unavailable)
            UpscaleBackend.QuickCheck(model, spec.File32, usable + 2 * spec.Margin, spec.Margin, spec.Strips, spec.VramD3D12Mb * 1024 * 1024);
        return SelectVariant(model);
    }

    private static int TileCount(int length, int usable, int stride) =>
        length <= usable ? 1 : 1 + (length - usable + stride - 1) / stride;

    // Time estimate measured on a GTX 1660 Ti (D3D12 half2 & DirectML 32-bit) and i5-10400F (CPU).
    public static int EstimateSeconds(PixelSize size, int factor, UpscaleModel model)
    {
        if ((uint)model >= (uint)Models.Length)
            return 1;
        var spec = Models[(int)model];
        bool d3d12 = !PreferCpu && UpscaleBackend.UseD3D12For(model) && !d3d12Unavailable;
        double workSeconds;
        if (PreferCpu && size.Width <= CpuDynMaxSide && size.Height <= CpuDynMaxSide)
        {
            int tw = ((size.Width + 1) & ~1) + 2 * CpuDynMargin;
            int th = ((size.Height + 1) & ~1) + 2 * CpuDynMargin;
            double frac = (double)tw * th / (TileSize * TileSize);
            workSeconds = (model == UpscaleModel.Fast ? 1.12 : 5.0) * frac;
        }
        else
        {
            int stride = spec.Usable - spec.Blend;
            int tiles = TileCount(size.Width, spec.Usable, stride) * TileCount(size.Height, spec.Usable, stride);
            double perTile = (model, PreferCpu, d3d12) switch
            {
                (UpscaleModel.Fast, false, true) => 0.048,
                (UpscaleModel.Detailed, false, true) => 0.215,
                (UpscaleModel.Fast, false, false) => 0.080,
                (UpscaleModel.Detailed, false, false) => 0.33,
                (UpscaleModel.Fast, true, _) => 1.12,
                _ => 5.0
            };
            workSeconds = tiles * perTile;
        }
        double outMegapixels = (double)size.Width * size.Height * factor * factor / 1e6;
        return (int)Math.Ceiling(0.6 + workSeconds + outMegapixels * 0.06);
    }

    // Opens the model while options and destination are chosen (as Remove background does), so after the click
    // only the work is left. On the GPU the first run of the fixed tile compiles shaders: one blank tile does it now.
    public static Task Warm(UpscaleModel model, CancellationToken cancellationToken, PixelSize? photo = null) => Task.Run(async () =>
    {
        if ((uint)model >= (uint)Models.Length)
            return;
        try { await AiSession.EnterAsync(cancellationToken); }
        catch (OperationCanceledException) { return; }
        using var background = BackgroundWork.Begin();
        try
        {
            var spec = Models[(int)model];
            int tile = spec.Usable + 2 * spec.Margin;
            int usable = photo is { } size ? D3D12Usable(model, size.Width, size.Height) : spec.Usable;
            var (gpuFile, cpuFile, useD3D12, forceCpu) = ChooseVariant(model, usable);
            if (forceCpu)
            {
                if (!cancellationToken.IsCancellationRequested)
                    AiSession.Upscaling.PrepareCpuOnly(cpuFile);
                return;
            }
            if (useD3D12)
            {
                int d3dTile = usable + 2 * spec.Margin;
                if (D3D12Upscaler.IsLoaded(spec.File32, d3dTile) || cancellationToken.IsCancellationRequested)
                    return;
                if (D3D12Upscaler.TryPrepare(spec.File32, d3dTile, spec.Margin, spec.Strips, out _))
                    return;
                d3d12Unavailable = true;
            }
            if (AiSession.Upscaling.IsLoaded(gpuFile, cpuFile) || cancellationToken.IsCancellationRequested)
                return;
            AiSession.Upscaling.Prepare(gpuFile, cpuFile);
            if (AiSession.OnGpu && !cancellationToken.IsCancellationRequested)
            {
                using var warm = AiSession.Upscaling.Run(spec.Input, new DenseTensor<float>(new[] { 1, 3, tile, tile }), OutputName(2));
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
        await AiSession.EnterAsync(cancellationToken);
        using var background = BackgroundWork.Begin();
        try
        {
            using var output = new StagedOutput(source, destination, target);
            string tooLarge = factor == 4 ? "Photo is too large for ×4. Try ×2." : "Photo is too large to upscale.";
            var (pixels, width, height) = await ImageCodec.Current.ReadAsync(source, size => Fits(size, factor), tooLarge, cancellationToken);
            if (!FitsFormat(new PixelSize(width, height), factor, target))
                throw new ConversionException("Too large for WEBP. Choose PNG or JPG.");

            bool alpha = HasTransparency(pixels);
            if (alpha)
                SpreadColors(pixels, width, height);
            var result = Enlarge(pixels, width, height, factor, model, progress, cancellationToken);
            var size = new PixelSize(width * factor, height * factor);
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

    // On GPU, the model works on a fixed 512×512 tile (EarlyCrop + linear 16 px feathering on adjacent tiles).
    // On CPU, small photos (<= 384 px) use the lightweight shared-weight dynamic graph (*_cpu.onnx, margin 32)
    // in a single even-sided tile so small photos never waste compute on padding.
    private static byte[] Enlarge(byte[] source, int width, int height, int factor, UpscaleModel model, IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var spec = Models[(int)model];
        int usableW = spec.Usable, usableH = spec.Usable, margin = spec.Margin, blend = spec.Blend;
        int d3dUsable = D3D12Usable(model, width, height);
        var (gpuFile, cpuFile, useD3D12, forceCpu) = ChooseVariant(model, d3dUsable);
        if (useD3D12)
            usableW = usableH = d3dUsable;
        int tileW = usableW + 2 * margin, tileH = usableH + 2 * margin;

        bool useCpuDyn = false;
        if (useD3D12)
        {
            if (!D3D12Upscaler.TryPrepare(spec.File32, tileW, margin, spec.Strips, out string err))
            {
                System.Diagnostics.Debug.WriteLine($"D3D12 prepare failed, falling back to DirectML: {err}");
                d3d12Unavailable = true;
                useD3D12 = false;
                usableW = usableH = spec.Usable;
                tileW = tileH = spec.Usable + 2 * margin;
                AiSession.Upscaling.Prepare(gpuFile, cpuFile);
            }
        }
        else if (forceCpu)
        {
            if (width <= CpuDynMaxSide && height <= CpuDynMaxSide && AiSession.ModelPairMatches(spec.FileCpuDyn, spec.File32))
            {
                AiSession.Upscaling.PrepareCpuOnly(spec.FileCpuDyn);
                useCpuDyn = true;
            }
            else
            {
                AiSession.Upscaling.PrepareCpuOnly(cpuFile);
            }
        }
        else
        {
            AiSession.Upscaling.Prepare(gpuFile, cpuFile);
            // If GPU open failed and fell back to CPU, switch small photos to the fast dynamic CPU graph.
            if (!AiSession.OnGpu && width <= CpuDynMaxSide && height <= CpuDynMaxSide && AiSession.ModelPairMatches(spec.FileCpuDyn, spec.File32))
            {
                AiSession.Upscaling.PrepareCpuOnly(spec.FileCpuDyn);
                useCpuDyn = true;
            }
        }

        if (useCpuDyn)
        {
            margin = CpuDynMargin;
            blend = 0;
            usableW = (width + 1) & ~1;
            usableH = (height + 1) & ~1;
            tileW = usableW + 2 * margin;
            tileH = usableH + 2 * margin;
        }

        int strideW = usableW - blend, strideH = usableH - blend;
        int outWidth = width * factor;
        var output = new byte[(long)outWidth * height * factor * 4];
        int columns = TileCount(width, usableW, strideW), rows = TileCount(height, usableH, strideH), count = columns * rows;
        int plane = tileW * tileH, bigWidth = usableW * factor, bigPlane = bigWidth * usableH * factor;
        int blendPx = blend * factor, stridePx = strideW * factor;
        // Two small buffers (~12 KB each at x4) preserve the un-blended right overlap corner for exact 2D bilinear 4-way seams.
        byte[]? leftCorner = blendPx > 0 && columns > 1 && rows > 1 ? new byte[blendPx * blendPx * 3] : null;
        byte[]? nextCorner = leftCorner is not null ? new byte[leftCorner.Length] : null;
        const float inv255 = 1f / 255f;

        void Fill(int tileIndex, float[] inputArr)
        {
            int left = tileIndex % columns * strideW, top = tileIndex / columns * strideH;
            Parallel.For(0, tileH, y =>
            {
                int sy = Math.Clamp(top - margin + y, 0, height - 1);
                int rowOff = y * tileW;
                for (int x = 0; x < tileW; x++)
                {
                    int sx = Math.Clamp(left - margin + x, 0, width - 1);
                    long at = ((long)sy * width + sx) * 4;
                    int to = rowOff + x;
                    inputArr[to] = source[at + 2] * inv255;
                    inputArr[plane + to] = source[at + 1] * inv255;
                    inputArr[2 * plane + to] = source[at] * inv255;
                }
            });
        }

        void PlaceBuffer(int tileIndex, ReadOnlyMemory<byte> result, IDisposable? owner)
        {
            using (owner)
            {
                int col = tileIndex % columns, row = tileIndex / columns;
                int left = col * strideW, top = row * strideH;
                int outRows = Math.Min(usableH, height - top) * factor, outCols = Math.Min(usableW, width - left) * factor;
                bool blendLeft = blendPx > 0 && col > 0;
                bool blendTop = blendPx > 0 && row > 0;
                bool holdRightCorner = leftCorner is not null && row > 0 && col < columns - 1;
                var curLeft = leftCorner;
                var curNext = nextCorner;

                Parallel.For(0, outRows, ly =>
                {
                    var big = result.Span;
                    int from = ly * bigWidth;
                    long to = ((long)(top * factor + ly) * outWidth + left * factor) * 4;

                    if (blendTop && ly < blendPx)
                    {
                        float wy = (ly + 0.5f) / blendPx, iy = 1f - wy;
                        int cornerRow = ly * blendPx;
                        for (int lx = 0; lx < outCols; lx++, from++, to += 4)
                        {
                            byte b = big[2 * bigPlane + from], g = big[bigPlane + from], r = big[from];
                            if (holdRightCorner && lx >= stridePx)
                            {
                                int ci = (cornerRow + (lx - stridePx)) * 3;
                                curNext![ci] = b; curNext[ci + 1] = g; curNext[ci + 2] = r;
                                continue;
                            }
                            float cb = b, cg = g, cr = r;
                            if (blendLeft && lx < blendPx)
                            {
                                float wx = (lx + 0.5f) / blendPx, ix = 1f - wx;
                                int ci = (cornerRow + lx) * 3;
                                cb = curLeft![ci] * ix + b * wx;
                                cg = curLeft[ci + 1] * ix + g * wx;
                                cr = curLeft[ci + 2] * ix + r * wx;
                            }
                            output[to] = (byte)(output[to] * iy + cb * wy + 0.5f);
                            output[to + 1] = (byte)(output[to + 1] * iy + cg * wy + 0.5f);
                            output[to + 2] = (byte)(output[to + 2] * iy + cr * wy + 0.5f);
                            output[to + 3] = 255;
                        }
                    }
                    else if (blendLeft)
                    {
                        int lx = 0;
                        for (; lx < blendPx; lx++, from++, to += 4)
                        {
                            float wx = (lx + 0.5f) / blendPx, ix = 1f - wx;
                            output[to] = (byte)(output[to] * ix + big[2 * bigPlane + from] * wx + 0.5f);
                            output[to + 1] = (byte)(output[to + 1] * ix + big[bigPlane + from] * wx + 0.5f);
                            output[to + 2] = (byte)(output[to + 2] * ix + big[from] * wx + 0.5f);
                            output[to + 3] = 255;
                        }
                        for (; lx < outCols; lx++, from++, to += 4)
                        {
                            output[to] = big[2 * bigPlane + from];
                            output[to + 1] = big[bigPlane + from];
                            output[to + 2] = big[from];
                            output[to + 3] = 255;
                        }
                    }
                    else
                    {
                        for (int lx = 0; lx < outCols; lx++, from++, to += 4)
                        {
                            output[to] = big[2 * bigPlane + from];
                            output[to + 1] = big[bigPlane + from];
                            output[to + 2] = big[from];
                            output[to + 3] = 255;
                        }
                    }
                });

                if (holdRightCorner)
                    (leftCorner, nextCorner) = (nextCorner, leftCorner);
            }
        }

        int[] inputDims = { 1, 3, tileH, tileW };
        var inputArr = new float[3 * plane];
        var nextArr = count > 1 ? new float[3 * plane] : inputArr;
        // Two ping-pong output buffers for D3D12 so Place on tile i overlaps GPU work on tile i+1.
        byte[]? d3dOut = useD3D12 ? new byte[3 * bigPlane] : null;
        byte[]? d3dNextOut = useD3D12 && count > 1 ? new byte[3 * bigPlane] : d3dOut;

        Fill(0, inputArr);
        Task placing = Task.CompletedTask, filling = Task.CompletedTask;
        try
        {
            for (int tileIndex = 0; tileIndex < count; tileIndex++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (tileIndex + 1 < count)
                {
                    int following = tileIndex + 1;
                    var free = nextArr;
                    filling = Task.Run(() => Fill(following, free));
                }

                ReadOnlyMemory<byte> tileOut;
                IDisposable? owner = null;
                if (useD3D12)
                {
                    if (D3D12Upscaler.TryRun(inputArr, factor, d3dOut!))
                    {
                        tileOut = d3dOut!;
                    }
                    else
                    {
                        // Transparent mid-job fallback from D3D12 to DirectML (which in turn falls back to CPU if needed).
                        d3d12Unavailable = true;
                        useD3D12 = false;
                        // The other engines only know the regular tile: a small photo starts over there.
                        if (usableW != spec.Usable)
                            return Enlarge(source, width, height, factor, model, progress, cancellationToken);
                        AiSession.Upscaling.Prepare(gpuFile, cpuFile);
                        var onnxRes = AiSession.Upscaling.Run(spec.Input, new DenseTensor<float>(inputArr, inputDims), OutputName(factor));
                        tileOut = ((DenseTensor<byte>)onnxRes[0].AsTensor<byte>()).Buffer;
                        owner = onnxRes;
                    }
                }
                else
                {
                    var onnxRes = AiSession.Upscaling.Run(spec.Input, new DenseTensor<float>(inputArr, inputDims), OutputName(factor));
                    tileOut = ((DenseTensor<byte>)onnxRes[0].AsTensor<byte>()).Buffer;
                    owner = onnxRes;
                }

                int currentIdx = tileIndex;
                try { placing.GetAwaiter().GetResult(); }
                catch { owner?.Dispose(); throw; }
                placing = Task.Run(() => PlaceBuffer(currentIdx, tileOut, owner));
                filling.GetAwaiter().GetResult();
                (inputArr, nextArr) = (nextArr, inputArr);
                if (useD3D12)
                    (d3dOut, d3dNextOut) = (d3dNextOut, d3dOut);
                progress?.Report(Math.Min(0.99, (tileIndex + 1) / (double)count));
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

    // Fully transparent pixels usually hide black (Remove background writes them so). The model would see a hard dark
    // border around the subject and bring some of it inside: the colors at the edge are carried outwards first.
    internal static void SpreadColors(byte[] pixels, int width, int height)
    {
        const int reach = 24;
        long count = (long)width * height;
        var known = new bool[count];
        long blue = 0, green = 0, red = 0, visible = 0;
        for (long index = 0; index < count; index++)
        {
            long at = index * 4;
            if (pixels[at + 3] == 0)
                continue;
            known[index] = true;
            blue += pixels[at];
            green += pixels[at + 1];
            red += pixels[at + 2];
            visible++;
        }
        if (visible == 0 || visible == count)
            return;

        var edge = new List<long>();
        for (long index = 0; index < count; index++)
            if (!known[index] && Neighbors(index).Found > 0)
                edge.Add(index);
        for (int step = 0; step < reach && edge.Count > 0; step++)
        {
            // All of a ring is computed before it counts as known, so the direction of the scan leaves no trace.
            foreach (long index in edge)
            {
                var (found, b, g, r) = Neighbors(index);
                pixels[index * 4] = (byte)(b / found);
                pixels[index * 4 + 1] = (byte)(g / found);
                pixels[index * 4 + 2] = (byte)(r / found);
            }
            foreach (long index in edge)
                known[index] = true;
            var next = new HashSet<long>();
            foreach (long index in edge)
            {
                int x = (int)(index % width), y = (int)(index / width);
                for (int ny = Math.Max(0, y - 1); ny <= Math.Min(height - 1, y + 1); ny++)
                    for (int nx = Math.Max(0, x - 1); nx <= Math.Min(width - 1, x + 1); nx++)
                        if (!known[(long)ny * width + nx])
                            next.Add((long)ny * width + nx);
            }
            edge = new List<long>(next);
        }
        // Further away only the average, so no other border is left near the subject.
        byte meanBlue = (byte)(blue / visible), meanGreen = (byte)(green / visible), meanRed = (byte)(red / visible);
        for (long index = 0; index < count; index++)
            if (!known[index])
                (pixels[index * 4], pixels[index * 4 + 1], pixels[index * 4 + 2]) = (meanBlue, meanGreen, meanRed);

        (int Found, int B, int G, int R) Neighbors(long index)
        {
            int x = (int)(index % width), y = (int)(index / width), found = 0, b = 0, g = 0, r = 0;
            for (int ny = Math.Max(0, y - 1); ny <= Math.Min(height - 1, y + 1); ny++)
                for (int nx = Math.Max(0, x - 1); nx <= Math.Min(width - 1, x + 1); nx++)
                {
                    long other = (long)ny * width + nx;
                    if (!known[other])
                        continue;
                    found++;
                    b += pixels[other * 4];
                    g += pixels[other * 4 + 1];
                    r += pixels[other * 4 + 2];
                }
            return (found, b, g, r);
        }
    }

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
            {
                long at = (row + x) * 4;
                output[at + 3] = large[row + x];
                if (large[row + x] == 0)
                    output[at] = output[at + 1] = output[at + 2] = 0; // nothing to see: a smaller file
            }
        });
    }

    internal static string Temporary(List<string> temporary, string extension) => ExternalTools.Temporary(temporary, extension);

    internal static void Delete(string file) => ExternalTools.Delete(file);
}
