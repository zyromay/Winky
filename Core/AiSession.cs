using System;
using System.IO;
using System.Runtime;
using System.Threading;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace Winky;

// ONNX models shared by Upscaling and Remove background: GPU (DirectML), with automatic fallback to the CPU.
// One model open at a time (video memory, 6 GB on a 1660 Ti, isn't enough to keep them all),
// closed after 45 idle seconds, so the app in the tray doesn't hold on to memory.
internal sealed class AiSession
{
    // Independent device choices and fallback state, one shared model slot under Gate.
    public static readonly AiSession Upscaling = new();
    public static readonly AiSession Cutout = new();
    private AiSession() { }

    private sealed record ActiveSession(InferenceSession Session, string File, bool Gpu);

    public static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly TimeSpan IdleRelease = TimeSpan.FromSeconds(45);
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
    public static bool OnGpu => current?.Gpu ?? false;
    // Used by time estimates: opening a model takes a few extra seconds.
    public bool IsLoaded(string file) => current is { } active && active.File == file && active.Gpu == UseGpu;

    public static string ModelPath(string file) => Path.Combine(AppContext.BaseDirectory, "Models", file);

    // Call inside Gate.
    public void Prepare(string file)
    {
        IdleTimer.Change(Timeout.Infinite, Timeout.Infinite);
        bool gpu = UseGpu;
        if (current is { } active && active.File == file && active.Gpu == gpu)
            return;
        if (!File.Exists(ModelPath(file)))
            throw new ConversionException("The AI model is missing from the Models folder.");
        if (!gpu)
        {
            Open(file, false);
            return;
        }
        try
        {
            Open(file, true);
        }
        catch (Exception error) when (error is OnnxRuntimeException or DllNotFoundException or EntryPointNotFoundException or InvalidOperationException)
        {
            gpuUnavailable = true;
            Open(file, false);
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
            // The GPU refused the work (old driver, full video memory…): continue on the CPU.
            gpuUnavailable = true;
            return RunOn(Open(active.File, false));
        }

        IDisposableReadOnlyCollection<DisposableNamedOnnxValue> RunOn(InferenceSession session) =>
            output is null ? session.Run(inputs) : session.Run(inputs, new[] { output });
    }

    // Call inside Gate, after a result that can't be right: the same model again, from scratch.
    public void Reopen(string file, bool gpu)
    {
        if (!gpu)
        {
            Open(file, false);
            return;
        }
        try { Open(file, true); }
        catch (OnnxRuntimeException) { Open(file, false); }
    }

    // Call inside Gate once work is done: the model stays ready for the next job, then closes on its own.
    public static void Done() => IdleTimer.Change(IdleRelease, Timeout.InfiniteTimeSpan);

    private static void ReleaseIfIdle()
    {
        if (!Gate.Wait(0))
            return;
        try
        {
            var previous = current;
            current = null;
            previous?.Session.Dispose();
            Released?.Invoke();
            if (previous is not null)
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

    private static InferenceSession Open(string file, bool gpu)
    {
        var previous = current;
        current = null;
        previous?.Session.Dispose();
        using var options = new SessionOptions();
        if (gpu)
            configureGpu!(options);
        else
            // Without the arena the CPU returns memory at every step: with BiRefNet the peak drops from ~5.6 to ~2 GB.
            options.EnableCpuMemArena = false;
        var created = new InferenceSession(ModelPath(file), options);
        current = new ActiveSession(created, file, gpu);
        return created;
    }
}
