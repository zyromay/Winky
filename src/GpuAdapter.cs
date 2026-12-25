using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace Winky;

// Reads the high-performance DirectX graphics adapter name, UMD driver version, UMA architecture flag
// (D3D12_FEATURE_ARCHITECTURE), live DXGI VRAM budget (IDXGIAdapter3::QueryVideoMemoryInfo), and system-wide
// dedicated VRAM usage for that exact adapter LUID via Windows PDH ("\GPU Adapter Memory(luid_...)\Dedicated Usage").
internal static class GpuAdapter
{
    private static readonly Guid IidDxgiFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");
    private static readonly Guid IidDxgiFactory6 = new("c1b6694f-ff09-44a9-b03c-77900a0a1d17");
    private static readonly Guid IidDxgiAdapter1 = new("29038f61-3839-4626-91fd-086879011a05");
    private static readonly Guid IidDxgiAdapter3 = new("645967A4-1392-4310-A798-8053CE3E93FD");
    private static readonly Guid IidDxgiDevice = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
    private static readonly Guid IidD3D12Device = new("189819f1-1db6-4b57-be54-1821339b85f7");

    private const uint DxgiGpuPreferenceHighPerformance = 2;
    private const uint DxgiAdapterFlagSoftware = 2;
    private const uint DxgiMemorySegmentGroupLocal = 0;
    private const uint DxgiMemorySegmentGroupNonLocal = 1;
    private const uint D3DFeatureLevel11_0 = 0xb000;
    private const uint D3D12FeatureArchitecture = 1;
    private const uint PdhFmtLarge = 0x00000400;

    // Cached per adapter LUID so ReadVideoMemory() never recreates D3D12 devices or PDH queries on every call.
    private static readonly ConcurrentDictionary<long, bool> umaCache = new();
    private static readonly object pdhLock = new();
    private static long pdhLuid;
    private static IntPtr pdhQuery;
    private static IntPtr pdhCounter;
    private static bool pdhFailed;

    internal static GpuIdentity? ReadHighPerformance()
    {
        IntPtr factory = IntPtr.Zero;
        IntPtr adapter = IntPtr.Zero;
        try
        {
            if (!TryOpenHighPerformanceAdapter(out factory, out adapter))
                return null;
            var getDesc1 = Slot<GetDesc1Fn>(adapter, 10);
            if (getDesc1(adapter, out var desc) < 0)
                return null;
            string name = $"{desc.Description.Trim()} [{desc.VendorId:X4}:{desc.DeviceId:X4}:{desc.Revision:X2}]";

            string driver = "unknown";
            var checkSupport = Slot<CheckInterfaceSupportFn>(adapter, 9);
            Guid dxgiDeviceId = IidDxgiDevice;
            if (checkSupport(adapter, ref dxgiDeviceId, out long umd) >= 0 && umd != 0)
                driver = $"{(umd >> 48) & 0xFFFF}.{(umd >> 32) & 0xFFFF}.{(umd >> 16) & 0xFFFF}.{umd & 0xFFFF}";
            return new GpuIdentity(name, driver);
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            if (adapter != IntPtr.Zero) Marshal.Release(adapter);
            if (factory != IntPtr.Zero) Marshal.Release(factory);
        }
    }

    internal static GpuMemoryInfo? ReadVideoMemory()
    {
        IntPtr factory = IntPtr.Zero;
        IntPtr adapter = IntPtr.Zero;
        IntPtr adapter3 = IntPtr.Zero;
        try
        {
            if (!TryOpenHighPerformanceAdapter(out factory, out adapter))
                return null;
            var getDesc1 = Slot<GetDesc1Fn>(adapter, 10);
            if (getDesc1(adapter, out var desc) < 0)
                return null;
            var qi = Slot<QueryInterfaceFn>(adapter, 0);
            Guid iid3 = IidDxgiAdapter3;
            if (qi(adapter, ref iid3, out adapter3) < 0 || adapter3 == IntPtr.Zero)
                return null;
            var queryMem = Slot<QueryVideoMemoryInfoFn>(adapter3, 14);
            if (queryMem(adapter3, 0, DxgiMemorySegmentGroupLocal, out var local) < 0)
                return null;
            queryMem(adapter3, 0, DxgiMemorySegmentGroupNonLocal, out var nonLocal);

            long luidKey = ((long)desc.LuidHigh << 32) | desc.LuidLow;
            bool isUma = umaCache.GetOrAdd(luidKey, _ => DetectUma(adapter, (long)(ulong)desc.DedicatedVideoMemory));
            long systemDedicated = isUma ? -1 : ReadSystemDedicatedUsageBytes(desc.LuidHigh, desc.LuidLow);

            return new GpuMemoryInfo(
                (long)local.Budget,
                (long)local.CurrentUsage,
                (long)nonLocal.CurrentUsage,
                (long)(ulong)desc.DedicatedVideoMemory,
                systemDedicated,
                isUma);
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            if (adapter3 != IntPtr.Zero) Marshal.Release(adapter3);
            if (adapter != IntPtr.Zero) Marshal.Release(adapter);
            if (factory != IntPtr.Zero) Marshal.Release(factory);
        }
    }

