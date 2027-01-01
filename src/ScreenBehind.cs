using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Threading;
using Forms = System.Windows.Forms;
using Rectangle = System.Drawing.Rectangle;

namespace Winky;

// Reads the screen without one of our windows, through the engine of Windows' Magnifier. Taking the window out of
// captures for a moment (SetWindowDisplayAffinity) gives the same picture, but whoever watches a shared screen
// (Discord, Teams, OBS) sees Winky blink at every refresh of the glass.
internal static class ScreenBehind
{
    // Copies what it needs from the pixels: BGRA rows, the first one at scan0. Runs on the capture thread.
    internal delegate T Reader<T>(IntPtr scan0, int stride);

    // Resizing a magnifier window after its first capture crashes the process, and making one takes ~0.2 s:
    // one for the palette's surroundings and one as big as the monitor, never resized.
    private const int PatchSide = 768;

    private static readonly object starting = new();
    private static Dispatcher? thread;
    private static volatile bool unavailable;
    private static readonly Timer idleRelease = new(_ => Release());

    // Only used by the capture thread.
    private static readonly ScalingCallback received = Receive; // kept here: Windows holds on to it
    private static Lens? patch, large;
    private static Rectangle monitor;
    private static Action<IntPtr, Header>? reading;
    private static int failures; // in a row: one is normal (lock screen, a Windows prompt), many mean it doesn't work here
    private static bool initialized;

    private sealed record Lens(IntPtr Host, IntPtr Window, int Width, int Height)
    {
        internal IntPtr Excluded;
    }

    // False: not available here, use the display affinity. With more than one monitor the Magnifier engine isn't
    // reliable (Chromium avoids it too).
    internal static bool TryRead<T>(IntPtr window, Rectangle bounds, Reader<T> read, out T? result)
    {
        result = default;
        if (unavailable || bounds.Width <= 0 || bounds.Height <= 0 || Forms.SystemInformation.MonitorCount != 1)
            return false;
        idleRelease.Change(Timeout.Infinite, Timeout.Infinite);
        try
        {
            T? value = default;
            bool done = CaptureThread().Invoke(() => Capture(window, bounds, (scan0, stride) => value = read(scan0, stride)));
            result = value;
            return done;
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException or OperationCanceledException)
        {
            unavailable = true;
            return false;
        }
    }

    private static Dispatcher CaptureThread()
    {
        lock (starting)
        {
            if (thread is not null)
                return thread;
            using var ready = new ManualResetEventSlim();
            var worker = new Thread(() =>
            {
                thread = Dispatcher.CurrentDispatcher;
                ready.Set();
                Dispatcher.Run();
            }) { IsBackground = true, Name = "Winky glass capture" };
            worker.SetApartmentState(ApartmentState.STA);
            worker.Start();
            ready.Wait();
            return thread!;
        }
    }

    private static bool Capture(IntPtr window, Rectangle bounds, Action<IntPtr, int> read)
    {
        var screen = Forms.Screen.PrimaryScreen?.Bounds ?? Rectangle.Empty;
        if (unavailable || !screen.Contains(bounds))
            return false;
        if (screen != monitor)
        {
            Discard(ref patch);
            Discard(ref large);
            monitor = screen;
        }
        // High-DPI 4K monitors need a larger patch lens so palette refreshes never fall back to a larger lens.
        int patchSide = Math.Max(screen.Width, screen.Height) >= 2560 ? 1152 : PatchSide;
        bool small = bounds.Width <= patchSide && bounds.Height <= patchSide;
        Lens? lens;
        if (small)
            lens = patch ??= Create(Math.Min(patchSide, screen.Width), Math.Min(patchSide, screen.Height));
        else
        {
            // Size the larger lens to the actual window/capture bounds (e.g. 900x720 for Settings instead of
            // 1920x1080 or 3840x2400) so we never allocate a full-screen Magnifier unless truly needed.
            int needW = Math.Min(bounds.Width, screen.Width), needH = Math.Min(bounds.Height, screen.Height);
            if (large is null || large.Width < needW || large.Height < needH)
            {
                int w = large is null ? needW : Math.Max(large.Width, needW);
                int h = large is null ? needH : Math.Max(large.Height, needH);
                Discard(ref large);
                large = Create(w, h);
            }
            lens = large;
        }
        if (lens is null || lens.Excluded != window && !MagSetWindowFilterList(lens.Window, 0, 1, new[] { window }))
            return Failed();
        lens.Excluded = window;

        int left = Math.Min(bounds.Left, screen.Right - lens.Width), top = Math.Min(bounds.Top, screen.Bottom - lens.Height);
        bool copied = false;
        reading = (pixels, header) =>
        {
            if (header.Format != Bgra || header.Width != lens.Width || header.Height != lens.Height)
                return;
            read(pixels + (nint)header.Offset + (bounds.Top - top) * (nint)header.Stride + (bounds.Left - left) * 4, (int)header.Stride);
            copied = true;
        };
        try
        {
            var source = new Area { Left = left, Top = top, Right = left + lens.Width, Bottom = top + lens.Height };
            if (!MagSetWindowSource(lens.Window, source) || !copied)
                return Failed();
        }
        finally
        {
            reading = null;
        }
        failures = 0;
        return true;
    }

