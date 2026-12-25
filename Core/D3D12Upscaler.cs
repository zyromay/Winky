using System;
using System.IO;
using System.Runtime.InteropServices;

namespace Winky;

// Native D3D12 Compute (Shader Model 6.2, native 16-bit half2/half4) engine for WinkyNet upscaling models.
// Reads weights directly from the existing 32-bit WinkyUpscaler-*.onnx files (no duplicated weights on disk)
// and gates itself at runtime on D3D12 Native16BitShaderOpsSupported (vendor-neutral: NVIDIA, AMD, Intel).
internal static class D3D12Upscaler
{
    internal const string DllName = "WinkyD3D12.dll";

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int WinkyD3D12_IsSupported();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private static extern nint WinkyD3D12_Create(string onnxPath, int tileSize, int margin, int strips, byte[] errBuf, int errBufLen);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int WinkyD3D12_Run(nint handle, float[] lrNchw, int scale, byte[] outNchw);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int WinkyD3D12_EstimateVramMiB(nint handle);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int WinkyD3D12_DebugRemoveDevice(nint handle);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void WinkyD3D12_Destroy(nint handle);

    private sealed class ActiveEngine
    {
        public required nint Handle { get; init; }
        public required string File { get; init; }
        public required int Tile { get; init; }
        public required int Margin { get; init; }
        public required int Strips { get; init; }
    }

    private static readonly object stateLock = new();
    private static bool? supported;
    private static volatile ActiveEngine? current;

    internal static bool IsOpen => current is not null;

    internal static bool IsLoaded(string file, int? tile = null) =>
        current is { } active && string.Equals(active.File, file, StringComparison.OrdinalIgnoreCase) && (tile is null || active.Tile == tile);

    // Test-only hook: calls ID3D12Device5::RemoveDevice() on our own private D3D12 device instance.
    internal static int DebugRemoveCurrentDevice()
    {
        var active = current;
        return active is null ? -1 : WinkyD3D12_DebugRemoveDevice(active.Handle);
    }

    internal static string DllPath => Path.Combine(AppContext.BaseDirectory, DllName);

    internal static bool IsSupported()
    {
        if (!OperatingSystem.IsWindows())
            return false;
        lock (stateLock)
        {
            if (supported is { } cached)
                return cached;
            try
            {
                supported = File.Exists(DllPath) && WinkyD3D12_IsSupported() != 0;
            }
            catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or SEHException)
            {
                supported = false;
            }
            return supported.Value;
        }
    }

    // Call inside AiSession.Gate. Releases any open ONNX session before allocating D3D12 VRAM.
    internal static bool TryPrepare(string file, int tile, int margin, int strips, out string error)
    {
        error = "";
        if (!IsSupported())
        {
            error = "D3D12 native 16-bit compute is not supported on this GPU.";
            return false;
        }
        if (current is { } active && string.Equals(active.File, file, StringComparison.OrdinalIgnoreCase)
            && active.Tile == tile && active.Margin == margin && active.Strips == strips)
        {
            return true;
        }
        string path = AiSession.ModelPath(file);
        if (!File.Exists(path))
        {
            error = "Model file missing.";
            return false;
        }
        // Only one GPU model resident at a time on 6 GB cards.
        AiSession.ReleaseCurrent();
        ReleaseCurrent();
        var timer = System.Diagnostics.Stopwatch.StartNew();
        nint handle = CreateHandle(path, tile, margin, strips, out error);
        AiLog.Write($"opened {file} on D3D12 ({tile} px) in {timer.ElapsedMilliseconds} ms{(handle == 0 ? ": " + error : "")}");
        if (handle == 0)
            return false;
        current = new ActiveEngine { Handle = handle, File = file, Tile = tile, Margin = margin, Strips = strips };
        return true;
    }

    internal static bool TryRun(float[] lrNchw, int scale, byte[] outNchw)
    {
        var active = current;
        if (active is null)
            return false;
        try
        {
            int rc = WinkyD3D12_Run(active.Handle, lrNchw, scale, outNchw);
            if (rc == 0)
                return true;
        }
        catch (Exception error) when (error is DllNotFoundException or SEHException)
        {
            System.Diagnostics.Debug.WriteLine($"WinkyD3D12_Run failed: {error.Message}");
        }
        ReleaseCurrent();
        return false;
    }

    internal static void ReleaseCurrent()
    {
        ActiveEngine? previous;
        lock (stateLock)
        {
            previous = current;
            current = null;
        }
        if (previous is not null)
        {
            try { WinkyD3D12_Destroy(previous.Handle); }
            catch (Exception) { }
        }
    }

    // Standalone handle for the startup probe so it never alters the active session slot.
    internal sealed class ProbeHandle : IDisposable
    {
        private nint handle;
        public int EstimatedVramMiB { get; }

        internal ProbeHandle(nint handle)
        {
            this.handle = handle;
            EstimatedVramMiB = handle != 0 ? WinkyD3D12_EstimateVramMiB(handle) : 0;
        }

        public bool Run(float[] lrNchw, int scale, byte[] outNchw) =>
            handle != 0 && WinkyD3D12_Run(handle, lrNchw, scale, outNchw) == 0;

        public void Dispose()
        {
            nint h = handle;
            handle = 0;
            if (h != 0)
            {
                try { WinkyD3D12_Destroy(h); }
                catch (Exception) { }
            }
        }
    }

    internal static ProbeHandle? OpenProbe(string file, int tile, int margin, int strips, out string error)
    {
        error = "";
        if (!IsSupported())
        {
            error = "Unsupported";
            return null;
        }
        string path = AiSession.ModelPath(file);
        if (!File.Exists(path))
        {
            error = "Missing model";
            return null;
        }
        nint handle = CreateHandle(path, tile, margin, strips, out error);
        return handle == 0 ? null : new ProbeHandle(handle);
    }

    private static nint CreateHandle(string onnxPath, int tile, int margin, int strips, out string error)
    {
        error = "";
        var buf = new byte[256];
        try
        {
            nint h = WinkyD3D12_Create(onnxPath, tile, margin, strips, buf, buf.Length);
            if (h == 0)
            {
                int nul = Array.IndexOf(buf, (byte)0);
                error = System.Text.Encoding.UTF8.GetString(buf, 0, nul >= 0 ? nul : buf.Length);
            }
            return h;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or SEHException)
        {
            error = ex.Message;
            return 0;
        }
    }
}
