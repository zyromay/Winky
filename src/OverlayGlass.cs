using System;
using System.Runtime.CompilerServices;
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
    private Surface coach;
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
    private sealed record GlassImage(byte[] Pixels, int Width, int Height, double Luminance);
    private readonly object frameSync = new();
    private readonly GlassImage?[] frames = new GlassImage?[5];
    private readonly bool[] framesDirty = new bool[5];
    private readonly WriteableBitmap?[] bitmaps = new WriteableBitmap?[5];
    private readonly double[] lights = new double[5];

    private GlassImage? pickerGlass { set => Store(0, value); }
    private GlassImage? panelGlass { set => Store(1, value); }
    private GlassImage? statusGlass { set => Store(2, value); }
    private GlassImage? coachGlass { set => Store(4, value); }
    internal double? CoachLight => bitmaps[4] is null ? null : lights[4];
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
        for (int slot = 0; slot < frames.Length; slot++)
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
                lights[slot] = 0;
                continue;
            }
            var bitmap = bitmaps[slot];
            if (bitmap is null || bitmap.PixelWidth != image.Width || bitmap.PixelHeight != image.Height)
                bitmaps[slot] = bitmap = new WriteableBitmap(image.Width, image.Height, 96, 96, PixelFormats.Bgra32, null);
            bitmap.WritePixels(new Int32Rect(0, 0, image.Width, image.Height), image.Pixels, image.Width * 4, 0);
            lights[slot] = image.Luminance;
            System.Buffers.ArrayPool<byte>.Shared.Return(image.Pixels);
        }
    }

    private static void Draw(DrawingContext dc, Surface surface, BitmapSource? bitmap)
    {
        if (bitmap is null)
            return;
        var clip = new RectangleGeometry(surface.Bounds, surface.Radius, surface.Radius);
        clip.Freeze();
        dc.PushClip(clip);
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
    internal double? PickerLight => bitmaps[0] is null ? null : lights[0];
    internal double? PanelLight => bitmaps[1] is null ? null : lights[1];
    internal double? StatusLight => bitmaps[2] is null ? null : lights[2];
    internal double? BubbleLight => bitmaps[3] is null ? null : lights[3];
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
            if (desktop is not null && pixels is not null && frost is not null && soft is not null)
            {
                pickerGlass = Refract(picker);
                panelGlass = Refract(panel);
                statusGlass = Refract(status);
                bubbleGlass = Refract(bubble);
                coachGlass = Refract(coach);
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
            if (frostStale && Strength < .8 && pixels is not null)
            {
                frost = Blurred(FrostStep, Math.Max(1, (int)Math.Round(4 * scale)), 3, out frostWidth, out frostHeight);
                frostStale = false;
            }
            if (desktop is not null && pixels is not null && frost is not null && soft is not null)
            {
                pickerGlass = Refract(picker);
                panelGlass = Refract(panel);
                statusGlass = Refract(status);
                bubbleGlass = Refract(bubble);
                coachGlass = Refract(coach);
                Redraw();
            }
            else if (desktop is not null)
                Update(picker, panel, status);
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
        if (bounds.Width <= 0 || bounds.Height <= 0)
            return null;
        lock (captureSync)
        {
            try
            {
                if (captureBitmap is null || captureBitmap.Width != bounds.Width || captureBitmap.Height != bounds.Height)
                {
                    captureBitmap?.Dispose();
                    captureBitmap = null;
                    captureBitmap = new System.Drawing.Bitmap(bounds.Width, bounds.Height, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
                }
                using (var graphics = System.Drawing.Graphics.FromImage(captureBitmap))
                    graphics.CopyFromScreen(bounds.Location, System.Drawing.Point.Empty, bounds.Size);
                var data = captureBitmap.LockBits(new System.Drawing.Rectangle(System.Drawing.Point.Empty, bounds.Size),
                    System.Drawing.Imaging.ImageLockMode.ReadOnly, captureBitmap.PixelFormat);
                byte[]? buffer = null;
                try
                {
                    int rowBytes = bounds.Width * 4;
                    int totalBytes = rowBytes * bounds.Height;
                    buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(totalBytes);
                    if (data.Stride == rowBytes)
                        System.Runtime.InteropServices.Marshal.Copy(data.Scan0, buffer, 0, totalBytes);
                    else
                        for (int y = 0; y < bounds.Height; y++)
                            System.Runtime.InteropServices.Marshal.Copy(data.Scan0 + y * data.Stride, buffer, y * rowBytes, rowBytes);
                    long hash = 17;
                    for (int y = 0; y < bounds.Height; y += 6)
                        for (int x = y % 12; x < bounds.Width; x += 12)
                            hash = hash * 31 + (BitConverter.ToInt32(buffer, y * rowBytes + x * 4) & 0xFFFFFF);
                    var result = new RawCapture(buffer, bounds.Width, bounds.Height, hash);
                    buffer = null;
                    return result;
                }
                finally
                {
                    if (buffer is not null)
                        System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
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
        if (bounds.Width <= 0 || bounds.Height <= 0)
            return null;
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
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or ArgumentException)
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
            soft = null;
            pickerGlass = null;
            panelGlass = null;
            statusGlass = null;
            bubbleGlass = null;
            coachGlass = null;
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
            soft = null;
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
        foreach (var surface in new[] { picker, panel, status, bubble, coach })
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
                // Keep the blur halo, but only copy and filter rows that actually changed.
                int first = area.Height, last = -1;
                for (int y = 0; y < area.Height; y++)
                {
                    var src = capture.Pixels.AsSpan(y * capture.Width * 4, area.Width * 4);
                    var dst = pixels.AsSpan(((area.Y + y) * sceneWidth + area.X) * 4, area.Width * 4);
                    if (src.SequenceEqual(dst)) continue;
                    first = Math.Min(first, y);
                    last = y;
                    src.CopyTo(dst);
                }
                if (last < first) return false;
                area = new Int32Rect(area.X, area.Y + first, area.Width, last - first + 1);
            }
            finally
            {
                Release(capture);
            }
            if (Strength >= .8)
                frostStale = true;
            else
                BlurArea(frost, frostWidth, frostHeight, FrostStep, Math.Max(1, (int)Math.Round(4 * scale)), 3, area);
            BlurArea(soft, softWidth, softHeight, SoftStep, Math.Max(1, (int)Math.Round(1.5 * scale)), 2, area);
            Surface p, q, r, u, c;
            lock (surfaceSync)
                (p, q, r, u, c) = (picker, panel, status, bubble, coach);
            int step = fast ? DragStep(p, q, r) : 1;
            pickerGlass = Refract(p, fast, step);
            panelGlass = Refract(q, fast, step);
            statusGlass = Refract(r, fast, step);
            bubbleGlass = Refract(u, fast);
            coachGlass = Refract(c, fast);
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
        try
        {
            System.Threading.Tasks.Parallel.For(0, h, Workers, [MethodImpl(MethodImplOptions.AggressiveOptimization)] (y) =>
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
        }
        finally
        {
            pool.Return(a);
            pool.Return(t);
        }
    }

    internal void Update(Surface picker, Surface panel, Surface status = default)
    {
        if (desktop is null || ActualWidth <= 0 || ActualHeight <= 0)
            return;

        // Fast path: avoid contending on lock (sync) during background Patch/Follow when geometry is unchanged.
        double dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        double newScale = Math.Min(dpi, MaxSceneSide / Math.Max(ActualWidth, ActualHeight));
        int width = Math.Max(1, (int)Math.Ceiling(ActualWidth * newScale));
        int height = Math.Max(1, (int)Math.Ceiling(ActualHeight * newScale));
        lock (surfaceSync)
        {
            if (pixels is not null && width == sceneWidth && height == sceneHeight && newScale == scale
                && picker == this.picker && panel == this.panel && status == this.status)
                return;
        }

        lock (sync)
        {
            if (desktop is null || ActualWidth <= 0 || ActualHeight <= 0)
                return;

            bool rebuild = pixels is null || width != sceneWidth || height != sceneHeight || newScale != scale;
            if (rebuild)
            {
                sceneWidth = width;
                sceneHeight = height;
                scale = newScale;
                SampleDesktop();
            }

            if (rebuild || picker != this.picker)
                pickerGlass = Refract(picker);
            if (rebuild || panel != this.panel)
                panelGlass = Refract(panel);
            if (rebuild || status != this.status)
                statusGlass = Refract(status);
            if (rebuild)
            {
                bubbleGlass = Refract(bubble);
                coachGlass = Refract(coach);
            }
            if (!rebuild && picker == this.picker && panel == this.panel && status == this.status)
                return;

            lock (surfaceSync)
                (this.picker, this.panel, this.status) = (picker, panel, status);
            Redraw();
        }
    }

    private readonly object surfaceSync = new();

    // The updates bubble: glass like the palette, recomputed only when it moves, appears or goes away.
    internal void SetBubble(Surface surface) => SetAuxiliary(ref bubble, surface, 3);
    internal void SetCoach(Surface surface) => SetAuxiliary(ref coach, surface, 4);

    private void SetAuxiliary(ref Surface bubble, Surface surface, int slot)
    {
        lock (surfaceSync)
        {
            if (surface == bubble)
                return;
        }
        lock (sync)
        {
            if (surface == bubble)
                return;
            lock (surfaceSync)
                bubble = surface;
            if (desktop is null || pixels is null)
                return;
            Store(slot, Refract(surface));
            Redraw();
        }
    }

    // Move the lens and its cached desktop sample together in the same WPF frame.
    // Never queue a wait on the UI thread behind a capture or a large refraction.
    internal bool Move(Surface picker, Surface panel, Surface status, out bool needsFollow)
    {
        static bool SameSize(Surface a, Surface b) => a.IsVisible == b.IsVisible &&
            (!a.IsVisible || (Math.Abs(a.Bounds.Width - b.Bounds.Width) < .5 && Math.Abs(a.Bounds.Height - b.Bounds.Height) < .5));
        needsFollow = false;
        lock (surfaceSync)
        {
            if (pixels is null || !SameSize(picker, this.picker) || !SameSize(panel, this.panel) || !SameSize(status, this.status))
                return false;
            if (picker == this.picker && panel == this.panel && status == this.status)
                return true;
            (this.picker, this.panel, this.status) = (picker, panel, status);
        }
        if (System.Threading.Monitor.TryEnter(sync))
        {
            try
            {
                // Bound the work even at high DPI. Only the blurred background is
                // sampled at lower density, never the WPF controls or the released lens.
                int step = DragStep(picker, panel, status);
                pickerGlass = Refract(picker, true, step);
                panelGlass = Refract(panel, true, step);
                statusGlass = Refract(status, true, step);
                Present();
            }
            finally
            {
                System.Threading.Monitor.Exit(sync);
            }
            Refracted?.Invoke();
        }
        else
            needsFollow = true;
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
                        Surface p, q, r, u, c;
                        lock (surfaceSync)
                            (p, q, r, u, c) = (picker, panel, status, bubble, coach);
                        int step = light ? DragStep(p, q, r) : 1;
                        pickerGlass = Refract(p, light, step);
                        panelGlass = Refract(q, light, step);
                        statusGlass = Refract(r, light, step);
                        bubbleGlass = Refract(u, light);
                        coachGlass = Refract(c, light);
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

    // Small glass patches lose time to scheduling when split over too many workers.
    private static readonly System.Threading.Tasks.ParallelOptions Workers = new()
    {
        MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount - 2, 1, 6)
    };

    protected override void OnRender(DrawingContext dc)
    {
        Draw(dc, picker, bitmaps[0]);
        Draw(dc, panel, bitmaps[1]);
        Draw(dc, status, bitmaps[2]);
        Draw(dc, bubble, bitmaps[3]);
        Draw(dc, coach, bitmaps[4]);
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
    // At clarity 1 Look only reads soft. Rebuild frost once if the slider later drops.
    private bool frostStale;
    private float[]? frost;
    private float[]? soft;

    private void BuildFrost()
    {
        frostStale = false;
        frost = Blurred(FrostStep, Math.Max(1, (int)Math.Round(4 * scale)), 3, out frostWidth, out frostHeight);
        soft = Blurred(SoftStep, Math.Max(1, (int)Math.Round(1.5 * scale)), 2, out softWidth, out softHeight);
    }

    private float[] Blurred(int step, int radius, int passes, out int width, out int height)
    {
        int w = width = Math.Max(1, sceneWidth / step);
        height = Math.Max(1, sceneHeight / step);
        var a = new float[width * height * 3];
        System.Threading.Tasks.Parallel.For(0, height, Workers, [MethodImpl(MethodImplOptions.AggressiveOptimization)] (y) =>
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
        var pool = System.Buffers.ArrayPool<float>.Shared;
        var t = pool.Rent(a.Length);
        try
        {
            for (int pass = 0; pass < passes; pass++)
            {
                BoxBlur(a, t, width, height, radius, true);
                BoxBlur(t, a, width, height, radius, false);
            }
        }
        finally
        {
            pool.Return(t);
        }
        return a;
    }

    private static void BoxBlur(float[] source, float[] target, int width, int height, int radius, bool horizontal)
    {
        // Fused 3-channel running sum along each line: single memory pass instead of 3 separate passes.
        int lines = horizontal ? height : width, length = horizontal ? width : height;
        int stride = horizontal ? 3 : width * 3, last = length - 1;
        float norm = 1f / (2 * radius + 1);
        System.Threading.Tasks.Parallel.For(0, lines, Workers, [MethodImpl(MethodImplOptions.AggressiveOptimization)] (line) =>
        {
            int start = horizontal ? line * width * 3 : line * 3;
            float sumB = 0, sumG = 0, sumR = 0;
            for (int k = -radius; k <= radius; k++)
            {
                int index = start + Math.Clamp(k, 0, last) * stride;
                sumB += source[index];
                sumG += source[index + 1];
                sumR += source[index + 2];
            }
            for (int k = 0; k < length; k++)
            {
                int dst = start + k * stride;
                target[dst] = sumB * norm;
                target[dst + 1] = sumG * norm;
                target[dst + 2] = sumR * norm;
                int add = start + Math.Min(k + radius + 1, last) * stride;
                int remove = start + Math.Max(k - radius, 0) * stride;
                sumB += source[add] - source[remove];
                sumG += source[add + 1] - source[remove + 1];
                sumR += source[add + 2] - source[remove + 2];
            }
        });
    }

    // Bilinear interpolation of the three channels at a point of the blurred scene.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Bilinear3(float[] buffer, int width, int height, int step, float x, float y,
        out float blue, out float green, out float red)
    {
        x = Math.Clamp(x / step - .5f, 0f, width - 1);
        y = Math.Clamp(y / step - .5f, 0f, height - 1);
        int left = (int)x, top = (int)y;
        int right = Math.Min(left + 1, width - 1), bottom = Math.Min(top + 1, height - 1);
        float h = x - left, v = y - top;
        float invH = 1f - h, invV = 1f - v;
        float w00 = invH * invV, w10 = h * invV, w01 = invH * v, w11 = h * v;
        int i00 = (top * width + left) * 3, i10 = (top * width + right) * 3;
        int i01 = (bottom * width + left) * 3, i11 = (bottom * width + right) * 3;
        blue = buffer[i00] * w00 + buffer[i10] * w10 + buffer[i01] * w01 + buffer[i11] * w11;
        green = buffer[i00 + 1] * w00 + buffer[i10 + 1] * w10 + buffer[i01 + 1] * w01 + buffer[i11 + 1] * w11;
        red = buffer[i00 + 2] * w00 + buffer[i10 + 2] * w10 + buffer[i01 + 2] * w01 + buffer[i11 + 2] * w11;
    }

    // Glass color at a point of the scene: blend between frosted and clear (clarity 0 → frosted, 1 → clear).
    // Skip whichever level has zero weight (at clarity >= 1 — the entire dispersive bevel — only soft is sampled).
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Look(float x, float y, float clarity, out float blue, out float green, out float red)
    {
        if (clarity >= 1f)
        {
            Bilinear3(soft!, softWidth, softHeight, SoftStep, x, y, out blue, out green, out red);
            return;
        }
        if (clarity <= 0f)
        {
            Bilinear3(frost!, frostWidth, frostHeight, FrostStep, x, y, out blue, out green, out red);
            return;
        }
        Bilinear3(frost!, frostWidth, frostHeight, FrostStep, x, y, out float fb, out float fg, out float fr);
        Bilinear3(soft!, softWidth, softHeight, SoftStep, x, y, out float sb, out float sg, out float sr);
        blue = fb + (sb - fb) * clarity;
        green = fg + (sg - fg) * clarity;
        red = fr + (sr - fr) * clarity;
    }

    // Spectrum samples: t = -1 red … +1 violet, with their weight on R, G and B (normalized Gaussians,
    // a bit of red in violet too). With zero dispersion the sum gives back the original color.
    private const int SpectrumSamples = 9;
    private static readonly float[] SpectrumT = new float[SpectrumSamples];
    private static readonly float[] SpectrumWeight = BuildSpectrum();
    // Light version for dragging: red, green and violet only, each channel still adding up to 1.
    private static readonly float[] FastSpectrumT = { -1f, 0f, 1f };
    private static readonly float[] FastSpectrumWeight = BuildFastSpectrum();

    private static float[] BuildFastSpectrum()
    {
        int[] picks = { 0, SpectrumSamples / 2, SpectrumSamples - 1 };
        var weight = new float[picks.Length * 3];
        for (int c = 0; c < 3; c++)
        {
            double sum = 0;
            foreach (int k in picks)
                sum += SpectrumWeight[k * 3 + c];
            for (int j = 0; j < picks.Length; j++)
                weight[j * 3 + c] = (float)(SpectrumWeight[picks[j] * 3 + c] / sum);
        }
        return weight;
    }

    private static float[] BuildSpectrum()
    {
        var temp = new double[SpectrumSamples * 3]; // B, G, R like the pixels
        var sum = new double[3];
        for (int k = 0; k < SpectrumSamples; k++)
        {
            double t = -1 + 2.0 * k / (SpectrumSamples - 1);
            SpectrumT[k] = (float)t;
            static double Bell(double t, double center, double width) => Math.Exp(-Math.Pow((t - center) / width, 2));
            temp[k * 3 + 2] = Bell(t, -.7, .45) + .3 * Bell(t, 1, .25);
            temp[k * 3 + 1] = Bell(t, 0, .42);
            temp[k * 3] = Bell(t, .7, .45);
            for (int c = 0; c < 3; c++)
                sum[c] += temp[k * 3 + c];
        }
        var weight = new float[SpectrumSamples * 3];
        for (int k = 0; k < SpectrumSamples; k++)
            for (int c = 0; c < 3; c++)
                weight[k * 3 + c] = (float)(temp[k * 3 + c] / sum[c]);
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

    private readonly System.Collections.Generic.Dictionary<(int Width, int Height, double Radius, double Strength, double Scale), Shape> shapes = new();

    private Shape ShapeFor(int width, int height, double radius, double bevel, double clarity, double scale)
    {
        var key = (width, height, radius, Strength, scale);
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
        double rimWidth = 2.2 * scale;
        // A wide bevel reaches past the center of the rounded corner. Continue
        // the normals around an inset arc instead of snapping to the nearest side.
        double innerRadius = Math.Min(radius * .65, Math.Min(halfWidth, halfHeight) - bevel);
        double extension = Math.Max(0, bevel + innerRadius - radius);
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

                // Flat center needs no normal, bend or spectral sampling.
                if (edge >= bevel)
                {
                    shape.Clarity[i] = (float)clarity;
                    continue;
                }

                double d = Math.Max(0, edge) / bevel;
                double nx = Math.Max(0, dx + extension * d);
                double ny = Math.Max(0, dy + extension * d);
                double length = Math.Sqrt(nx * nx + ny * ny);
                double normalX = length > 0 ? Math.CopySign(nx / length, x) : 0;
                double normalY = length > 0 ? Math.CopySign(ny / length, y) : 0;

                double drop = 1 - Math.Sqrt(d * (2 - d));
                double incidence = normalX * lightX + normalY * lightY;
                double along = (x / halfWidth + y / halfHeight) * .5;
                double glint = incidence * incidence * incidence * incidence;
                double reflection = Math.Clamp(.14 + .48 * along * along + .58 * glint, 0, 1);
                double rim = Math.Max(0, 1 - Math.Max(0, edge) / rimWidth);
                // Keep the reflection close to the outline even with a wide, strongly dispersive lens.
                double distance = Math.Max(0, edge) / scale;
                double lip = Math.Max(0, 1 - Math.Abs(distance - 2.4) / 3.2);
                double trough = Math.Max(0, 1 - Math.Abs(distance - 6) / 5);
                double gloss = Math.Max(0, 1 - distance / 16);
                double light = rim * (.24 + reflection) + lip * lip * (.08 + .49 * reflection)
                    + gloss * gloss * reflection * .22 - trough * trough * (.24 - .12 * reflection);
                shape.NormalX[i] = (float)normalX;
                shape.NormalY[i] = (float)normalY;
                shape.Drop[i] = (float)drop;
                shape.Light[i] = (float)Math.Clamp(light * (.65 + .55 * Strength), -.22, 1);
                // inside the curve the view is sharper (less frost), blended smoothly with the center
                shape.Clarity[i] = (float)(clarity + (1 - clarity) * Math.Min(1, drop * 1.6));
            }
        });
        shapes[key] = shape;
        return shape;
    }

    // Glass modeled on Apple's: the surface is a slab whose edge is rounded like a convex lens.
    // Where the surface drops, light bends inward and the image
    // is compressed against the outline at the shoulder. The center is almost clear, slightly blurred.
    // On the outline a thin highlight on two opposite sides (light from the top left, bounce at the bottom right)
    // and an inner glow; dispersion separates wavelengths where the lens bends most.
    // fast: while dragging, 3 wavelengths instead of 9 (the rainbow edge can't be told apart in motion
    // and it's most of the work); the full spectrum comes back when the palette is released.
    private int DragStep(Surface p, Surface q, Surface r)
    {
        static double Pixels(Surface s) => s.IsVisible ? s.Bounds.Width * s.Bounds.Height : 0;
        double area = (Pixels(p) + Pixels(q) + Pixels(r)) * scale * scale;
        return Math.Max(1, (int)Math.Ceiling(Math.Sqrt(area / 160_000)));
    }

    private GlassImage? Refract(Surface surface, bool fast = false, int step = 1)
    {
        if (!surface.IsVisible || pixels is null || frost is null || soft is null)
            return null;

        var bounds = surface.Bounds;
        int left = (int)Math.Round(bounds.Left * scale);
        int top = (int)Math.Round(bounds.Top * scale);
        double density = scale / step;
        int width = Math.Max(1, (int)Math.Round(bounds.Width * density));
        int height = Math.Max(1, (int)Math.Round(bounds.Height * density));
        double halfWidth = width / 2.0, halfHeight = height / 2.0;
        double radius = Math.Min(surface.Radius * density, Math.Min(halfWidth, halfHeight));
        double bevel = Math.Min((18 + 22 * Strength) * density, Math.Min(halfWidth, halfHeight) * .45);
        float maxBend = (float)(bevel * step * (1.1 + 1.2 * Strength));
        double clarity = Math.Clamp(Strength * 1.25, 0, 1);
        float saturationBoost = (float)(1 + .25 * Strength);
        // A broad light source fixed in the scene. The reflection travels along the lip as the palette moves.
        float tilt = (float)Math.Clamp((bounds.X + bounds.Width * .5) * scale / sceneWidth - .5, -.5, .5);
        float prism = (float)Prism;
        float dispersion = (float)(.9 * Prism);
        float verticalTilt = (float)((bounds.Y + bounds.Height * .5) * scale / sceneHeight - .5);
        // Below half a pixel the blur already covers the full spread.
        float spectralThreshold = dispersion > 0 ? .5f / (dispersion * maxBend) : float.PositiveInfinity;
        System.Threading.Interlocked.Increment(ref Refractions);
        var shape = ShapeFor(width, height, radius, bevel, clarity, density);
        var glass = System.Buffers.ArrayPool<byte>.Shared.Rent(width * height * 4);
        var samples = fast ? FastSpectrumT : SpectrumT;
        var weight = fast ? FastSpectrumWeight : SpectrumWeight;
        double totalLight = 0;
        int totalCount = 0;
        var lightSync = new object();

        // Rows are independent: they're computed on all cores but two, so the glass follows the palette while dragging.
        System.Threading.Tasks.Parallel.For(0, height, Workers,
            () => (Sum: 0.0, Count: 0),
            [MethodImpl(MethodImplOptions.AggressiveOptimization)] (row, _, local) =>
            {
                float py = top + row * step + (step - 1) * .5f;
                bool sampleRow = (row & 3) == 0;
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
                    float normalX = shape.NormalX[i], normalY = shape.NormalY[i], drop = shape.Drop[i];
                    float localClarity = shape.Clarity[i], light = shape.Light[i];
                    float bend = -maxBend * drop;
                    float px = left + column * step + (step - 1) * .5f;
                    float blue = 0f, green = 0f, red = 0f;
                    float uniformity = 0;
                    if (drop > spectralThreshold)
                    {
                        float spread = maxBend * drop * dispersion * .5f;
                        float firstB = 0, firstG = 0, firstR = 0;
                        for (int k = 0; k < samples.Length; k++)
                        {
                            float b = bend - spread * samples[k];
                            Look(px + normalX * b, py + normalY * b, localClarity, out float kb, out float kg, out float kr);
                            // A flat field gives all wavelengths the same colour. Reuse
                            // the existing samples to fade out the extra glint on texture.
                            if (drop > .36f)
                            {
                                if (k == 0)
                                {
                                    firstB = kb; firstG = kg; firstR = kr;
                                    uniformity = 1;
                                }
                                else if (k == samples.Length / 2 || k == samples.Length - 1)
                                {
                                    float delta = Math.Max(Math.Abs(kb - firstB),
                                        Math.Max(Math.Abs(kg - firstG), Math.Abs(kr - firstR)));
                                    uniformity = Math.Min(uniformity, 1 - delta / 25f);
                                }
                            }
                            int wIndex = k * 3;
                            blue += weight[wIndex] * kb;
                            green += weight[wIndex + 1] * kg;
                            red += weight[wIndex + 2] * kr;
                        }
                    }
                    else
                        Look(px + normalX * bend, py + normalY * bend, localClarity, out blue, out green, out red);

                    // Signed reflection: a narrow bright lip and a dark inner trough.
                    if (light != 0)
                    {
                        if (light > 0)
                            light = Math.Min(1, light * (1 + tilt * normalX));
                        float gain = 1 - Math.Abs(light);
                        float highlight = 255 * Math.Max(light, 0);
                        blue = blue * gain + highlight;
                        green = green * gain + highlight;
                        red = red * gain + highlight;
                    }
                    if (uniformity > 0)
                    {
                        // Dispersion of the reflected light on the lip only. The two
                        // complementary glints move with the angle of the surface.
                        float along = normalY * (column / (float)width - .5f - tilt * .55f)
                            - normalX * (row / (float)height - .5f - verticalTilt * .55f);
                        float arc = Math.Min(1, along * along * 5);
                        float offset = drop - .60f + .07f * along;
                        float power = prism * uniformity * (.14f + .43f * arc) * Math.Min(1, (drop - .36f) * 16);
                        static float Band(float x) => Math.Max(0, 1 - x * x * 64);
                        float warm = power * Band(offset + .085f);
                        float cool = power * Band(offset - .065f);
                        red += (255 - red) * warm + (86 - red) * cool;
                        green += (192 - green) * warm + (202 - green) * cool;
                        blue += (72 - blue) * warm + (255 - blue) * cool;
                    }
                    float gray = (blue + green + red) * (1f / 3f);
                    int index = i * 4;
                    glass[index] = (byte)Math.Clamp(gray + (blue - gray) * saturationBoost, 0f, 255f);
                    glass[index + 1] = (byte)Math.Clamp(gray + (green - gray) * saturationBoost, 0f, 255f);
                    glass[index + 2] = (byte)Math.Clamp(gray + (red - gray) * saturationBoost, 0f, 255f);
                    if (drop == 0f && sampleRow && (column & 3) == 0)
                    {
                        // quadratic mean: bright areas weigh more, they're the ones that cover white text
                        double luma = (.0722 * glass[index] + .7152 * glass[index + 1] + .2126 * glass[index + 2]) * (1.0 / 255.0);
                        local.Sum += luma * luma;
                        local.Count++;
                    }
                    glass[index + 3] = alpha;
                }
                return local;
            },
            local =>
            {
                if (local.Count == 0)
                    return;
                lock (lightSync)
                {
                    totalLight += local.Sum;
                    totalCount += local.Count;
                }
            });

        double luminance = totalCount > 0 ? Math.Sqrt(totalLight / totalCount) : 0;
        return new GlassImage(glass, width, height, luminance);
    }
}