    // Checks D3D12_FEATURE_ARCHITECTURE.UMA once per adapter LUID so integrated GPUs (small 128 MB dedicated carve-out)
    // rely on DXGI Budget instead of being wrongly forced onto CPU.
    private static bool DetectUma(IntPtr adapter, long dedicatedBytes)
    {
        IntPtr device = IntPtr.Zero;
        try
        {
            Guid iid = IidD3D12Device;
            if (D3D12CreateDevice(adapter, D3DFeatureLevel11_0, ref iid, out device) >= 0 && device != IntPtr.Zero)
            {
                var checkFeature = Slot<CheckFeatureSupportArchFn>(device, 13);
                var arch = new D3D12FeatureDataArchitecture();
                if (checkFeature(device, D3D12FeatureArchitecture, ref arch, (uint)Marshal.SizeOf<D3D12FeatureDataArchitecture>()) >= 0)
                    return arch.Uma != 0;
            }
        }
        catch (Exception) { }
        finally
        {
            if (device != IntPtr.Zero) Marshal.Release(device);
        }
        // Fallback heuristic if D3D12 device creation fails: < 512 MB dedicated memory is almost certainly an iGPU/UMA.
        return dedicatedBytes > 0 && dedicatedBytes < 512L * 1024 * 1024;
    }

    // Reads "\GPU Adapter Memory(luid_0xHHHHHHHH_0xLLLLLLLL_phys_0)\Dedicated Usage" using English PDH names
    // (works on any Windows UI language, takes ~0.5-1.5 ms once the query handle is open).
    private static long ReadSystemDedicatedUsageBytes(int luidHigh, uint luidLow)
    {
        long key = ((long)luidHigh << 32) | luidLow;
        lock (pdhLock)
        {
            try
            {
                if (pdhLuid != key)
                {
                    ClosePdhLocked();
                    pdhLuid = key;
                    pdhFailed = false;
                }
                if (pdhFailed)
                    return -1;
                if (pdhQuery == IntPtr.Zero)
                {
                    if (PdhOpenQueryW(null, IntPtr.Zero, out pdhQuery) != 0 || pdhQuery == IntPtr.Zero)
                    {
                        pdhFailed = true;
                        return -1;
                    }
                    string path = $@"\GPU Adapter Memory(luid_0x{(uint)luidHigh:x8}_0x{luidLow:x8}_phys_0)\Dedicated Usage";
                    if (PdhAddEnglishCounterW(pdhQuery, path, IntPtr.Zero, out pdhCounter) != 0 || pdhCounter == IntPtr.Zero)
                    {
                        ClosePdhLocked();
                        pdhFailed = true;
                        return -1;
                    }
                }
                if (PdhCollectQueryData(pdhQuery) != 0)
                    return -1;
                if (PdhGetFormattedCounterValue(pdhCounter, PdhFmtLarge, out _, out var val) != 0 || val.CStatus != 0)
                    return -1;
                return val.LargeValue >= 0 ? val.LargeValue : -1;
            }
            catch (Exception)
            {
                ClosePdhLocked();
                pdhFailed = true;
                return -1;
            }
        }
    }

    private static void ClosePdhLocked()
    {
        pdhCounter = IntPtr.Zero;
        if (pdhQuery != IntPtr.Zero)
        {
            try { PdhCloseQuery(pdhQuery); } catch (Exception) { }
            pdhQuery = IntPtr.Zero;
        }
    }

