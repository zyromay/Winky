using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Winky;

// While Winky works, everything else on the PC goes first: lower priority on the processor and on the graphics card.
// With nothing else running the work takes the same time. FFmpeg started meanwhile inherits the lower priority.
internal sealed class BackgroundWork : IDisposable
{
    private static readonly object Sync = new();
    private static int active;
    private bool disposed;

    public static BackgroundWork Begin()
    {
        lock (Sync)
            if (active++ == 0)
                Apply(ProcessPriorityClass.BelowNormal, gpuPriority: 1);
        return new BackgroundWork();
    }

    public void Dispose()
    {
        lock (Sync)
        {
            if (disposed)
                return;
            disposed = true;
            if (--active == 0)
                Apply(ProcessPriorityClass.Normal, gpuPriority: 2);
        }
    }

    private static void Apply(ProcessPriorityClass cpu, int gpuPriority)
    {
        if (!OperatingSystem.IsWindows())
            return;
        try
        {
            using var process = Process.GetCurrentProcess();
            process.PriorityClass = cpu;
            D3DKMTSetProcessSchedulingPriorityClass(process.Handle, gpuPriority);
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException
            or DllNotFoundException or EntryPointNotFoundException)
        {
            Debug.WriteLine(error); // only a courtesy: the work goes on
        }
    }

    // 0 idle, 1 below normal, 2 normal
    [DllImport("gdi32.dll")]
    private static extern int D3DKMTSetProcessSchedulingPriorityClass(IntPtr process, int priority);
}