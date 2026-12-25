using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Winky;

// Only called under AiSession.Gate. Calibration is lazy and has its own cache:
// neither a cutout DLL update nor a cutout failure invalidates the upscaler's choice.
internal static class D3D12Cutout
{
    private const string Dll = "WinkyCutout.dll";
    private const string ModelHash = "C5BDE8D7E5C55213B6A09A2764A956239FF41140FC763C6D5E22CB2B319EC609";
    private const int Pixels = 1024 * 1024;
    private const long MiB = 1024 * 1024;
    private const long MinAvailable = 900 * MiB;
    private const long DirectMlHeadroom = 5632 * MiB;
    // DirectML alone takes several seconds just to open, so ours stays ahead on a first photo even at this pace.
    private const int MaxFirstMs = 6000;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Cancel();

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int CutoutCreate(byte[] model, int length, Cancel stop, out nint engine);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int CutoutRun(nint engine, float[] input, [Out] float[] logits, Cancel stop);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void CutoutDestroy(nint engine);

    private sealed record Decision(string Key, bool Enabled, double NativeMs);
    internal static string CacheFile { get; set; } = AppPaths.LocalFile("cutout-backend.json");
    private static Decision? choice;
    private static nint handle;
    private static string? loadedKey;
    internal static bool IsOpen => Volatile.Read(ref handle) != 0;

    internal static void ReleaseCurrent()
    {
        loadedKey = null;
        nint previous = Interlocked.Exchange(ref handle, 0);
        if (previous != 0)
            CutoutDestroy(previous);
    }

    private static Decision? Read(string key)
    {
        if (choice?.Key == key)
            return choice;
        try
        {
            if (File.Exists(CacheFile))
            {
                var saved = JsonSerializer.Deserialize<Decision>(File.ReadAllText(CacheFile));
                if (saved?.Key == key)
                    return choice = saved;
            }
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException) { }
        return null;
    }

