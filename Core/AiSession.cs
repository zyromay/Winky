using System;
using System.Collections.Concurrent;
using System.IO;
using System.Runtime;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace Winky;

// ONNX models shared by Upscaling and Remove background: GPU (DirectML), with automatic fallback to the CPU.
// One model open at a time (video memory, 6 GB on a 1660 Ti, isn't enough to keep them all),
// closed after 45 idle seconds, so the app in the tray doesn't hold on to memory.
internal sealed class AiSession
{
    // Independent device choices and fallback state, one shared model slot under Gate.
    // Upscaling disables DirectML whole-graph fusion: on 6 GB cards with ~2 GB used by Windows/apps,
    // a fused fixed-shape graph allocates one multi-GB temp buffer that spills to PCIe (~13x slower).
    public static readonly AiSession Upscaling = new(disableGraphFusion: true);
    public static readonly AiSession Cutout = new(disableGraphFusion: false);

    private readonly bool disableGraphFusion;
    private AiSession(bool disableGraphFusion) => this.disableGraphFusion = disableGraphFusion;

    private sealed record ActiveSession(InferenceSession Session, string File, string CpuFile, bool Gpu);

    public static readonly SemaphoreSlim Gate = new(1, 1);
    // User work always goes before the background speed check: it interrupts the check, which starts again only once
    // nothing prepared for the user (open model, ready mask) is left.
    private static int waiting;
    private static volatile bool inUse;
    private static volatile CancellationTokenSource? idleWork;

    // True when no user work is running, waiting or prepared.
    internal static bool Idle => Volatile.Read(ref waiting) == 0 && !inUse;