    private static bool Failed()
    {
        unavailable = ++failures >= 10;
        return false;
    }

    private static bool Receive(IntPtr window, IntPtr source, Header header, IntPtr target, Header targetHeader, Area whole, Area clipped, IntPtr dirty)
    {
        try
        {
            reading?.Invoke(source, header);
        }
        catch (Exception exception) when (exception is OutOfMemoryException or ArgumentException)
        {
            // An exception can't cross Windows' code: this capture counts as failed.
        }
        return true;
    }

    // Schedules release after a short delay so rapid open/close cycles reuse the lens without Magnifier churn,
    // while hiding to the tray releases its DWM/VRAM surfaces once idle.
    internal static void ReleaseSoon(int delayMs = 1000) => idleRelease.Change(delayMs, Timeout.Infinite);

    // Releases the hidden Magnifier windows (and their DWM/VRAM surfaces) immediately while no glass window is open.
    internal static void Release()
    {
        idleRelease.Change(Timeout.Infinite, Timeout.Infinite);
        Dispatcher? dispatcher;
        lock (starting)
            dispatcher = thread;
        if (dispatcher is null)
            return;
        try
        {
            dispatcher.BeginInvoke(() =>
            {
                Discard(ref patch);
                Discard(ref large);
                monitor = Rectangle.Empty;
            });
        }
        catch (Exception) { }
    }

    private static Lens? Create(int width, int height)
    {
        if (!initialized)
        {
            if (!MagInitialize())
                return null;
            initialized = true;
        }
        // Never shown: layered, no taskbar button, no focus.
        var host = CreateWindowExW(0x80000 | 0x80 | 0x08000000, "Static", null, 0x80000000, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (host == IntPtr.Zero)
            return null;
        var window = CreateWindowExW(0, "Magnifier", null, 0x40000000 | 0x10000000, 0, 0, width, height, host, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (window != IntPtr.Zero && MagSetImageScalingCallback(window, received))
            return new Lens(host, window, width, height);
        DestroyWindow(host);
        return null;
    }

    private static void Discard(ref Lens? lens)
    {
        if (lens is not null)
            DestroyWindow(lens.Host);
        lens = null;
    }

    private static readonly Guid Bgra = new("f5c7ad2d-6a8d-43dd-a7a8-a29935261ae9");

    [StructLayout(LayoutKind.Sequential)]
    private struct Area { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Header { public uint Width, Height; public Guid Format; public uint Stride, Offset; public nuint Size; }

    private delegate bool ScalingCallback(IntPtr window, IntPtr source, Header header, IntPtr target, Header targetHeader, Area whole, Area clipped, IntPtr dirty);

    [DllImport("magnification.dll")] private static extern bool MagInitialize();
    [DllImport("magnification.dll")] private static extern bool MagSetWindowSource(IntPtr window, Area source);
    [DllImport("magnification.dll")] private static extern bool MagSetWindowFilterList(IntPtr window, uint mode, int count, IntPtr[] windows);
    [DllImport("magnification.dll")] private static extern bool MagSetImageScalingCallback(IntPtr window, ScalingCallback callback);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowExW(uint extended, string kind, string? title, uint style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr data);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr window);
}
