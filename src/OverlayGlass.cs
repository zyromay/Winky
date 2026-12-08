using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Winky;

internal sealed class OverlayGlass : FrameworkElement
{
    internal readonly record struct Surface(Rect Bounds, double Radius)
    {
        internal bool IsVisible => !Bounds.IsEmpty && Bounds.Width > 0 && Bounds.Height > 0;
    }

    private const int MaxSceneSide = 4096;
    private Surface picker;
    private Surface panel;
    private Surface status;
    private Surface bubble; // the updates bubble above the palette
    private int sceneWidth;
    private int sceneHeight;
    private double scale;
    private BitmapSource? desktop;
    private byte[]? pixels;
    // The glass of each surface (picker, panel, status). The math runs off the UI thread and leaves its result
    // in a pooled buffer; the UI thread copies it into one WriteableBitmap per surface that's reused frame
    // after frame. A new frozen bitmap per frame (as before) meant ~100 MB/s of garbage while dragging and
    // full garbage collections that froze the palette.
    private sealed record GlassImage(byte[] Pixels, int Width, int Height);
    private readonly object frameSync = new();
    private readonly GlassImage?[] frames = new GlassImage?[4];
    private readonly bool[] framesDirty = new bool[4];
    private readonly WriteableBitmap?[] bitmaps = new WriteableBitmap?[4];

    private GlassImage? pickerGlass { set => Store(0, value); }
    private GlassImage? panelGlass { set => Store(1, value); }
    private GlassImage? statusGlass { set => Store(2, value); }
    private GlassImage? bubbleGlass { set => Store(3, value); }

    private void Store(int slot, GlassImage? image)
    {
        GlassImage? replaced;
        lock (frameSync)
        {
            replaced = frames[slot];
            frames[slot] = image;
            framesDirty[slot] = true;
        }
        if (replaced is not null)
            System.Buffers.ArrayPool<byte>.Shared.Return(replaced.Pixels);
    }

    // UI thread: the newest glass of each surface goes into its bitmap.
    private void Present()
    {
        for (int slot = 0; slot < 4; slot++)
        {
            GlassImage? image;
            lock (frameSync)
            {
                if (!framesDirty[slot])
                    continue;
                image = frames[slot];
                frames[slot] = null;
                framesDirty[slot] = false;
            }
            if (image is null)
            {
                bitmaps[slot] = null;
                continue;
            }
            var bitmap = bitmaps[slot];
            if (bitmap is null || bitmap.PixelWidth != image.Width || bitmap.PixelHeight != image.Height)
                bitmaps[slot] = bitmap = new WriteableBitmap(image.Width, image.Height, 96, 96, PixelFormats.Bgra32, null);
            bitmap.WritePixels(new Int32Rect(0, 0, image.Width, image.Height), image.Pixels, image.Width * 4, 0);
            System.Buffers.ArrayPool<byte>.Shared.Return(image.Pixels);
        }
    }

    private static void Draw(DrawingContext dc, Surface surface, BitmapSource? bitmap)
    {
        if (bitmap is null)
            return;
        dc.PushClip(new RectangleGeometry(surface.Bounds, surface.Radius, surface.Radius));
        dc.DrawImage(bitmap, surface.Bounds);
        dc.Pop();
    }

    private void Redraw()
    {
        Present();
        InvalidateVisual();
        Refracted?.Invoke();
    }

    // Brightness (0–1) of what shows through the center of each surface: the overlay uses it
    // to darken or lighten the tint just enough to keep text readable, like Apple's glass does.
    private double pickerLight, panelLight, statusLight, bubbleLight;
    internal double? PickerLight => bitmaps[0] is null ? null : pickerLight;
    internal double? PanelLight => bitmaps[1] is null ? null : panelLight;
    internal double? StatusLight => bitmaps[2] is null ? null : statusLight;
    internal double? BubbleLight => bitmaps[3] is null ? null : bubbleLight;
    internal event Action? Refracted;

    // Glass strength chosen in Settings (0 = subtle, 1 = strong): lens, blur, light and colors.
    internal double Strength { get; private set; } = .5;

    // Dispersion (0–1): how much the refractive index changes with wavelength. Red bends less than violet,
    // so where there's contrast behind, the edge opens into a spectrum, like sunlight in a drop or a prism.
    internal double Prism { get; private set; } = .5;

    internal void SetPrism(double prism)
    {
        lock (sync)
        {
            prism = Math.Clamp(prism, 0, 1);
            if (prism == Prism)
                return;
            Prism = prism;
            if (desktop is not null && pixels is not null)
            {
                pickerGlass = Refract(picker, out pickerLight);
                panelGlass = Refract(panel, out panelLight);
                statusGlass = Refract(status, out statusLight);
                bubbleGlass = Refract(bubble, out bubbleLight);
                Redraw();
            }
        }
    }

