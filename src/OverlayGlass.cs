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
        // Buttons on this surface. Same array while nothing changes: comparing surfaces compares the reference.
        internal Inset[]? Buttons { get; init; }
    }

    // A smaller piece of glass set into a surface: a button. Bounds and Clip are relative to the surface.
    internal readonly record struct Inset(Rect Bounds, double Radius, Rect Clip, float Strength);

    // Marks the controls drawn as glass buttons (set by the styles in Overlay.xaml).
    public static readonly DependencyProperty IsButtonProperty = DependencyProperty.RegisterAttached(
        "IsButton", typeof(bool), typeof(OverlayGlass), new PropertyMetadata(false, (element, e) =>
        {
            // Dimmed glass on disabled buttons: enabling one doesn't touch the layout, so ask for new glass here.
            if (!(bool)e.NewValue || element is not FrameworkElement control)
                return;
            control.IsEnabledChanged += (_, _) => (Window.GetWindow(control) as Overlay)?.RequestGlass();
            control.Loaded += (_, _) => Track(control);
            control.Unloaded += (_, _) => LiveButtons!.Remove(control);
            if (control.IsLoaded)
                Track(control);
        }));

    // The glass buttons on screen, so finding them doesn't mean walking the whole window on every layout.
    internal static readonly System.Collections.Generic.HashSet<FrameworkElement> LiveButtons = new();

    private static void Track(FrameworkElement control)
    {
        if (GetIsButton(control) && LiveButtons.Add(control))
            (Window.GetWindow(control) as Overlay)?.RequestGlass();
    }

    public static bool GetIsButton(DependencyObject element) => (bool)element.GetValue(IsButtonProperty);
    public static void SetIsButton(DependencyObject element, bool value) => element.SetValue(IsButtonProperty, value);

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

    private void Draw(DrawingContext dc, Surface surface, BitmapSource? bitmap)
    {
        if (bitmap is null)
            return;
        // The outline is already antialiased in the bitmap, with the continuous corners of Shape.
        // On whole pixels, where it was sampled: clear glass would show half a pixel of drift as blur.
        var area = surface.Bounds;
        if (scale > 0)
            area = new Rect(Math.Round(area.X * scale) / scale, Math.Round(area.Y * scale) / scale,
                Math.Max(1, Math.Round(area.Width * scale)) / scale, Math.Max(1, Math.Round(area.Height * scale)) / scale);
        dc.DrawImage(bitmap, area);
    }

    // Colour laid over the refracted backdrop, given how bright that backdrop is (0-1). It's mixed in here,
    // under the highlights: painted by the control above the glass it would grey them out.
    // Called off the UI thread. Null leaves the glass untinted (the Settings window tints its own canvas).
    internal Func<double, Color>? Tint { get; set; }

    // How far the tint runs from lighter at the top left to deeper at the bottom right (0-1, 0 = one flat color).
    internal double Gradient { get; set; }

    // Soft shadow around each surface, never under it, so the glass itself stays clean.
    // 0 = none, .5 = normal, 1 = deep.
    internal double Shadow { get; set; }

    // Same scene, new Tint.
    internal void Retint()
    {
        lock (sync)
        {
            if (pixels is null || frost is null || soft is null)
                return;
            pickerGlass = Refract(picker);
            panelGlass = Refract(panel);
            statusGlass = Refract(status);
            bubbleGlass = Refract(bubble);
            coachGlass = Refract(coach);
            Redraw();
        }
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

    // Up to here the glass is frosted (Apple's Regular); from here to 1 it clears up into a plain lens (Apple's Clear).
    internal const double Frosted = .6;
    private double Body => Math.Min(1, Strength / Frosted);
    private double Clearing => Math.Clamp((Strength - Frosted) / (1 - Frosted), 0, 1);

    // Light on the outline (0-1, .5 = as measured on Apple's). Set it before a new scene or Retint.
    internal double Edge { get; set; } = .5;

    internal void SetStrength(double strength)
    {
        lock (sync)
        {
            strength = Math.Clamp(strength, 0, 1);
            if (strength == Strength)
                return;
            Strength = strength;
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

    // Capture while the palette is open, without Winky's window: the glass follows windows that open or move
    // underneath. ScreenBehind does it without anyone noticing; where it can't, the window leaves every capture for
    // a moment (Windows 10 2004+), and it blinks for whoever watches a shared screen. Without either nothing is
    // captured, otherwise the glass would photograph itself. The "fingerprint" value skips useless updates.
    internal static BitmapSource? CaptureBehind(IntPtr window, System.Drawing.Rectangle bounds, out long fingerprint)
    {
        if (TrySnapshotBehind(window, bounds, out var behind))
        {
            fingerprint = behind.Fingerprint;
            return behind.Snapshot;
        }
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
        var (found, behind) = await System.Threading.Tasks.Task.Run(() => (TrySnapshotBehind(window, bounds, out var result), result));
        if (found)
            return behind;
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

    private static bool TrySnapshotBehind(IntPtr window, System.Drawing.Rectangle bounds, out (BitmapSource? Snapshot, long Fingerprint) result) =>
        ScreenBehind.TryRead(window, bounds, (scan0, stride) => ((BitmapSource?)ReadSnapshot(scan0, stride, bounds.Width, bounds.Height, out long fingerprint), fingerprint), out result);

    internal static void IncludeInCapture(IntPtr window) => SetWindowDisplayAffinity(window, 0);

    // A capture of part of the screen as raw BGRA rows in a pooled buffer (stride = width × 4), for patches:
    // no bitmap objects per capture, and the GDI bitmap it's copied through is reused while the size stays.
    internal sealed record RawCapture(byte[] Pixels, int Width, int Height, long Fingerprint);

    internal static async System.Threading.Tasks.Task<RawCapture?> CaptureBehindRawAsync(
        IntPtr window, System.Drawing.Rectangle bounds, Func<bool>? stayExcluded = null)
    {
        var (found, behind) = await System.Threading.Tasks.Task.Run(() =>
            (ScreenBehind.TryRead(window, bounds, (scan0, stride) => ReadRaw(scan0, stride, bounds.Width, bounds.Height), out var result), result));
        if (found)
            return behind;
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

    // Winky measures every monitor with the scale of the main one, but screen pixels are always the real ones: on a
    // monitor with another scale the same numbers would copy a different spot. There, the real area is copied and resized.
    private static void CopyScreen(System.Drawing.Graphics graphics, System.Drawing.Rectangle bounds)
    {
        var real = RealArea(bounds);
        if (real == bounds)
        {
            graphics.CopyFromScreen(bounds.Location, System.Drawing.Point.Empty, bounds.Size);
            return;
        }
        IntPtr previous = SetThreadDpiAwarenessContext(PerMonitorV2);
        IntPtr screen = GetDC(IntPtr.Zero), target = graphics.GetHdc();
        try
        {
            SetStretchBltMode(target, 4); // HALFTONE: averages the pixels when shrinking
            SetBrushOrgEx(target, 0, 0, IntPtr.Zero);
            if (!StretchBlt(target, 0, 0, bounds.Width, bounds.Height, screen, real.X, real.Y, real.Width, real.Height, 0x00CC0020 | 0x40000000))
                throw new System.ComponentModel.Win32Exception();
        }
        finally
        {
            graphics.ReleaseHdc(target);
            _ = ReleaseDC(IntPtr.Zero, screen);
            SetThreadDpiAwarenessContext(previous);
        }
    }

    // The same area in real screen pixels; unchanged on monitors with the scale of the main one.
    private static System.Drawing.Rectangle RealArea(System.Drawing.Rectangle bounds)
    {
        try
        {
            var area = new ScreenArea { Left = bounds.Left, Top = bounds.Top, Right = bounds.Right, Bottom = bounds.Bottom };
            IntPtr monitor = MonitorFromRect(ref area, 2);
            var seen = MonitorArea(monitor);
            IntPtr previous = SetThreadDpiAwarenessContext(PerMonitorV2);
            if (previous == IntPtr.Zero)
                return bounds;
            System.Drawing.Rectangle real;
            try { real = MonitorArea(monitor); }
            finally { SetThreadDpiAwarenessContext(previous); }
            if (seen == real || seen.Width <= 0 || seen.Height <= 0 || real.Width <= 0 || real.Height <= 0)
                return bounds;
            double x = (double)real.Width / seen.Width, y = (double)real.Height / seen.Height;
            return System.Drawing.Rectangle.FromLTRB(
                real.X + (int)Math.Round((bounds.Left - seen.X) * x), real.Y + (int)Math.Round((bounds.Top - seen.Y) * y),
                real.X + (int)Math.Round((bounds.Right - seen.X) * x), real.Y + (int)Math.Round((bounds.Bottom - seen.Y) * y));
        }
        catch (EntryPointNotFoundException) { return bounds; } // Windows older than 10 1703
    }

    private static System.Drawing.Rectangle MonitorArea(IntPtr monitor)
    {
        var info = new MonitorInfo { Size = System.Runtime.InteropServices.Marshal.SizeOf<MonitorInfo>() };
        return GetMonitorInfoW(monitor, ref info)
            ? System.Drawing.Rectangle.FromLTRB(info.Monitor.Left, info.Monitor.Top, info.Monitor.Right, info.Monitor.Bottom)
            : System.Drawing.Rectangle.Empty;
    }

    private static readonly IntPtr PerMonitorV2 = new(-4);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct ScreenArea { public int Left, Top, Right, Bottom; }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public ScreenArea Monitor, Work; public uint Flags; }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr MonitorFromRect(ref ScreenArea area, uint flags);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetMonitorInfoW(IntPtr monitor, ref MonitorInfo info);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr window);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr window, IntPtr context);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")]
    private static extern int SetStretchBltMode(IntPtr context, int mode);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")]
    private static extern bool SetBrushOrgEx(IntPtr context, int x, int y, IntPtr previous);
    [System.Runtime.InteropServices.DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool StretchBlt(IntPtr target, int x, int y, int width, int height,
        IntPtr source, int fromX, int fromY, int fromWidth, int fromHeight, uint operation);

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
                    CopyScreen(graphics, bounds);
                var data = captureBitmap.LockBits(new System.Drawing.Rectangle(System.Drawing.Point.Empty, bounds.Size),
                    System.Drawing.Imaging.ImageLockMode.ReadOnly, captureBitmap.PixelFormat);
                try
                {
                    return ReadRaw(data.Scan0, data.Stride, bounds.Width, bounds.Height);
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

    private static RawCapture ReadRaw(IntPtr scan0, int stride, int width, int height)
    {
        int rowBytes = width * 4;
        byte[]? buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(rowBytes * height);
        try
        {
            if (stride == rowBytes)
                System.Runtime.InteropServices.Marshal.Copy(scan0, buffer, 0, rowBytes * height);
            else
                for (int y = 0; y < height; y++)
                    System.Runtime.InteropServices.Marshal.Copy(scan0 + y * stride, buffer, y * rowBytes, rowBytes);
            long hash = 17;
            for (int y = 0; y < height; y += 6)
                for (int x = y % 12; x < width; x += 12)
                    hash = hash * 31 + (BitConverter.ToInt32(buffer, y * rowBytes + x * 4) & 0xFFFFFF);
            var result = new RawCapture(buffer, width, height, hash);
            buffer = null;
            return result;
        }
        finally
        {
            if (buffer is not null)
                System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static BitmapSource ReadSnapshot(IntPtr scan0, int stride, int width, int height, out long fingerprint)
    {
        long hash = 17;
        for (int y = 0; y < height; y += 6)
            for (int x = y % 12; x < width; x += 12)
                hash = hash * 31 + (System.Runtime.InteropServices.Marshal.ReadInt32(scan0, y * stride + x * 4) & 0xFFFFFF);
        fingerprint = hash;
        // The last row ends at its last pixel: when the rows are part of a wider picture, the rest isn't ours.
        var snapshot = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null, scan0, stride * (height - 1) + width * 4, stride);
        snapshot.Freeze();
        return snapshot;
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
                CopyScreen(graphics, bounds);

            var data = bitmap.LockBits(new System.Drawing.Rectangle(System.Drawing.Point.Empty, bounds.Size),
                System.Drawing.Imaging.ImageLockMode.ReadOnly, bitmap.PixelFormat);
            try
            {
                return ReadSnapshot(data.Scan0, data.Stride, bounds.Width, bounds.Height, out fingerprint);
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
                // A whole-screen refresh still being applied is older than this: give it the newer pixels.
                if (sweep is { } pending)
                    for (int y = area.Y; y < area.Y + area.Height; y++)
                        pixels.AsSpan((y * sceneWidth + area.X) * 4, area.Width * 4).CopyTo(pending.Pixels.AsSpan((y * sceneWidth + area.X) * 4));
            }
            finally
            {
                Release(capture);
            }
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

    private RawCapture? sweep;

    // A fresh capture of the whole screen, applied piece by piece from the palette outwards, so wherever it is
    // moved next the glass already has what's there now. Each piece holds the lock for a moment only:
    // the glass keeps following the pointer meanwhile. Pieces that didn't change cost a comparison.
    internal async System.Threading.Tasks.Task SweepAsync(RawCapture shot)
    {
        bool changed = await System.Threading.Tasks.Task.Run(() =>
        {
            const int side = 256;
            byte[]? scene;
            int width, height;
            var tiles = new System.Collections.Generic.List<Int32Rect>();
            Rect near;
            lock (sync)
            {
                (scene, width, height, near) = (pixels, sceneWidth, sceneHeight, picker.Bounds);
                if (scene is null || shot.Width != width || shot.Height != height)
                {
                    Release(shot);
                    return false;
                }
                sweep = shot;
            }
            for (int y = 0; y < height; y += side)
                for (int x = 0; x < width; x += side)
                    tiles.Add(new Int32Rect(x, y, Math.Min(side, width - x), Math.Min(side, height - y)));
            double centerX = near.IsEmpty ? 0 : (near.X + near.Width / 2) * scale, centerY = near.IsEmpty ? 0 : (near.Y + near.Height / 2) * scale;
            double Distance(Int32Rect t) => Math.Pow(t.X + t.Width / 2 - centerX, 2) + Math.Pow(t.Y + t.Height / 2 - centerY, 2);
            tiles.Sort((a, b) => Distance(a).CompareTo(Distance(b)));
            bool any = false;
            try
            {
                foreach (var tile in tiles)
                {
                    lock (sync)
                    {
                        if (pixels != scene || frost is null || soft is null)
                            return false; // closed, or a newer scene took over
                        int first = -1, last = -1;
                        for (int y = tile.Y; y < tile.Y + tile.Height; y++)
                        {
                            int at = (y * width + tile.X) * 4;
                            var src = shot.Pixels.AsSpan(at, tile.Width * 4);
                            var dst = scene.AsSpan(at, tile.Width * 4);
                            if (src.SequenceEqual(dst))
                                continue;
                            if (first < 0)
                                first = y;
                            last = y;
                            src.CopyTo(dst);
                        }
                        if (first < 0)
                            continue;
                        var part = new Int32Rect(tile.X, first, tile.Width, last - first + 1);
                        BlurArea(frost, frostWidth, frostHeight, FrostStep, Math.Max(1, (int)Math.Round(4 * scale)), 3, part);
                        BlurArea(soft, softWidth, softHeight, SoftStep, Math.Max(1, (int)Math.Round(1.5 * scale)), 2, part);
                        any = true;
                    }
                    System.Threading.Thread.Yield();
                }
                return any;
            }
            finally
            {
                lock (sync)
                    sweep = null;
                Release(shot);
            }
        });
        if (changed)
            Follow();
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
        if (Shadow > 0)
        {
            var surfaces = new[] { picker, panel, status, bubble, coach };
            for (int slot = 0; slot < surfaces.Length; slot++)
                if (surfaces[slot].IsVisible && bitmaps[slot] is not null)
                {
                    dc.PushOpacity(Shadow * (1 - .45 * lights[slot])); // lighter over bright pages
                    DrawShadow(dc, surfaces[slot]);
                    dc.Pop();
                }
        }
        Draw(dc, picker, bitmaps[0]);
        Draw(dc, panel, bitmaps[1]);
        Draw(dc, status, bitmaps[2]);
        Draw(dc, bubble, bitmaps[3]);
        Draw(dc, coach, bitmaps[4]);
    }

    private const int ShadowReach = 26, ShadowDrop = 6;
    private readonly System.Collections.Generic.Dictionary<(int, int, double), BitmapSource> shadows = new();

    private void DrawShadow(DrawingContext dc, Surface surface)
    {
        int width = (int)Math.Round(surface.Bounds.Width), height = (int)Math.Round(surface.Bounds.Height);
        if (width < 1 || height < 1)
            return;
        var key = (width, height, surface.Radius);
        if (!shadows.TryGetValue(key, out var image))
        {
            if (shadows.Count > 12)
                shadows.Clear();
            int fullWidth = width + 2 * ShadowReach, fullHeight = height + 2 * ShadowReach;
            var alpha = new byte[fullWidth * fullHeight * 4];
            double radius = Math.Min(surface.Radius, Math.Min(width, height) / 2.0);
            double Outside(double x, double y, double grow)
            {
                double dx = Math.Abs(x - fullWidth / 2.0) - width / 2.0 + radius, dy = Math.Abs(y - fullHeight / 2.0) - height / 2.0 + radius;
                double cx = Math.Max(0, dx), cy = Math.Max(0, dy);
                return Math.Sqrt(cx * cx + cy * cy) + Math.Min(Math.Max(dx, dy), 0) - radius - grow;
            }
            for (int y = 0; y < fullHeight; y++)
                for (int x = 0; x < fullWidth; x++)
                {
                    // One pixel under the outline, so no bright gap shows through its antialiasing.
                    if (Outside(x + .5, y + .5, 0) < -1)
                        continue;
                    double fade = Math.Clamp(1 - Outside(x + .5, y + .5 - ShadowDrop, 0) / (ShadowReach - ShadowDrop), 0, 1);
                    alpha[(y * fullWidth + x) * 4 + 3] = (byte)Math.Round(255 * .52 * fade * fade * Math.Min(1, fade * 1.4));
                }
            image = BitmapSource.Create(fullWidth, fullHeight, 96, 96, PixelFormats.Pbgra32, null, alpha, fullWidth * 4);
            image.Freeze();
            shadows[key] = image;
        }
        var area = surface.Bounds;
        area.Inflate(ShadowReach, ShadowReach);
        dc.DrawImage(image, area);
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

    // The untouched scene, for clear glass. On whole pixels it gives back exactly what is behind.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Sharp(float x, float y, out float blue, out float green, out float red)
    {
        x = Math.Clamp(x, 0f, sceneWidth - 1);
        y = Math.Clamp(y, 0f, sceneHeight - 1);
        int left = (int)x, top = (int)y;
        float h = x - left, v = y - top;
        var scene = pixels!;
        int i00 = (top * sceneWidth + left) * 4;
        if (h == 0 && v == 0)
        {
            blue = scene[i00]; green = scene[i00 + 1]; red = scene[i00 + 2];
            return;
        }
        int right = left + 1 < sceneWidth ? 4 : 0, below = top + 1 < sceneHeight ? sceneWidth * 4 : 0;
        int i10 = i00 + right, i01 = i00 + below, i11 = i01 + right;
        float w00 = (1 - h) * (1 - v), w10 = h * (1 - v), w01 = (1 - h) * v, w11 = h * v;
        blue = scene[i00] * w00 + scene[i10] * w10 + scene[i01] * w01 + scene[i11] * w11;
        green = scene[i00 + 1] * w00 + scene[i10 + 1] * w10 + scene[i01 + 1] * w01 + scene[i11 + 1] * w11;
        red = scene[i00 + 2] * w00 + scene[i10 + 2] * w10 + scene[i01 + 2] * w01 + scene[i11 + 2] * w11;
    }

    // Above 1 the light blur gives way to the sharp scene, which is all that shows at 2.
    // Glass color at a point of the scene: blend between frosted and clear (clarity 0 → frosted, 1 → clear).
    // Skip whichever level has zero weight (at clarity >= 1 — the entire dispersive bevel — only soft is sampled).
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Look(float x, float y, float clarity, out float blue, out float green, out float red)
    {
        if (clarity >= 2f)
        {
            Sharp(x, y, out blue, out green, out red);
            return;
        }
        if (clarity > 1f)
        {
            Bilinear3(soft!, softWidth, softHeight, SoftStep, x, y, out float lb, out float lg, out float lr);
            Sharp(x, y, out float pb, out float pg, out float pr);
            float mix = clarity - 1f;
            blue = lb + (pb - lb) * mix;
            green = lg + (pg - lg) * mix;
            red = lr + (pr - lr) * mix;
            return;
        }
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
    // is or what's behind it: lens profile, normals, light and the antialiased edge. Computed
    // once per size, so moving the palette (every frame while dragging) only samples the scene.
    private sealed class Shape
    {
        internal required float[] NormalX, NormalY, Drop, Light;
        internal required byte[] Alpha;
    }

    private readonly System.Collections.Generic.Dictionary<(int Width, int Height, double Radius, double Strength, double Edge, double Scale), Shape> shapes = new();

    private Shape ShapeFor(int width, int height, double radius, double bevel, double scale)
    {
        var key = (width, height, radius, Strength, Edge, scale);
        if (shapes.TryGetValue(key, out var cached))
            return cached;
        if (shapes.Count > 60)
            shapes.Clear();
        ShapeBuilds++;
        int count = width * height;
        var shape = new Shape
        {
            NormalX = new float[count], NormalY = new float[count], Drop = new float[count],
            Light = new float[count], Alpha = new byte[count]
        };
        double halfWidth = width / 2.0, halfHeight = height / 2.0;
        // Continuous corners: a 2.5 superellipse over a slightly larger radius touches the same point on the
        // diagonal as the circle, but eases into the straight sides.
        double power = radius < Math.Min(halfWidth, halfHeight) * .8 ? 2.5 : 2;
        if (power > 2)
            radius *= 1.2;
        double rimWidth = Math.Max(1, scale);
        // A wide bevel reaches past the center of the rounded corner. Continue
        // the normals around an inset arc instead of snapping to the nearest side.
        double innerRadius = Math.Min(radius * .65, Math.Min(halfWidth, halfHeight) - bevel);
        double extension = Math.Max(0, bevel + innerRadius - radius);
        const double lightX = -.7071, lightY = -.7071;
        System.Threading.Tasks.Parallel.For(0, height, Workers, row =>
        {
            double y = row + .5 - halfHeight;
            double dy = Math.Abs(y) - halfHeight + radius;
            for (int column = 0; column < width; column++)
            {
                double x = column + .5 - halfWidth;
                double dx = Math.Abs(x) - halfWidth + radius;
                double cornerX = Math.Max(0, dx), cornerY = Math.Max(0, dy);
                double cornerLength = Math.Sqrt(cornerX * cornerX + cornerY * cornerY), slope = 1;
                if (power > 2 && cornerX > 0 && cornerY > 0)
                {
                    double norm = Math.Pow(Math.Pow(cornerX, power) + Math.Pow(cornerY, power), 1 / power);
                    double gx = Math.Pow(cornerX / norm, power - 1), gy = Math.Pow(cornerY / norm, power - 1);
                    slope = Math.Sqrt(gx * gx + gy * gy); // back to true distance near the outline
                    cornerLength = norm;
                }
                double edge = (radius - cornerLength) / slope - Math.Min(Math.Max(dx, dy), 0);
                int i = row * width + column;
                // non-premultiplied Bgra32, antialiased edge; zero = outside, skipped when sampling
                shape.Alpha[i] = (byte)(255 * Math.Clamp(edge + .5, 0, 1));
                if (shape.Alpha[i] == 0)
                    continue;

                // Flat center needs no normal, bend or spectral sampling.
                if (edge >= bevel)
                    continue;

                double d = Math.Max(0, edge) / bevel;
                double nx = Math.Max(0, dx + extension * d);
                double ny = Math.Max(0, dy + extension * d);
                double length = Math.Sqrt(nx * nx + ny * ny);
                double normalX = length > 0 ? Math.CopySign(nx / length, x) : 0;
                double normalY = length > 0 ? Math.CopySign(ny / length, y) : 0;

                double drop = 1 - Math.Sqrt(d * (2 - d));
                drop += ((1 - d) * (1 - d) - drop) * Unfolded;
                double incidence = normalX * lightX + normalY * lightY;
                // Measured on Apple's own Control Center: a thread of light one point wide on every side,
                // stronger where the outline faces the light or its opposite, and a faint glow inside it.
                double facing = incidence * incidence;
                double rim = Math.Clamp(rimWidth - edge + .5, 0, 1);
                double glow = Math.Max(0, 1 - Math.Max(0, edge) / (8 * scale));
                double light = rim * (.13 + .17 * facing) + glow * glow * (.05 + .07 * facing);
                shape.NormalX[i] = (float)normalX;
                shape.NormalY[i] = (float)normalY;
                shape.Drop[i] = (float)drop;
                shape.Light[i] = (float)(light * (.7 + .3 * Body) * 2 * Edge);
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
        return Math.Max(1, (int)Math.Ceiling(Math.Sqrt(area / 320_000)));
    }

    // A strong lens folds the image back on itself near the outline. Frosted glass hides it; clear glass would show
    // mirrored letters and doubled lines, so there the bend is gentle enough that no point behind is ever seen twice.
    private double Unfolded => Math.Min(1, Clearing * 2.5);

    // Lens band and bend, in pixels, grow with the surface up to a limit, like Apple's.
    private (double Bevel, double Bend) Lens(double width, double height, double density)
    {
        double shortSide = Math.Min(width, height);
        double bevel = Math.Min(shortSide * .25, 20 * density) * (.6 + .4 * Body);
        double bend = Math.Min(shortSide * .5, 60 * density) * (.4 + .6 * Body);
        return (bevel, bend + (.45 * bevel - bend) * Unfolded);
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
        var (bevel, bendPixels) = Lens(width, height, density);
        float maxBend = (float)(bendPixels * step);
        // Frosted glass is never clearer than half: the rest is the wide blur. At 100% it is clear, whatever is behind.
        double clarity = .1 + .4 * Body + 1.5 * Clearing;
        float saturationBoost = (float)(1.3 - .3 * Clearing);
        // A broad light source fixed in the scene. The reflection travels along the lip as the palette moves.
        float tilt = (float)Math.Clamp((bounds.X + bounds.Width * .5) * scale / sceneWidth - .5, -.5, .5);
        float dispersion = .14f;
        // Below half a pixel the blur already covers the full spread.
        float spectralThreshold = dispersion > 0 ? .5f / (dispersion * maxBend) : float.PositiveInfinity;
        System.Threading.Interlocked.Increment(ref Refractions);
        var shape = ShapeFor(width, height, radius, bevel, density);
        var glass = System.Buffers.ArrayPool<byte>.Shared.Rent(width * height * 4);
        var samples = fast ? FastSpectrumT : SpectrumT;
        var weight = fast ? FastSpectrumWeight : SpectrumWeight;
        // Brightness of the backdrop before tinting, from a sparse grid: tinting it first would feed back into the tint.
        // Quadratic mean: bright areas weigh more, they're the ones that cover white text.
        double totalLight = 0;
        int totalCount = 0;
        for (float y = top + 4; y < top + height * step; y += 8)
            for (float x = left + 4; x < left + width * step; x += 8)
            {
                Look(x, y, (float)clarity, out float b, out float g, out float r);
                double luma = (.0722 * b + .7152 * g + .2126 * r) / 255;
                totalLight += luma * luma;
                totalCount++;
            }
        double luminance = totalCount > 0 ? Math.Sqrt(totalLight / totalCount) : 0;
        var tint = Tint?.Invoke(luminance) ?? default;
        float cover = tint.A / 255f, clear = 1 - cover;
        var (tintTop, tintBottom) = WheelTheme.GlassShades(tint, Gradient);
        // Straight lines across the surface: a start, a step per row and a step per column.
        float topB = tintTop.B * cover, topG = tintTop.G * cover, topR = tintTop.R * cover;
        float alongRow = .7f / height, alongColumn = .3f / width;
        float runB = (tintBottom.B - tintTop.B) * cover, runG = (tintBottom.G - tintTop.G) * cover, runR = (tintBottom.R - tintTop.R) * cover;
        // Rows are independent: they're computed on all cores but two, so the glass follows the palette while dragging.
        System.Threading.Tasks.Parallel.For(0, height, Workers,
            [MethodImpl(MethodImplOptions.AggressiveOptimization)] (row) =>
            {
                float py = top + row * step + (step - 1) * .5f;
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
                    float localClarity = (float)clarity, light = shape.Light[i];
                    float bend = -maxBend * drop;
                    float px = left + column * step + (step - 1) * .5f;
                    float blue = 0f, green = 0f, red = 0f;
                    if (drop > spectralThreshold)
                    {
                        float spread = maxBend * drop * dispersion * .5f;
                        for (int k = 0; k < samples.Length; k++)
                        {
                            float b = bend - spread * samples[k];
                            Look(px + normalX * b, py + normalY * b, localClarity, out float kb, out float kg, out float kr);
                            int wIndex = k * 3;
                            blue += weight[wIndex] * kb;
                            green += weight[wIndex + 1] * kg;
                            red += weight[wIndex + 2] * kr;
                        }
                    }
                    else
                        Look(px + normalX * bend, py + normalY * bend, localClarity, out blue, out green, out red);

                    float at = row * alongRow + column * alongColumn;
                    float tintB = topB + runB * at, tintG = topG + runG * at, tintR = topR + runR * at;
                    float gray = (blue + green + red) * (1f / 3f);
                    blue = (gray + (blue - gray) * saturationBoost) * clear + tintB;
                    green = (gray + (green - gray) * saturationBoost) * clear + tintG;
                    red = (gray + (red - gray) * saturationBoost) * clear + tintR;
                    // Light adds to what's behind instead of whitening it, so the edge keeps the backdrop's hue.
                    float highlight = light * 255 * (1 + .4f * tilt * normalX);
                    int index = i * 4;
                    glass[index] = (byte)Math.Clamp(blue + highlight, 0f, 255f);
                    glass[index + 1] = (byte)Math.Clamp(green + highlight, 0f, 255f);
                    glass[index + 2] = (byte)Math.Clamp(red + highlight, 0f, 255f);
                    glass[index + 3] = alpha;
                }
            });
        if (surface.Buttons is { } buttons)
            foreach (var button in buttons)
                RefractButton(button);
        return new GlassImage(glass, width, height, luminance);

        // Glass on glass: the button bends the same scene with its own lens and carries its own edge light.
        void RefractButton(Inset button)
        {
            int x0 = (int)Math.Round(button.Bounds.X * density), y0 = (int)Math.Round(button.Bounds.Y * density);
            int w = (int)Math.Round(button.Bounds.Width * density), h = (int)Math.Round(button.Bounds.Height * density);
            if (w < 4 || h < 4)
                return;
            var (buttonBevel, buttonBend) = Lens(w, h, density);
            float look = (float)clarity, reach = (float)(buttonBend * step);
            var form = ShapeFor(w, h, Math.Min(button.Radius * density, Math.Min(w, h) / 2.0), buttonBevel, density);
            int fromX = Math.Max(0, Math.Max(x0, (int)Math.Ceiling(button.Clip.Left * density))), toX = Math.Min(width, Math.Min(x0 + w, (int)(button.Clip.Right * density)));
            int fromY = Math.Max(0, Math.Max(y0, (int)Math.Ceiling(button.Clip.Top * density))), toY = Math.Min(height, Math.Min(y0 + h, (int)(button.Clip.Bottom * density)));
            if (toX <= fromX || toY <= fromY)
                return;
            System.Threading.Tasks.Parallel.For(fromY, toY, Workers, [MethodImpl(MethodImplOptions.AggressiveOptimization)] (row) =>
            {
                float py = top + row * step + (step - 1) * .5f;
                for (int column = fromX; column < toX; column++)
                {
                    int i = (row - y0) * w + column - x0;
                    float mix = form.Alpha[i] / 255f;
                    if (mix == 0)
                        continue;
                    float bend = -reach * form.Drop[i];
                    Look(left + column * step + (step - 1) * .5f + form.NormalX[i] * bend, py + form.NormalY[i] * bend, look,
                        out float blue, out float green, out float red);
                    float gray = (blue + green + red) * (1f / 3f), highlight = form.Light[i] * 255 * button.Strength;
                    float at = row * alongRow + column * alongColumn;
                    float tintB = topB + runB * at, tintG = topG + runG * at, tintR = topR + runR * at;
                    int index = (row * width + column) * 4;
                    glass[index] = Over(glass[index], (gray + (blue - gray) * saturationBoost) * clear + tintB + highlight, mix);
                    glass[index + 1] = Over(glass[index + 1], (gray + (green - gray) * saturationBoost) * clear + tintG + highlight, mix);
                    glass[index + 2] = Over(glass[index + 2], (gray + (red - gray) * saturationBoost) * clear + tintR + highlight, mix);
                }
            });
        }

        static byte Over(byte under, float value, float mix) => (byte)Math.Clamp(under + (value - under) * mix, 0f, 255f);
    }
}