    // remember: false keeps the outcome for this session only. A busy graphics card or a driver hiccup on one photo must
    // not turn the engine off for good.
    private static void Save(Decision value, bool remember = true)
    {
        choice = value;
        if (!remember)
            return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CacheFile)!);
            string temp = CacheFile + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(value));
            File.Move(temp, CacheFile, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static string Key(GpuIdentity gpu)
    {
        using var file = File.OpenRead(Path.Combine(AppContext.BaseDirectory, Dll));
        var version = System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version;
        return $"cutout-v2|{version}|{gpu.Adapter}|{gpu.Driver}|{ModelHash}|{Convert.ToHexString(SHA256.HashData(file))}";
    }

    private static float[] TestImage()
    {
        // Same deterministic RGB disc as Native/WinkyCutout/reference.py.
        var image = new float[3 * Pixels];
        Parallel.For(0, 1024, y =>
        {
            int dy = y - 512, dy2 = dy * dy, row = y * 1024;
            for (int x = 0; x < 1024; x++)
            {
                int i = row + x;
                int dx = x - 512;
                bool inside = dx * dx + dy2 < 316 * 316;
                int noise = (x * 13 + y * 17) % 31 - 15;
                int r = inside ? 164 + x / 16 : 40 + y / 16;
                int g = inside ? 42 + y / 16 : 108 + x / 16;
                int b = inside ? 26 + y / 16 : 208 - y / 16;
                image[i] = ((r + noise) / 255f - .485f) / .229f;
                image[i + Pixels] = ((g + noise) / 255f - .456f) / .224f;
                image[i + 2 * Pixels] = ((b + noise) / 255f - .406f) / .225f;
            }
        });
        return image;
    }

    private static bool Matches(ReadOnlySpan<float> logits)
    {
        if (logits.Length != Pixels || BackgroundRemover.IsBroken(logits))
            return false;
        using var stream = typeof(D3D12Cutout).Assembly.GetManifestResourceStream("Winky.CutoutProbe");
        if (stream?.Length != 1536 * sizeof(uint))
            return false;
        using var reader = new BinaryReader(stream);
        for (int i = 0; i < 1536; i++)
        {
            uint sample = reader.ReadUInt32();
            float level = 255f / (1 + MathF.Exp(-logits[(int)(sample >> 8)]));
            if (!float.IsFinite(level) || Math.Abs((int)MathF.Round(level) - (int)(sample & 255)) > 1)
                return false;
        }
        return true;
    }

    private static void Check(int status, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (status != 0)
            throw new InvalidOperationException($"Cutout compute failed (0x{status:X8}).");
    }

    private static byte[] ReadAndVerifyModel(string modelPath)
    {
        // The plan indexes protobuf payloads by offset. Verify the exact bytes passed to native code.
        if (new FileInfo(modelPath).Length != 92_039_064)
            throw new InvalidDataException("Unexpected cutout model size.");
        byte[] model = File.ReadAllBytes(modelPath);
        if (Convert.ToHexString(SHA256.HashData(model)) != ModelHash)
            throw new InvalidDataException("Unexpected cutout model hash.");
        return model;
    }

    private static void Open(string modelPath, string key, Cancel stop, CancellationToken token, Task<byte[]>? preloaded = null)
    {
        if (IsOpen && loadedKey == key)
            return;
        AiSession.ReleaseCurrent();
        token.ThrowIfCancellationRequested();
        byte[] model = preloaded is not null ? preloaded.GetAwaiter().GetResult() : ReadAndVerifyModel(modelPath);
        token.ThrowIfCancellationRequested();
        var openTimer = Stopwatch.StartNew();
        Check(CutoutCreate(model, model.Length, stop, out handle), token);
        AiLog.Write($"opened {Path.GetFileName(modelPath)} on D3D12 in {openTimer.ElapsedMilliseconds} ms");
        loadedKey = key;
    }

    internal static float[]? TryPredict(string file, float[] input, CancellationToken token, out bool cpuOnly)
    {
        cpuOnly = false;
        if (!OperatingSystem.IsWindows() || !AiSession.Cutout.UseGpu)
            return null;
        string? key = null;
        try
        {
            token.ThrowIfCancellationRequested();
            string path = AiSession.ModelPath(file);
            // Overlap disk read + SHA-256 of the 92 MB model with the first-call DXGI/PDH memory query.
            Task<byte[]>? preloaded = !IsOpen && choice is not { Enabled: false } && File.Exists(path)
                ? Task.Run(() => ReadAndVerifyModel(path), token)
                : null;
            _ = preloaded?.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            var memory = UpscaleBackend.SafeReadMemory();
            if (memory is not { } before)
                return null;
            long available = before.AvailableBytes(AiSession.HasOpenGpuSession);
            // Do not fall back to a multi-GiB DirectML allocation under pressure. Integrated graphics have no separate
            // memory to overflow from: there DirectML stays the fallback, as before this engine.
            cpuOnly = !before.IsUma && available < DirectMlHeadroom;
            if (available < (before.IsUma ? 1280 * MiB : MinAvailable))
            {
                ReleaseCurrent();
                return null; // Postpone calibration. This is not a permanent failure.
            }
            if ((!before.IsUma && before.SystemDedicatedUsageBytes < 0) ||
                UpscaleBackend.ReadGpuIdentity?.Invoke() is not { } gpu || gpu.Driver == "unknown")
                return null;
            key = Key(gpu);
            var prior = Read(key);
            if (prior is { Enabled: false })
                return null;

            Cancel stop = () => token.IsCancellationRequested ? 1 : 0;
            Task<float[]>? testImageTask = prior is null ? Task.Run(TestImage, token) : null;
            Open(path, key, stop, token, preloaded);
            var logits = new float[Pixels];
            if (prior is null)
            {
                var image = testImageTask!.GetAwaiter().GetResult();
                var timer = Stopwatch.StartNew();
                Check(CutoutRun(handle, image, logits, stop), token);
                double ms = timer.Elapsed.TotalMilliseconds;
                bool valid = Matches(logits);
                var after = UpscaleBackend.SafeReadMemory();
                if (after is null || (!before.IsUma && after.Value.NonLocalUsageBytes - before.NonLocalUsageBytes > 96 * MiB))
                {
                    ReleaseCurrent();
                    cpuOnly = !before.IsUma;
                    return null;
                }
                // This is the only calibration run. The reference is computed offline.
                // Never load DirectML to time it on someone's first photo.
                token.ThrowIfCancellationRequested();
                bool use = valid && ms <= MaxFirstMs;
                AiLog.Write($"first check of cutout on D3D12: {(use ? "ok" : "not usable")} in {ms:F0} ms (pixels={(valid ? "ok" : "mismatch")})");
                Save(new(key, use, ms), remember: use || !valid || before.IsUma);
                if (!use)
                {
                    ReleaseCurrent();
                    return null;
                }
            }

            Check(CutoutRun(handle, input, logits, stop), token);
            if (BackgroundRemover.IsBroken(logits) || Array.Exists(logits, value => !float.IsFinite(value)))
                throw new InvalidDataException("Incomplete cutout result.");
            return logits;
        }
        catch (OperationCanceledException)
        {
            ReleaseCurrent();
            throw;
        }
        catch (Exception e)
        {
            Debug.WriteLine(e);
            AiLog.Write($"cutout on D3D12 stopped: {e.GetType().Name} {e.HResult:X8} {(e is InvalidOperationException ? e.Message : "")}");
            ReleaseCurrent();
            if (key != null)
                Save(new(key, false, 0), remember: false);
            return null;
        }
    }
}
