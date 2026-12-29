using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Winky;

// Windows only: a job object that ends FFmpeg and yt-dlp together with Winky, even if Winky is closed from Task Manager.
// Without it a long export would go on by itself, with nobody left to use its result.
internal static class ToolJob
{
    private static readonly Lazy<IntPtr> Handle = new(Create);

    public static void Add(Process process)
    {
        if (!OperatingSystem.IsWindows() || Handle.Value == IntPtr.Zero)
            return;
        try { AssignProcessToJobObject(Handle.Value, process.Handle); }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception) { } // already finished
    }

    private static IntPtr Create()
    {
        IntPtr job = CreateJobObjectW(IntPtr.Zero, null);
        var limits = new ExtendedLimits { LimitFlags = 0x2000 }; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
        if (job != IntPtr.Zero && SetInformationJobObject(job, 9, ref limits, Marshal.SizeOf<ExtendedLimits>()))
            return job;
        if (job != IntPtr.Zero)
            CloseHandle(job);
        return IntPtr.Zero;
    }

    // JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
        public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
        public nuint ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateJobObjectW(IntPtr attributes, string? name);
    [DllImport("kernel32.dll")]
    private static extern bool SetInformationJobObject(IntPtr job, int kind, ref ExtendedLimits limits, int size);
    [DllImport("kernel32.dll")]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
}