    // Every piece of user work enters the Gate from here, and leaves with Done + Gate.Release.
    internal static async Task EnterAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref waiting);
        try
        {
            idleWork?.Cancel();
            var timer = System.Diagnostics.Stopwatch.StartNew();
            await Gate.WaitAsync(cancellationToken);
            inUse = true;
            if (timer.ElapsedMilliseconds >= 300)
                AiLog.Write($"waited {timer.ElapsedMilliseconds} ms for the previous work");
        }
        finally
        {
            Interlocked.Decrement(ref waiting);
        }
    }

    // Token for work that must give way to the user. Only one such work exists at a time.
    internal static CancellationToken BeginIdleWork(CancellationToken cancellationToken)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        idleWork = source;
        return source.Token;
    }
    private static readonly TimeSpan IdleRelease = TimeSpan.FromSeconds(45);
    // Remove background takes ~5 GB on the GPU: on a 6 GB card over 3 GB of it land in ordinary memory and slow down the
    // whole PC, so its model closes right after the work. What it found (Released) is still kept for the usual time.
    private static readonly TimeSpan HeavyRelease = TimeSpan.FromSeconds(8);
    private static volatile bool closeModelOnly;
    private static readonly Timer IdleTimer = new(_ => ReleaseIfIdle());
    private static volatile ActiveSession? current;
    private volatile bool preferCpu;
    private volatile bool gpuUnavailable;
    private static Action<SessionOptions>? configureGpu;

    // Settings choice: the GPU is still subject to the automatic CPU fallback.
    public bool PreferCpu
    {
        get => preferCpu;
        set
        {
            if (preferCpu != value)
                gpuUnavailable = false;
            preferCpu = value;
        }
    }

    // How to turn on the GPU, set by the app (DirectML). If missing, work happens on the CPU.
    public static Action<SessionOptions>? ConfigureGpu
    {
        get => configureGpu;
        set
        {
            configureGpu = value;
            Upscaling.gpuUnavailable = Cutout.gpuUnavailable = false;
        }
    }

    public bool UseGpu => !preferCpu && configureGpu is not null && !gpuUnavailable;
    // Tells whoever holds model-related data (Remove background's ready mask) that memory should be freed.
    public static event Action? Released;
    public static bool OnGpu => current?.Gpu == true || D3D12Upscaler.IsOpen || D3D12Cutout.IsOpen;
    internal static bool HasOpenGpuSession => OnGpu;

    // Used by time estimates and warmup: opening a model takes a few extra seconds.
    public bool IsLoaded(string file, string? cpuFile = null)
    {
        bool gpu = UseGpu;
        string wanted = gpu ? ResolveGpuFile(file, cpuFile ?? file) : (cpuFile ?? file);
        return current is { } active && active.File == wanted && active.Gpu == gpu;
    }

    // Call inside Gate when free VRAM is too low for GPU right now: runs on CPU without permanently disabling GPU.
    public void PrepareCpuOnly(string cpuFile)
    {
        IdleTimer.Change(Timeout.Infinite, Timeout.Infinite);
        if (current is { } active && active.File == cpuFile && !active.Gpu)
            return;
        if (!File.Exists(ModelPath(cpuFile)))
            throw new ConversionException("The AI model is missing from the Models folder.");
        Open(cpuFile, cpuFile, false, disableGraphFusion);
    }

    public static string ModelPath(string file) => Path.Combine(AppContext.BaseDirectory, "Models", file);

    // A shared-weight _fp16.onnx file reads raw FP16 tensors by byte offset inside its host 32-bit .onnx file
    // and records the host's SHA-256 in ONNX metadata (winky.weights_sha256). Verify the pair BEFORE loading it.
    private static readonly ConcurrentDictionary<string, (long Len32, long Ticks32, long Len16, long Ticks16, bool Ok)> pairCache = new();
    private static readonly byte[] ShaMarker = Encoding.ASCII.GetBytes("winky.weights_sha256");

    internal static bool ModelPairMatches(string file16, string file32)
    {
        if (string.Equals(file16, file32, StringComparison.OrdinalIgnoreCase))
            return File.Exists(ModelPath(file32));
        string path16 = ModelPath(file16);
        string path32 = ModelPath(file32);
        if (!File.Exists(path16) || !File.Exists(path32))
            return false;
        try
        {
            var i32 = new FileInfo(path32);
            var i16 = new FileInfo(path16);
            string cacheKey = $"{path16}|{path32}";
            if (pairCache.TryGetValue(cacheKey, out var cached)
                && cached.Len32 == i32.Length && cached.Ticks32 == i32.LastWriteTimeUtc.Ticks
                && cached.Len16 == i16.Length && cached.Ticks16 == i16.LastWriteTimeUtc.Ticks)
            {
                return cached.Ok;
            }
            string? expected = ReadExpectedHostSha256(path16);
            // If file16 is standalone (no shared-weights metadata), accept it directly; otherwise verify host SHA-256.
            bool ok = expected is null || string.Equals(expected, ComputeSha256Hex(path32), StringComparison.OrdinalIgnoreCase);
            pairCache[cacheKey] = (i32.Length, i32.LastWriteTimeUtc.Ticks, i16.Length, i16.LastWriteTimeUtc.Ticks, ok);
            return ok;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static string? ReadExpectedHostSha256(string path16)
    {
        // Shared _fp16 graphs are tiny (~50-140 KB); scan protobuf metadata StringStringEntryProto for winky.weights_sha256.
        if (new FileInfo(path16).Length > 2 * 1024 * 1024)
            return null;
        byte[] data = File.ReadAllBytes(path16);
        int pos = data.AsSpan().IndexOf(ShaMarker);
        if (pos < 0)
            return null;
        // In protobuf StringStringEntryProto: field 1 (key) = "winky.weights_sha256", field 2 (tag 0x12, len 0x40 = 64) = 64 hex chars.
        int start = pos + ShaMarker.Length;
        for (int i = start; i + 66 <= data.Length && i < start + 16; i++)
        {
            if (data[i] == 0x12 && data[i + 1] == 64)
            {
                string hex = Encoding.ASCII.GetString(data, i + 2, 64);
                if (IsHex(hex))
                    return hex;
            }
        }
        return ""; // Marker present but corrupted: force mismatch -> 32-bit fallback.
    }

    private static bool IsHex(string s)
    {
        foreach (char c in s)
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F')))
                return false;
        return s.Length == 64;
    }

    private static string ComputeSha256Hex(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static string ResolveGpuFile(string file, string fallback) =>
        file != fallback && !ModelPairMatches(file, fallback) ? fallback : file;

    // Call inside Gate. On the CPU (and on GPU->CPU fallback), cpuFile is always used instead of a 16-bit GPU variant.
    public void Prepare(string file, string? cpuFile = null)
    {
        IdleTimer.Change(Timeout.Infinite, Timeout.Infinite);
        string fallback = cpuFile ?? file;
        bool gpu = UseGpu;
        string wanted = gpu ? ResolveGpuFile(file, fallback) : fallback;
        if (current is { } active && active.File == wanted && active.Gpu == gpu)
            return;
        if (!File.Exists(ModelPath(wanted)))
            throw new ConversionException("The AI model is missing from the Models folder.");
        if (!gpu)
        {
            Open(fallback, fallback, false, disableGraphFusion);
            return;
        }
        try
        {
            Open(wanted, fallback, true, disableGraphFusion);
        }
        catch (Exception error) when (error is OnnxRuntimeException or DllNotFoundException or EntryPointNotFoundException or InvalidOperationException)
        {
            gpuUnavailable = true;
            if (!File.Exists(ModelPath(fallback)))
                throw new ConversionException("The AI model is missing from the Models folder.");
            Open(fallback, fallback, false, disableGraphFusion);
        }
    }

    public IDisposableReadOnlyCollection<DisposableNamedOnnxValue> Run(string inputName, DenseTensor<float> input, string? output = null)
    {
        var active = current!;
        var inputs = new[] { NamedOnnxValue.CreateFromTensor(inputName, input) };
        try
        {
            return RunOn(active.Session);
        }
        catch (OnnxRuntimeException) when (active.Gpu)
        {
            // The GPU refused the work (old driver, full video memory…): continue on the CPU with the 32-bit model.
            gpuUnavailable = true;
            return RunOn(Open(active.CpuFile, active.CpuFile, false, disableGraphFusion));
        }

        IDisposableReadOnlyCollection<DisposableNamedOnnxValue> RunOn(InferenceSession session) =>
            output is null ? session.Run(inputs) : session.Run(inputs, new[] { output });
    }

    // Call inside Gate, after a result that can't be right: the same model again, from scratch.
    public void Reopen(string file, bool gpu, string? cpuFile = null)
    {
        string fallback = cpuFile ?? file;
        if (!gpu)
        {
            Open(fallback, fallback, false, disableGraphFusion);
            return;
        }
        string wanted = ResolveGpuFile(file, fallback);
        try { Open(wanted, fallback, true, disableGraphFusion); }
        catch (OnnxRuntimeException) { Open(fallback, fallback, false, disableGraphFusion); }
    }

    // Call inside Gate when an external GPU task (such as the startup precision probe) needs all video memory.
    internal static void ReleaseCurrent()
    {
        IdleTimer.Change(Timeout.Infinite, Timeout.Infinite);
        bool hadD3D12 = D3D12Upscaler.IsOpen || D3D12Cutout.IsOpen;
        D3D12Cutout.ReleaseCurrent();
        D3D12Upscaler.ReleaseCurrent();
        var previous = current;
        current = null;
        previous?.Session.Dispose();
        if (previous is not null || hadD3D12)
            Released?.Invoke();
    }

    // Opens a standalone GPU session for short probes without disturbing gpuUnavailable or the active session slot.
    internal static InferenceSession OpenProbeGpu(string file, bool disableFusion = true)
    {
        var setup = configureGpu ?? throw new InvalidOperationException("GPU provider is not configured.");
        using var options = new SessionOptions();
        if (disableFusion)
            options.AddSessionConfigEntry("ep.dml.disable_graph_fusion", "1");
        setup(options);
        return new InferenceSession(ModelPath(file), options);
    }

    // Opens a standalone CPU session for accuracy reference probes when free VRAM cannot fit DirectML FP32.
    internal static InferenceSession OpenProbeCpu(string file)
    {
        using var options = new SessionOptions { EnableCpuMemArena = false };
        return new InferenceSession(ModelPath(file), options);
    }

    // Call inside Gate once work is done: the model stays ready for the next job, then closes on its own.
    public static void Done(bool heavy = false)
    {
        // The early close only pays off when the model really overflowed into ordinary memory: reopening it is slow.
        if (heavy)
            heavy = current?.Gpu == true && UpscaleBackend.SafeReadMemory() is not { NonLocalUsageBytes: < 512L * 1024 * 1024, IsUma: false };
        closeModelOnly = heavy;
        IdleTimer.Change(heavy ? HeavyRelease : IdleRelease, Timeout.InfiniteTimeSpan);
    }

    private static void ReleaseIfIdle()
    {
        if (!Gate.Wait(0))
            return;
        try
        {
            bool hadD3D12 = D3D12Upscaler.IsOpen || D3D12Cutout.IsOpen;
            D3D12Cutout.ReleaseCurrent();
            D3D12Upscaler.ReleaseCurrent();
            var previous = current;
            current = null;
            previous?.Session.Dispose();
            if (closeModelOnly)
                Done();
            else
            {
                inUse = false;
                Released?.Invoke();
            }
            if (previous is not null || hadD3D12)
            {
                GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: false, compacting: true);
            }
        }
        finally
        {
            Gate.Release();
        }
    }

    private static InferenceSession Open(string file, string cpuFile, bool gpu, bool disableFusion)
    {
        D3D12Cutout.ReleaseCurrent();
        D3D12Upscaler.ReleaseCurrent();
        var previous = current;
        current = null;
        previous?.Session.Dispose();
        using var options = new SessionOptions();
        if (gpu)
        {
            if (disableFusion)
                options.AddSessionConfigEntry("ep.dml.disable_graph_fusion", "1");
            configureGpu!(options);
        }
        else
        {
            // Without the arena the CPU returns memory at every step: with BiRefNet the peak drops from ~5.6 to ~2 GB.
            options.EnableCpuMemArena = false;
        }
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var created = new InferenceSession(ModelPath(file), options);
        AiLog.Write($"opened {file} on {(gpu ? "DirectML" : "CPU")} in {timer.ElapsedMilliseconds} ms");
        current = new ActiveSession(created, file, cpuFile, gpu);
        return created;
    }
}