    private static bool TryOpenHighPerformanceAdapter(out IntPtr factory, out IntPtr adapter)
    {
        factory = IntPtr.Zero;
        adapter = IntPtr.Zero;
        Guid factory6Id = IidDxgiFactory6;
        if (CreateDXGIFactory1(ref factory6Id, out factory) >= 0 && factory != IntPtr.Zero)
        {
            adapter = FindHardwareAdapter(factory, useFactory6: true);
            return adapter != IntPtr.Zero;
        }
        Guid factory1Id = IidDxgiFactory1;
        if (CreateDXGIFactory1(ref factory1Id, out factory) < 0 || factory == IntPtr.Zero)
            return false;
        adapter = FindHardwareAdapter(factory, useFactory6: false);
        return adapter != IntPtr.Zero;
    }

    private static IntPtr FindHardwareAdapter(IntPtr factory, bool useFactory6)
    {
        var enumPref = useFactory6 ? Slot<EnumAdapterByGpuPreferenceFn>(factory, 29) : null;
        var enum1 = useFactory6 ? null : Slot<EnumAdapters1Fn>(factory, 12);
        for (uint i = 0; i < 16; i++)
        {
            Guid adapterId = IidDxgiAdapter1;
            int hr = useFactory6
                ? enumPref!(factory, i, DxgiGpuPreferenceHighPerformance, ref adapterId, out var candidate)
                : enum1!(factory, i, out candidate);
            if (hr < 0 || candidate == IntPtr.Zero)
                break;
            var getDesc1 = Slot<GetDesc1Fn>(candidate, 10);
            if (getDesc1(candidate, out var desc) >= 0 && (desc.Flags & DxgiAdapterFlagSoftware) == 0)
                return candidate;
            Marshal.Release(candidate);
        }
        return IntPtr.Zero;
    }

    private static T Slot<T>(IntPtr comObject, int index) where T : Delegate
    {
        IntPtr vtable = Marshal.ReadIntPtr(comObject);
        IntPtr fn = Marshal.ReadIntPtr(vtable, index * IntPtr.Size);
        return Marshal.GetDelegateForFunctionPointer<T>(fn);
    }

    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr ppFactory);

    [DllImport("d3d12.dll")]
    private static extern int D3D12CreateDevice(IntPtr pAdapter, uint minimumFeatureLevel, ref Guid riid, out IntPtr ppDevice);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQueryW(string? szDataSource, IntPtr dwUserData, out IntPtr phQuery);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounterW(IntPtr hQuery, string szFullCounterPath, IntPtr dwUserData, out IntPtr phCounter);

    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(IntPtr hQuery);

    [DllImport("pdh.dll")]
    private static extern uint PdhGetFormattedCounterValue(IntPtr hCounter, uint dwFormat, out uint lpdwType, out PdhFmtCounterValue pValue);

    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(IntPtr hQuery);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int QueryInterfaceFn(IntPtr obj, ref Guid riid, out IntPtr ppvObject);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EnumAdapters1Fn(IntPtr factory, uint adapter, out IntPtr ppAdapter);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EnumAdapterByGpuPreferenceFn(IntPtr factory, uint adapter, uint preference, ref Guid riid, out IntPtr ppvAdapter);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CheckInterfaceSupportFn(IntPtr adapter, ref Guid interfaceName, out long umdVersion);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetDesc1Fn(IntPtr adapter, out DxgiAdapterDesc1 desc);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int QueryVideoMemoryInfoFn(IntPtr adapter, uint nodeIndex, uint memorySegmentGroup, out DxgiQueryVideoMemoryInfo info);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CheckFeatureSupportArchFn(IntPtr device, uint feature, ref D3D12FeatureDataArchitecture data, uint dataSize);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DxgiAdapterDesc1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Description;
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public UIntPtr DedicatedVideoMemory;
        public UIntPtr DedicatedSystemMemory;
        public UIntPtr SharedSystemMemory;
        public uint LuidLow;
        public int LuidHigh;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DxgiQueryVideoMemoryInfo
    {
        public ulong Budget;
        public ulong CurrentUsage;
        public ulong AvailableForReservation;
        public ulong CurrentReservation;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D12FeatureDataArchitecture
    {
        public uint NodeIndex;
        public int TileBasedRenderer;
        public int Uma;
        public int CacheCoherentUma;
    }

    [StructLayout(LayoutKind.Explicit, Size = 16)]
    private struct PdhFmtCounterValue
    {
        [FieldOffset(0)] public uint CStatus;
        [FieldOffset(8)] public long LargeValue;
    }
}