    internal void SetStrength(double strength)
    {
        lock (sync)
        {
            strength = Math.Clamp(strength, 0, 1);
            if (strength == Strength)
                return;
            Strength = strength;
            if (desktop is not null)
            {
                pixels = null;
                frost = null;
                Update(picker, panel, status);
            }
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetWindowDisplayAffinity(IntPtr window, uint affinity);

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmFlush();

    // Capture while the palette is open: Winky's window is excluded from the capture (Windows 10 2004+),
    // so the glass follows windows that open or move underneath. Without exclusion nothing is captured,
    // otherwise the glass would photograph itself. The "fingerprint" value skips useless updates.
    internal static BitmapSource? CaptureBehind(IntPtr window, System.Drawing.Rectangle bounds, out long fingerprint)
    {
        fingerprint = 0;
        if (!SetWindowDisplayAffinity(window, 0x11))
            return null;
        try
        {
            DwmFlush();
            return CaptureDesktop(bounds, out fingerprint);
        }
        finally
        {
            SetWindowDisplayAffinity(window, 0);
        }
    }

    // Same as CaptureBehind, but the wait for the compositor and the copy run off the UI thread,
    // so refreshing many times a second never stalls the palette.
    // stayExcluded: while it returns true (palette being dragged) the window stays out of captures
    // instead of being switched back on, so captures can run back to back.
    internal static async System.Threading.Tasks.Task<(BitmapSource? Snapshot, long Fingerprint)> CaptureBehindAsync(
        IntPtr window, System.Drawing.Rectangle bounds, Func<bool>? stayExcluded = null)
    {
        if (!SetWindowDisplayAffinity(window, 0x11))
            return (null, 0);
        try
        {
            return await System.Threading.Tasks.Task.Run(() =>
            {
                DwmFlush();
                var snapshot = CaptureDesktop(bounds, out long fingerprint);
                return (snapshot, fingerprint);
            });
        }
        finally
        {
            if (stayExcluded?.Invoke() != true)
                SetWindowDisplayAffinity(window, 0);
        }
    }

    internal static void IncludeInCapture(IntPtr window) => SetWindowDisplayAffinity(window, 0);

    // A capture of part of the screen as raw BGRA rows in a pooled buffer (stride = width × 4), for patches:
    // no bitmap objects per capture, and the GDI bitmap it's copied through is reused while the size stays.
    internal sealed record RawCapture(byte[] Pixels, int Width, int Height, long Fingerprint);

    internal static async System.Threading.Tasks.Task<RawCapture?> CaptureBehindRawAsync(
        IntPtr window, System.Drawing.Rectangle bounds, Func<bool>? stayExcluded = null)
    {
        if (!SetWindowDisplayAffinity(window, 0x11))
            return null;
        try
        {
            return await System.Threading.Tasks.Task.Run(() =>
            {
                DwmFlush();
                return CaptureRaw(bounds);
            });
        }
        finally
        {
            if (stayExcluded?.Invoke() != true)
                SetWindowDisplayAffinity(window, 0);
        }
    }

    internal static void Release(RawCapture capture) => System.Buffers.ArrayPool<byte>.Shared.Return(capture.Pixels);

    private static readonly object captureSync = new();
    private static System.Drawing.Bitmap? captureBitmap;

    private static RawCapture? CaptureRaw(System.Drawing.Rectangle bounds)
    {
        lock (captureSync)
        {
            try
            {
                if (captureBitmap is null || captureBitmap.Width != bounds.Width || captureBitmap.Height != bounds.Height)
                {
                    captureBitmap?.Dispose();
                    captureBitmap = new System.Drawing.Bitmap(bounds.Width, bounds.Height, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
                }
                using (var graphics = System.Drawing.Graphics.FromImage(captureBitmap))
                    graphics.CopyFromScreen(bounds.Location, System.Drawing.Point.Empty, bounds.Size);
                var data = captureBitmap.LockBits(new System.Drawing.Rectangle(System.Drawing.Point.Empty, bounds.Size),
                    System.Drawing.Imaging.ImageLockMode.ReadOnly, captureBitmap.PixelFormat);
                try
                {
                    int rowBytes = bounds.Width * 4;
                    var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(rowBytes * bounds.Height);
                    for (int y = 0; y < bounds.Height; y++)
                        System.Runtime.InteropServices.Marshal.Copy(data.Scan0 + y * data.Stride, buffer, y * rowBytes, rowBytes);
                    long hash = 17;
                    for (int y = 0; y < bounds.Height; y += 6)
                        for (int x = y % 12; x < bounds.Width; x += 12)
                            hash = hash * 31 + (BitConverter.ToInt32(buffer, y * rowBytes + x * 4) & 0xFFFFFF);
                    return new RawCapture(buffer, bounds.Width, bounds.Height, hash);
                }
                finally
                {
                    captureBitmap.UnlockBits(data);
                }
            }
            catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or ArgumentException)
            {
                return null;
            }
        }
    }

    internal static BitmapSource? CaptureDesktop(System.Drawing.Rectangle bounds) => CaptureDesktop(bounds, out _);

    private static BitmapSource? CaptureDesktop(System.Drawing.Rectangle bounds, out long fingerprint)
    {
        fingerprint = 0;
        try
        {
            using var bitmap = new System.Drawing.Bitmap(bounds.Width, bounds.Height, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
            using (var graphics = System.Drawing.Graphics.FromImage(bitmap))
                graphics.CopyFromScreen(bounds.Location, System.Drawing.Point.Empty, bounds.Size);

            var data = bitmap.LockBits(new System.Drawing.Rectangle(System.Drawing.Point.Empty, bounds.Size),
                System.Drawing.Imaging.ImageLockMode.ReadOnly, bitmap.PixelFormat);
            try
            {
                long hash = 17;
                for (int y = 0; y < bounds.Height; y += 6)
                    for (int x = y % 12; x < bounds.Width; x += 12)
                        hash = hash * 31 + (System.Runtime.InteropServices.Marshal.ReadInt32(data.Scan0, y * data.Stride + x * 4) & 0xFFFFFF);
                fingerprint = hash;
                var snapshot = BitmapSource.Create(bounds.Width, bounds.Height, 96, 96,
                    PixelFormats.Bgr32, null, data.Scan0, data.Stride * bounds.Height, data.Stride);
                snapshot.Freeze();
                return snapshot;
            }
            finally
            {
                bitmap.UnlockBits(data);
            }
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    internal void SetDesktop(BitmapSource? snapshot)
    {
        lock (sync)
        {
            desktop = snapshot;
            pixels = null;
            frost = null;
            pickerGlass = null;
            panelGlass = null;
            statusGlass = null;
            bubbleGlass = null;
            Redraw();
        }
    }

    // New capture with the same surfaces: scene, frost and glass are recomputed.
    internal void Refresh(BitmapSource snapshot)
    {
        lock (sync)
        {
            desktop = snapshot;
            pixels = null;
            frost = null;
            Update(picker, panel, status);
        }
    }

    // Area of the scene (in captured pixels) covered by the glass surfaces plus a margin, or null when
    // only a full capture can refresh the scene (no scene yet, or the scene is resampled from the capture).
    internal Int32Rect? PatchArea(int margin)
    {
        if (pixels is null || desktop is null || desktop.PixelWidth != sceneWidth || desktop.PixelHeight != sceneHeight)
            return null;
        var area = Rect.Empty;
        foreach (var surface in new[] { picker, panel, status, bubble })
            if (surface.IsVisible)
                area.Union(surface.Bounds);
        if (area.IsEmpty)
            return null;
        int left = Math.Max(0, (int)Math.Floor(area.Left * scale) - margin);
        int top = Math.Max(0, (int)Math.Floor(area.Top * scale) - margin);
        int right = Math.Min(sceneWidth, (int)Math.Ceiling(area.Right * scale) + margin);
        int bottom = Math.Min(sceneHeight, (int)Math.Ceiling(area.Bottom * scale) + margin);
        return right > left && bottom > top ? new Int32Rect(left, top, right - left, bottom - top) : null;
    }

    // Fresh capture of only the area behind the glass: copied into the scene, then only that part of the
    // two blur levels is recomputed. A few ms instead of a full-screen capture, so the glass can follow
    // a page scrolling underneath many times a second.
    // Runs off the UI thread; every other change to the scene takes the same lock.
    // fast: while dragging, the lighter spectrum (see Refract) so content keeps up with the movement.
    internal async System.Threading.Tasks.Task PatchAsync(RawCapture capture, Int32Rect area, bool fast = false)
    {
        bool done = await System.Threading.Tasks.Task.Run(() => Patch(capture, area, fast));
        if (done)
        {
            Patches++;
            Redraw();
        }
    }

    // Patches applied so far (the test bench reads it to measure how often the glass content refreshes).
    internal int Patches { get; private set; }
    internal int Refractions, ShapeBuilds; // test bench counters

    private readonly object sync = new();

    private bool Patch(RawCapture capture, Int32Rect area, bool fast)
    {
        lock (sync)
        {
            try
            {
                if (pixels is null || frost is null || soft is null || area.X + area.Width > sceneWidth || area.Y + area.Height > sceneHeight
                    || capture.Width < area.Width || capture.Height < area.Height)
                    return false;
                for (int y = 0; y < area.Height; y++)
                    Buffer.BlockCopy(capture.Pixels, y * capture.Width * 4, pixels, ((area.Y + y) * sceneWidth + area.X) * 4, area.Width * 4);
            }
            finally
            {
                Release(capture);
            }
            BlurArea(frost, frostWidth, frostHeight, FrostStep, Math.Max(1, (int)Math.Round(4 * scale)), 3, area);
            BlurArea(soft, softWidth, softHeight, SoftStep, Math.Max(1, (int)Math.Round(1.5 * scale)), 2, area);
            Surface p, q, r, u;
            lock (surfaceSync)
                (p, q, r, u) = (picker, panel, status, bubble);
            pickerGlass = Refract(p, out pickerLight, fast);
            panelGlass = Refract(q, out panelLight, fast);
            statusGlass = Refract(r, out statusLight, fast);
            bubbleGlass = Refract(u, out bubbleLight, fast);
            return true;
        }
    }

    // Same result as Blurred for the cells touched by the area: the box blur of n passes with radius r
    // reaches n·r cells, so a window that much wider on each side, blurred on its own, is exact inside.
    private void BlurArea(float[] target, int width, int height, int step, int radius, int passes, Int32Rect area)
    {
        int pad = radius * passes;
        int changedLeft = area.X / step, changedTop = area.Y / step;
        int changedRight = Math.Min(width, (area.X + area.Width + step - 1) / step);
        int changedBottom = Math.Min(height, (area.Y + area.Height + step - 1) / step);
        int x0 = Math.Max(0, changedLeft - 2 * pad), y0 = Math.Max(0, changedTop - 2 * pad);
        int x1 = Math.Min(width, changedRight + 2 * pad), y1 = Math.Min(height, changedBottom + 2 * pad);
        int w = x1 - x0, h = y1 - y0;
        if (w <= 0 || h <= 0)
            return;
        var pool = System.Buffers.ArrayPool<float>.Shared;
        var a = pool.Rent(w * h * 3);
        var t = pool.Rent(w * h * 3);
        System.Threading.Tasks.Parallel.For(0, h, Workers, y =>
        {
            for (int x = 0; x < w; x++)
            {
                float r = 0, g = 0, b = 0; int n = 0;
                int cy = y + y0, cx = x + x0;
                for (int sy = cy * step; sy < Math.Min(sceneHeight, (cy + 1) * step); sy++)
                    for (int sx = cx * step; sx < Math.Min(sceneWidth, (cx + 1) * step); sx++)
                    {
                        int i = (sy * sceneWidth + sx) * 4;
                        b += pixels![i]; g += pixels[i + 1]; r += pixels[i + 2]; n++;
                    }
                int o = (y * w + x) * 3;
                a[o] = b / n; a[o + 1] = g / n; a[o + 2] = r / n;
            }
        });
        for (int pass = 0; pass < passes; pass++)
        {
            BoxBlur(a, t, w, h, radius, true);
            BoxBlur(t, a, w, h, radius, false);
        }
        int wx0 = Math.Max(0, changedLeft - pad), wx1 = Math.Min(width, changedRight + pad);
        int wy0 = Math.Max(0, changedTop - pad), wy1 = Math.Min(height, changedBottom + pad);
        for (int y = wy0; y < wy1; y++)
            Array.Copy(a, ((y - y0) * w + (wx0 - x0)) * 3, target, (y * width + wx0) * 3, (wx1 - wx0) * 3);
        pool.Return(a);
        pool.Return(t);
    }

    internal void Update(Surface picker, Surface panel, Surface status = default)
    {
        lock (sync)
        {
            if (desktop is null || ActualWidth <= 0 || ActualHeight <= 0)
                return;

            // at the screen's real resolution (Windows scaling included), otherwise edges come out jagged
            double dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
            double newScale = Math.Min(dpi, MaxSceneSide / Math.Max(ActualWidth, ActualHeight));
            int width = Math.Max(1, (int)Math.Ceiling(ActualWidth * newScale));
            int height = Math.Max(1, (int)Math.Ceiling(ActualHeight * newScale));
            bool rebuild = pixels is null || width != sceneWidth || height != sceneHeight || newScale != scale;
            if (rebuild)
            {
                sceneWidth = width;
                sceneHeight = height;
                scale = newScale;
                SampleDesktop();
            }

            if (rebuild || picker != this.picker)
                pickerGlass = Refract(picker, out pickerLight);
            if (rebuild || panel != this.panel)
                panelGlass = Refract(panel, out panelLight);
            if (rebuild || status != this.status)
                statusGlass = Refract(status, out statusLight);
            if (rebuild)
                bubbleGlass = Refract(bubble, out bubbleLight);
            if (!rebuild && picker == this.picker && panel == this.panel && status == this.status)
                return;

            lock (surfaceSync)
                (this.picker, this.panel, this.status) = (picker, panel, status);
            Redraw();
        }
    }

    private readonly object surfaceSync = new();

    // The updates bubble: glass like the palette, recomputed only when it moves, appears or goes away.
    internal void SetBubble(Surface surface)
    {
        lock (sync)
        {
            if (surface == bubble)
                return;
            lock (surfaceSync)
                bubble = surface;
            if (desktop is null || pixels is null)
                return;
            bubbleGlass = Refract(surface, out bubbleLight);
            Redraw();
        }
    }

    // While the palette is dragged: the glass already computed moves with it at once, without waiting for a
    // patch in progress, and the next capture refreshes what shows through. False when a size changed,
    // which needs a real Update.
    // moved: false when nothing changed place. The glass must then not be refracted again: a refraction
    // retints the palette, the new tint runs a layout pass, and that pass lands here once more, so
    // following it anyway kept the glass math spinning ~400 times a second while dragging.
    internal bool Move(Surface picker, Surface panel, Surface status, out bool moved)
    {
        static bool SameSize(Surface a, Surface b) => a.IsVisible == b.IsVisible &&
            (!a.IsVisible || (Math.Abs(a.Bounds.Width - b.Bounds.Width) < .5 && Math.Abs(a.Bounds.Height - b.Bounds.Height) < .5));
        moved = false;
        lock (surfaceSync)
        {
            if (pixels is null || !SameSize(picker, this.picker) || !SameSize(panel, this.panel) || !SameSize(status, this.status))
                return false;
            if (picker == this.picker && panel == this.panel && status == this.status)
                return true;
            (this.picker, this.panel, this.status) = (picker, panel, status);
        }
        moved = true;
        InvalidateVisual();
        return true;
    }

    // After Move: the glass is computed again for the new place, off the UI thread. Only the newest
    // position matters, so requests that arrive meanwhile collapse into one.
    // fast: lighter spectrum while dragging; false once released, for the full glass again.
    private bool following, followPending, followFast;

    internal async void Follow(bool fast = true)
    {
        followPending = true;
        followFast = fast;
        if (following)
            return;
        following = true;
        try
        {
            while (followPending)
            {
                followPending = false;
                bool light = followFast;
                bool done = await System.Threading.Tasks.Task.Run(() =>
                {
                    lock (sync)
                    {
                        if (pixels is null || frost is null || soft is null)
                            return false;
                        Surface p, q, r, u;
                        lock (surfaceSync)
                            (p, q, r, u) = (picker, panel, status, bubble);
                        pickerGlass = Refract(p, out pickerLight, light);
                        panelGlass = Refract(q, out panelLight, light);
                        statusGlass = Refract(r, out statusLight, light);
                        bubbleGlass = Refract(u, out bubbleLight, light);
                        return true;
                    }
                });
                if (done)
                    Redraw();
            }
        }
        finally
        {
            following = false;
        }
    }

    // The glass math leaves two cores free, so the UI and WPF's render thread never wait for it.
    private static readonly System.Threading.Tasks.ParallelOptions Workers = new()
    {
        MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 2)
    };

    protected override void OnRender(DrawingContext dc)
    {
        Draw(dc, picker, bitmaps[0]);
        Draw(dc, panel, bitmaps[1]);
        Draw(dc, status, bitmaps[2]);
        Draw(dc, bubble, bitmaps[3]);
    }

    private void SampleDesktop()
    {
        // the capture already has the scene size: pixels are copied without redrawing
        if (desktop!.PixelWidth == sceneWidth && desktop.PixelHeight == sceneHeight &&
            (desktop.Format == PixelFormats.Bgr32 || desktop.Format == PixelFormats.Bgra32 || desktop.Format == PixelFormats.Pbgra32))
        {
            pixels = new byte[sceneWidth * sceneHeight * 4];
            desktop.CopyPixels(pixels, sceneWidth * 4, 0);
            BuildFrost();
            return;
        }
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
            dc.DrawImage(desktop!, new Rect(0, 0, sceneWidth, sceneHeight));

        var bitmap = new RenderTargetBitmap(sceneWidth, sceneHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        pixels = new byte[sceneWidth * sceneHeight * 4];
        bitmap.CopyPixels(pixels, sceneWidth * 4, 0);
        BuildFrost();
    }

    // Two blur levels of the scene: "frost" (1/4, strong, for frosted glass when the Glass slider is low)
    // and "soft" (1/2, light, the almost clear transparency of Apple's glass). The center blends between them with the slider.
    private const int FrostStep = 4, SoftStep = 2;
    private int frostWidth, frostHeight, softWidth, softHeight;
    private float[]? frost;
    private float[]? soft;

    private void BuildFrost()
    {
        frost = Blurred(FrostStep, Math.Max(1, (int)Math.Round(4 * scale)), 3, out frostWidth, out frostHeight);
        soft = Blurred(SoftStep, Math.Max(1, (int)Math.Round(1.5 * scale)), 2, out softWidth, out softHeight);
    }

    private float[] Blurred(int step, int radius, int passes, out int width, out int height)
    {
        int w = width = Math.Max(1, sceneWidth / step);
        height = Math.Max(1, sceneHeight / step);
        var a = new float[width * height * 3];
        System.Threading.Tasks.Parallel.For(0, height, Workers, y =>
        {
            for (int x = 0; x < w; x++)
            {
                float r = 0, g = 0, b = 0; int n = 0;
                for (int sy = y * step; sy < Math.Min(sceneHeight, (y + 1) * step); sy++)
                    for (int sx = x * step; sx < Math.Min(sceneWidth, (x + 1) * step); sx++)
                    {
                        int i = (sy * sceneWidth + sx) * 4;
                        b += pixels![i]; g += pixels[i + 1]; r += pixels[i + 2]; n++;
                    }
                int o = (y * w + x) * 3;
                a[o] = b / n; a[o + 1] = g / n; a[o + 2] = r / n;
            }
        });
        var t = new float[a.Length];
        for (int pass = 0; pass < passes; pass++)
        {
            BoxBlur(a, t, width, height, radius, true);
            BoxBlur(t, a, width, height, radius, false);
        }
        return a;
    }

    private static void BoxBlur(float[] source, float[] target, int width, int height, int radius, bool horizontal)
    {
        // running sum along each line, edges clamped; plain index arithmetic so it stays in the hot loop
        int lines = horizontal ? height : width, length = horizontal ? width : height;
        int stride = horizontal ? 3 : width * 3, last = length - 1;
        float norm = 1f / (2 * radius + 1);
        System.Threading.Tasks.Parallel.For(0, lines, Workers, line =>
        {
            int start = horizontal ? line * width * 3 : line * 3;
            for (int c = 0; c < 3; c++)
            {
                int origin = start + c;
                float sum = 0;
                for (int k = -radius; k <= radius; k++)
                    sum += source[origin + Math.Clamp(k, 0, last) * stride];
                for (int k = 0; k < length; k++)
                {
                    target[origin + k * stride] = sum * norm;
                    int add = Math.Min(k + radius + 1, last), remove = Math.Max(k - radius, 0);
                    sum += source[origin + add * stride] - source[origin + remove * stride];
                }
            }
        });
    }

    // Bilinear interpolation of the three channels at a point of the blurred scene.
    private static void Bilinear3(float[] buffer, int width, int height, int step, double x, double y,
        out double blue, out double green, out double red)
    {
        x = Math.Clamp(x / step - .5, 0, width - 1);
        y = Math.Clamp(y / step - .5, 0, height - 1);
        int left = (int)x, top = (int)y;
        int right = Math.Min(left + 1, width - 1), bottom = Math.Min(top + 1, height - 1);
        double h = x - left, v = y - top;
        double w00 = (1 - h) * (1 - v), w10 = h * (1 - v), w01 = (1 - h) * v, w11 = h * v;
        int i00 = (top * width + left) * 3, i10 = (top * width + right) * 3;
        int i01 = (bottom * width + left) * 3, i11 = (bottom * width + right) * 3;
        blue = buffer[i00] * w00 + buffer[i10] * w10 + buffer[i01] * w01 + buffer[i11] * w11;
        green = buffer[i00 + 1] * w00 + buffer[i10 + 1] * w10 + buffer[i01 + 1] * w01 + buffer[i11 + 1] * w11;
        red = buffer[i00 + 2] * w00 + buffer[i10 + 2] * w10 + buffer[i01 + 2] * w01 + buffer[i11 + 2] * w11;
    }

    // Glass color at a point of the scene: blend between frosted and clear (clarity 0 → frosted, 1 → clear).
    private void Look(double x, double y, double clarity, out double blue, out double green, out double red)
    {
        Bilinear3(frost!, frostWidth, frostHeight, FrostStep, x, y, out double fb, out double fg, out double fr);
        Bilinear3(soft!, softWidth, softHeight, SoftStep, x, y, out double sb, out double sg, out double sr);
        blue = fb + (sb - fb) * clarity;
        green = fg + (sg - fg) * clarity;
        red = fr + (sr - fr) * clarity;
    }

    // Spectrum samples: t = -1 red … +1 violet, with their weight on R, G and B (normalized Gaussians,
    // a bit of red in violet too). With zero dispersion the sum gives back the original color.
    private const int SpectrumSamples = 9;
    private static readonly double[] SpectrumT = new double[SpectrumSamples];
    private static readonly double[,] SpectrumWeight = BuildSpectrum();
    // Light version for dragging: red, green and violet only, each channel still adding up to 1.
    private static readonly double[] FastSpectrumT = { -1, 0, 1 };
    private static readonly double[,] FastSpectrumWeight = BuildFastSpectrum();

    private static double[,] BuildFastSpectrum()
    {
        int[] picks = { 0, SpectrumSamples / 2, SpectrumSamples - 1 };
        var weight = new double[picks.Length, 3];
        for (int c = 0; c < 3; c++)
        {
            double sum = 0;
            foreach (int k in picks)
                sum += SpectrumWeight[k, c];
            for (int j = 0; j < picks.Length; j++)
                weight[j, c] = SpectrumWeight[picks[j], c] / sum;
        }
        return weight;
    }

    private static double[,] BuildSpectrum()
    {
        var weight = new double[SpectrumSamples, 3]; // B, G, R like the pixels
        var sum = new double[3];
        for (int k = 0; k < SpectrumSamples; k++)
        {
            double t = -1 + 2.0 * k / (SpectrumSamples - 1);
            SpectrumT[k] = t;
            static double Bell(double t, double center, double width) => Math.Exp(-Math.Pow((t - center) / width, 2));
            weight[k, 2] = Bell(t, -.7, .45) + .3 * Bell(t, 1, .25);
            weight[k, 1] = Bell(t, 0, .42);
            weight[k, 0] = Bell(t, .7, .45);
            for (int c = 0; c < 3; c++)
                sum[c] += weight[k, c];
        }
        for (int k = 0; k < SpectrumSamples; k++)
            for (int c = 0; c < 3; c++)
                weight[k, c] /= sum[c];
        return weight;
    }

    // Everything about a surface that depends only on its size and the Glass setting, not on where it
    // is or what's behind it: lens profile, normals, light, clarity and the antialiased edge. Computed
    // once per size, so moving the palette (every frame while dragging) only samples the scene.
    private sealed class Shape
    {
        internal required float[] NormalX, NormalY, Drop, Light, Clarity;
        internal required byte[] Alpha;
    }

    private readonly System.Collections.Generic.Dictionary<(int Width, int Height, double Radius, double Strength), Shape> shapes = new();

    private Shape ShapeFor(int width, int height, double radius, double bevel, double clarity)
    {
        var key = (width, height, radius, Strength);
        if (shapes.TryGetValue(key, out var cached))
            return cached;
        if (shapes.Count > 12)
            shapes.Clear();
        ShapeBuilds++;
        int count = width * height;
        var shape = new Shape
        {
            NormalX = new float[count], NormalY = new float[count], Drop = new float[count],
            Light = new float[count], Clarity = new float[count], Alpha = new byte[count]
        };
        double halfWidth = width / 2.0, halfHeight = height / 2.0;
        double rimWidth = 1.6 * scale;
        const double lightX = -.6, lightY = -.8;
        System.Threading.Tasks.Parallel.For(0, height, Workers, row =>
        {
            double y = row + .5 - halfHeight;
            double dy = Math.Abs(y) - halfHeight + radius;
            for (int column = 0; column < width; column++)
            {
                double x = column + .5 - halfWidth;
                double dx = Math.Abs(x) - halfWidth + radius;
                double cornerX = Math.Max(0, dx), cornerY = Math.Max(0, dy);
                double cornerLength = Math.Sqrt(cornerX * cornerX + cornerY * cornerY);
                double edge = radius - cornerLength - Math.Min(Math.Max(dx, dy), 0);
                int i = row * width + column;
                // non-premultiplied Bgra32, antialiased edge; zero = outside, skipped when sampling
                shape.Alpha[i] = (byte)(255 * Math.Clamp(edge + .5, 0, 1));
                if (shape.Alpha[i] == 0)
                    continue;

                double normalX = 0, normalY = 0;
                if (cornerLength > 0)
                {
                    normalX = Math.CopySign(cornerX / cornerLength, x);
                    normalY = Math.CopySign(cornerY / cornerLength, y);
                }
                else if (dx >= dy)
                    normalX = Math.Sign(x);
                else
                    normalY = Math.Sign(y);

                // lens profile: d = 0 on the outline, 1 where the curve ends; circular-arc height
                double d = Math.Clamp(Math.Max(0, edge) / bevel, 0, 1);
                double heightProfile = Math.Sqrt(1 - (1 - d) * (1 - d));
                double drop = 1 - heightProfile; // 1 on the outline, 0 on the flat part

                // light: thin highlight on the outline (sides facing the light and the opposite side) and a glow inside the curve
                double facing = Math.Max(0, -(normalX * lightX + normalY * lightY));
                double backFacing = Math.Max(0, normalX * lightX + normalY * lightY);
                double rim = edge < rimWidth ? Math.Pow(1 - Math.Max(0, edge) / rimWidth, 1.5) : 0;
                double specular = rim * (.35 + .65 * Math.Pow(facing, 2) + .55 * Math.Pow(backFacing, 2));
                double innerGlow = Math.Pow(drop, 3) * (.10 + .22 * facing + .12 * backFacing);
                shape.NormalX[i] = (float)normalX;
                shape.NormalY[i] = (float)normalY;
                shape.Drop[i] = (float)drop;
                shape.Light[i] = (float)Math.Clamp((specular + innerGlow) * (.7 + .6 * Strength), 0, 1);
                // inside the curve the view is sharper (less frost), blended smoothly with the center
                shape.Clarity[i] = (float)(clarity + (1 - clarity) * Math.Min(1, drop * 1.6));
            }
        });
        shapes[key] = shape;
        return shape;
    }

    // Glass modeled on Apple's: the surface is a slab whose edge is rounded like a convex lens.
    // Edge height = circular arc; where the surface drops, light bends inward and the image
    // is compressed against the outline (offset = 1 − height). The center is almost clear, slightly blurred.
    // On the outline a thin highlight on two opposite sides (light from the top left, bounce at the bottom right)
    // and an inner glow; dispersion separates wavelengths where the lens bends most.
    // fast: while dragging, 3 wavelengths instead of 9 (the rainbow edge can't be told apart in motion
    // and it's most of the work); the full spectrum comes back when the palette is released.
    private GlassImage? Refract(Surface surface, out double luminance, bool fast = false)
    {
        luminance = 0;
        if (!surface.IsVisible || pixels is null || frost is null || soft is null)
            return null;

        var bounds = surface.Bounds;
        int left = (int)Math.Round(bounds.Left * scale);
        int top = (int)Math.Round(bounds.Top * scale);
        int width = Math.Max(1, (int)Math.Round(bounds.Width * scale));
        int height = Math.Max(1, (int)Math.Round(bounds.Height * scale));
        double halfWidth = width / 2.0, halfHeight = height / 2.0;
        double radius = Math.Min(surface.Radius * scale, Math.Min(halfWidth, halfHeight));
        double bevel = Math.Min((18 + 22 * Strength) * scale, Math.Min(halfWidth, halfHeight) * .45);
        double maxBend = bevel * (1.1 + 1.2 * Strength);
        double clarity = Math.Clamp(Strength * 1.25, 0, 1);
        double saturationBoost = 1 + .25 * Strength;
        double dispersion = .9 * Prism;
        System.Threading.Interlocked.Increment(ref Refractions);
        var shape = ShapeFor(width, height, radius, bevel, clarity);
        var glass = System.Buffers.ArrayPool<byte>.Shared.Rent(width * height * 4);
        var rowLight = new double[height];
        var rowCount = new int[height];

        // Rows are independent: they're computed on all cores but two, so the glass follows the palette while dragging.
        System.Threading.Tasks.Parallel.For(0, height, Workers, row =>
        {
            double lightSum = 0; int lightCount = 0;
            for (int column = 0; column < width; column++)
            {
                int i = row * width + column;
                byte alpha = shape.Alpha[i];
                if (alpha == 0)
                {
                    // pooled buffer: whatever was there before must not show through the corners
                    System.Runtime.CompilerServices.Unsafe.As<byte, int>(ref glass[i * 4]) = 0;
                    continue;
                }
                double normalX = shape.NormalX[i], normalY = shape.NormalY[i], drop = shape.Drop[i];
                double localClarity = shape.Clarity[i], light = shape.Light[i];
                double bend = -maxBend * drop;
                double px = left + column, py = top + row;
                double blue = 0, green = 0, red = 0;
                if (dispersion > 0 && drop > .002)
                {
                    double spread = maxBend * drop * dispersion * .5;
                    var samples = fast ? FastSpectrumT : SpectrumT;
                    var weight = fast ? FastSpectrumWeight : SpectrumWeight;
                    for (int k = 0; k < samples.Length; k++)
                    {
                        double b = bend - spread * samples[k];
                        Look(px + normalX * b, py + normalY * b, localClarity, out double kb, out double kg, out double kr);
                        blue += weight[k, 0] * kb;
                        green += weight[k, 1] * kg;
                        red += weight[k, 2] * kr;
                    }
                }
                else
                    Look(px + normalX * bend, py + normalY * bend, localClarity, out blue, out green, out red);

                blue += (255 - blue) * light;
                green += (255 - green) * light;
                red += (255 - red) * light;
                double gray = (Math.Clamp(blue, 0, 255) + Math.Clamp(green, 0, 255) + Math.Clamp(red, 0, 255)) / 3.0;
                int index = i * 4;
                glass[index] = (byte)Math.Clamp(gray + (Math.Clamp(blue, 0, 255) - gray) * saturationBoost, 0, 255);
                glass[index + 1] = (byte)Math.Clamp(gray + (Math.Clamp(green, 0, 255) - gray) * saturationBoost, 0, 255);
                glass[index + 2] = (byte)Math.Clamp(gray + (Math.Clamp(red, 0, 255) - gray) * saturationBoost, 0, 255);
                if (drop == 0 && (row & 3) == 0 && (column & 3) == 0)
                {
                    // quadratic mean: bright areas weigh more, they're the ones that cover white text
                    double luma = (.0722 * glass[index] + .7152 * glass[index + 1] + .2126 * glass[index + 2]) / 255;
                    lightSum += luma * luma;
                    lightCount++;
                }
                glass[index + 3] = alpha;
            }
            rowLight[row] = lightSum;
            rowCount[row] = lightCount;
        });

        double totalLight = 0; int totalCount = 0;
        for (int row = 0; row < height; row++)
        {
            totalLight += rowLight[row];
            totalCount += rowCount[row];
        }
        luminance = totalCount > 0 ? Math.Sqrt(totalLight / totalCount) : 0;
        return new GlassImage(glass, width, height);
    }
    private byte Sample(double x, double y, int channel)
    {
        x = Math.Clamp(x, 0, sceneWidth - 1);
        y = Math.Clamp(y, 0, sceneHeight - 1);
        int left = (int)x;
        int top = (int)y;
        int right = Math.Min(left + 1, sceneWidth - 1);
        int bottom = Math.Min(top + 1, sceneHeight - 1);
        double horizontal = x - left;
        double vertical = y - top;
        double a = Pixel(left, top) * (1 - horizontal) + Pixel(right, top) * horizontal;
        double b = Pixel(left, bottom) * (1 - horizontal) + Pixel(right, bottom) * horizontal;
        return (byte)(a * (1 - vertical) + b * vertical);

        byte Pixel(int column, int row) => pixels![(row * sceneWidth + column) * 4 + channel];
    }
}
