using System;
using System.IO;
using System.Threading;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace LucaUtils;

// ONNX models shared by Upscaling and Remove background: GPU (DirectML), with automatic fallback to the CPU.
// One model open at a time (video memory, 6 GB on a 1660 Ti, isn't enough to keep them all),
// closed after a few idle minutes, so the app in the tray doesn't hold on to memory.
internal static class AiSession
{
    public static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly TimeSpan IdleRelease = TimeSpan.FromMinutes(10);
    private static readonly Timer IdleTimer = new(_ => ReleaseIfIdle());
    private static InferenceSession? session;
    private static (string File, bool Gpu) loaded;

    // Settings choice: the GPU is still subject to the automatic CPU fallback.
    public static bool PreferCpu { get; set; }
    // How to turn on the GPU, set by the app (DirectML). If missing, work happens on the CPU.
    public static Action<SessionOptions>? ConfigureGpu { get; set; }
    private static bool UseGpu => !PreferCpu && ConfigureGpu is not null;
    // Tells whoever holds model-related data (Remove background's ready mask) that memory should be freed.
    public static event Action? Released;
    public static bool OnGpu => loaded.Gpu;
    // Used by time estimates: opening a model takes a few extra seconds.
    public static bool IsLoaded(string file) => session is not null && loaded.File == file && loaded.Gpu == UseGpu;

    public static string ModelPath(string file) => Path.Combine(AppContext.BaseDirectory, "Models", file);

    // Call inside Gate.
    public static void Prepare(string file)
    {
        IdleTimer.Change(Timeout.Infinite, Timeout.Infinite);
        bool gpu = UseGpu;
        if (session is not null && loaded == (file, gpu))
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
            Open(file, false);
        }
    }

    public static IDisposableReadOnlyCollection<DisposableNamedOnnxValue> Run(string inputName, DenseTensor<float> input)
    {
        var inputs = new[] { NamedOnnxValue.CreateFromTensor(inputName, input) };
        try
        {
            return session!.Run(inputs);
        }
        catch (OnnxRuntimeException) when (loaded.Gpu)
        {
            // The GPU refused the work (old driver, full video memory…): continue on the CPU.
            return Open(loaded.File, false).Run(inputs);
        }
    }

    // Call inside Gate once work is done: the model stays ready for the next job, then closes on its own.
    public static void Done() => IdleTimer.Change(IdleRelease, Timeout.InfiniteTimeSpan);

    private static void ReleaseIfIdle()
    {
        if (!Gate.Wait(0))
            return;
        try
        {
            session?.Dispose();
            session = null;
            Released?.Invoke();
        }
        finally
        {
            Gate.Release();
        }
    }

    private static InferenceSession Open(string file, bool gpu)
    {
        session?.Dispose();
        session = null;
        var options = new SessionOptions();
        if (gpu)
            ConfigureGpu!(options);
        else
            // Without the arena the CPU returns memory at every step: with BiRefNet the peak drops from ~5.6 to ~2 GB.
            options.EnableCpuMemArena = false;
        session = new InferenceSession(ModelPath(file), options);
        loaded = (file, gpu);
        return session;
    }
}
