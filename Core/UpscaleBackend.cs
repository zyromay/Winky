using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace Winky;

internal readonly record struct GpuIdentity(string Adapter, string Driver);

internal readonly record struct GpuMemoryInfo(
    long LocalBudgetBytes,
    long LocalUsageBytes,
    long NonLocalUsageBytes,
    long DedicatedTotalBytes,
    long SystemDedicatedUsageBytes = -1,
    bool IsUma = false)
{
    // On discrete GPUs, combines DXGI process budget with real system-wide dedicated usage on the same adapter LUID
    // (reclaiming our own process session memory only when it will be closed before allocating the new one).
    // On UMA/integrated GPUs (small dedicated carve-out) or when PDH is unavailable, falls back to DXGI Budget.
    public long AvailableBytes(bool willReleaseOwnSession)
    {
        long ownReclaim = willReleaseOwnSession ? LocalUsageBytes : 0;
        long byBudget = Math.Max(0, LocalBudgetBytes - LocalUsageBytes + ownReclaim);
        if (!IsUma && SystemDedicatedUsageBytes >= 0 && DedicatedTotalBytes > 0)
        {
            long bySystem = Math.Max(0, DedicatedTotalBytes - SystemDedicatedUsageBytes + ownReclaim);
            return Math.Min(byBudget, bySystem);
        }
        return byBudget;
    }
}

internal enum UpscaleBackendKind
{
    DirectMlFp32,
    DirectMlFp16,
    D3D12Fp16
}

internal readonly record struct CandidateBenchmark(double MedianMs, byte[] Output, bool HasNonFinite);

// Extensible candidate contract so custom GPU backends (such as D3D12 half2 compute) plug straight into the selector.
internal interface IUpscaleCandidate
{
    UpscaleBackendKind Kind { get; }
    string Id { get; }
    bool IsAvailable();
    // Lightweight check used at startup to accept a verified cache entry without creating a D3D12 device.
    bool IsCacheAvailable() => IsAvailable();
    CandidateBenchmark RunProbe(float[] tileNchw, int tileSide, int warmup, int runs, CancellationToken cancellationToken);
}

// Chooses the GPU engine for upscaling in two steps:
// - First use on a PC: QuickCheck opens our D3D12 engine and compares one tile with a result computed in advance
//   (Models/upscale-check.bin). It takes the place of the usual warm-up, so the first photo doesn't wait for anything.
// - Later, with nothing going on, the probe measures all engines with the Fast model and saves the best one. It gives way
//   to the user at any moment and never closes a model opened for them.
// DirectML FP32 is used whenever D3D12 is missing, or its pixels are not the expected ones.
internal static class UpscaleBackend
{
    private const string ModelSchema = "winkynet-v2.1-t512-ec-f32b16-d48b16";
    private const double MinSpeedupFactor = 0.90; // Candidate must be at least 10% faster than DirectML FP32.
    private const long MinProbeAvailableVramBytes = 1500L * 1024 * 1024; // Postpone probe if VRAM budget is tight.
    private const long MaxProbeSharedSpillBytes = 256L * 1024 * 1024;    // Reject measurement if GPU spilled to system RAM.
    private const long DetailedD3D12MinVramBytes = 1050L * 1024 * 1024;
    private const int WarmupRuns = 1;
    private const int TimedRuns = 3;
    private const int MaxAllowedLevelDiff = 6;
    private const double MaxAllowedMeanDiff = 0.5;
    private const double MaxAllowedGe3Fraction = 0.005;

    private static readonly object stateLock = new();
    private static readonly List<IUpscaleCandidate> candidates = new()
    {
        new DirectMlCandidate(UpscaleBackendKind.DirectMlFp32, "dml32", Upscaler.FastModelFile32),
        new D3D12Candidate("d3d12fp16", Upscaler.FastModelFile32, Upscaler.TileSize, margin: 32, strips: 2),
        new DirectMlCandidate(UpscaleBackendKind.DirectMlFp16, "dml16", Upscaler.FastModelFile16),
    };

    private static volatile UpscaleBackendKind activeFast = UpscaleBackendKind.DirectMlFp32;
    private static volatile UpscaleBackendKind activeDetailed = UpscaleBackendKind.DirectMlFp32;
    private static Task<UpscaleBackendKind>? runningProbe;
    private static string? probedKey;
    // Outcome of QuickCheck per model, valid until the probe has decided: null = not checked yet.
    private static readonly bool?[] quick = new bool?[2];

    internal static Func<GpuIdentity?>? ReadGpuIdentity { get; set; }
    internal static Func<GpuMemoryInfo?>? ReadGpuMemory { get; set; }
    internal static string CacheFile { get; set; } = AppPaths.LocalFile("upscale-backend.json");

    public static UpscaleBackendKind Active => ActiveFor(UpscaleModel.Fast);
    public static UpscaleBackendKind ActiveFor(UpscaleModel model)
    {
        lock (stateLock)
            return probedKey is null && quick[(int)model] == true ? UpscaleBackendKind.D3D12Fp16
                : model == UpscaleModel.Detailed ? activeDetailed : activeFast;
    }
    public static bool UseFp16 => Active == UpscaleBackendKind.DirectMlFp16;
    public static bool UseD3D12 => Active == UpscaleBackendKind.D3D12Fp16;
    public static bool UseFp16For(UpscaleModel model) => ActiveFor(model) == UpscaleBackendKind.DirectMlFp16;
    public static bool UseD3D12For(UpscaleModel model) => ActiveFor(model) == UpscaleBackendKind.D3D12Fp16;
    public static string ActiveId => IdOf(Active);
    public static string ActiveIdFor(UpscaleModel model) => IdOf(ActiveFor(model));
    internal static bool HasCachedDecision
    {
        get { lock (stateLock) return probedKey is not null; }
    }

    private static string IdOf(UpscaleBackendKind kind) => kind switch
    {
        UpscaleBackendKind.D3D12Fp16 => "d3d12fp16",
        UpscaleBackendKind.DirectMlFp16 => "dml16",
        _ => "dml32"
    };

    internal static void RegisterCandidate(IUpscaleCandidate candidate)
    {
        lock (stateLock)
        {
            if (candidates.All(c => c.Id != candidate.Id))
                candidates.Add(candidate);
        }
    }

    internal static void ResetForTest()
    {
        lock (stateLock)
        {
            activeFast = UpscaleBackendKind.DirectMlFp32;
            activeDetailed = UpscaleBackendKind.DirectMlFp32;
            runningProbe = null;
            probedKey = null;
            Array.Clear(quick);
        }
    }

    // Call inside AiSession.Gate, before choosing the engine. Does something only while this PC has no saved choice:
    // leaves the D3D12 engine open and warm if its pixels are right.
    internal static void QuickCheck(UpscaleModel model, string file, int tile, int margin, int strips, long neededBytes)
    {
        lock (stateLock)
            if (probedKey is not null || quick[(int)model] is not null)
                return;
        if (!AiSession.Upscaling.UseGpu || !D3D12Upscaler.IsSupported())
            return;
        if (SafeReadMemory() is { } memory && memory.AvailableBytes(AiSession.HasOpenGpuSession) < neededBytes)
            return;
        if (UpscaleReference.Read(model, tile) is not { } expected)
            return;
        var watch = Stopwatch.StartNew();
        bool ok = false;
        if (D3D12Upscaler.TryPrepare(file, tile, margin, strips, out _))
        {
            int side = (tile - 2 * margin) * 4;
            var output = new byte[3 * side * side];
            ok = D3D12Upscaler.TryRun(BuildTestTile(tile), 4, output) && UpscaleReference.Matches(expected, output);
            if (!ok)
                D3D12Upscaler.ReleaseCurrent();
        }
        AiLog.Write($"first check of {model} on D3D12: {(ok ? "ok" : "not usable")} in {watch.ElapsedMilliseconds} ms");
        lock (stateLock)
            quick[(int)model] = ok;
    }

    // Reads a previously validated per-model choice if GPU, driver, models and D3D12 DLL hash still match.
    internal static bool LoadCached()
    {
        var entry = ReadCache();
        if (entry is null)
            return false;
        var identity = SafeReadGpu();
        string modelVersion = ComputeModelVersion();
        if (identity is not { } gpu || entry.Adapter != gpu.Adapter || entry.Driver != gpu.Driver || entry.ModelVersion != modelVersion)
            return false;
        IUpscaleCandidate? matchedFast;
        IUpscaleCandidate? matchedDet = null;
        lock (stateLock)
        {
            matchedFast = candidates.FirstOrDefault(c => string.Equals(c.Id, entry.Backend, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrEmpty(entry.DetailedBackend))
                matchedDet = candidates.FirstOrDefault(c => string.Equals(c.Id, entry.DetailedBackend, StringComparison.OrdinalIgnoreCase));
        }
        if (matchedFast is null || !matchedFast.IsCacheAvailable())
            return false;
        // If Fast chose D3D12, Detailed must have its own verified cached outcome; otherwise re-probe.
        if (matchedFast.Kind == UpscaleBackendKind.D3D12Fp16 && (matchedDet is null || !matchedDet.IsCacheAvailable()))
            return false;
        var detKind = matchedDet is not null && matchedDet.IsCacheAvailable()
            ? matchedDet.Kind
            : (matchedFast.Kind == UpscaleBackendKind.D3D12Fp16 ? UpscaleBackendKind.DirectMlFp32 : matchedFast.Kind);
        lock (stateLock)
        {
            activeFast = matchedFast.Kind;
            activeDetailed = detKind;
            probedKey = CacheKeyOf(gpu, modelVersion);
        }
        return true;
    }

    // Starts the background probe if no valid cached choice exists for this GPU, driver and model/DLL version.
    internal static Task<UpscaleBackendKind> ProbeAsync(CancellationToken cancellationToken = default, TimeSpan? initialDelay = null)
    {
        if (!AiSession.Upscaling.UseGpu)
            return Task.FromResult(UpscaleBackendKind.DirectMlFp32);
        if (LoadCached())
            return Task.FromResult(activeFast);

        var identity = SafeReadGpu();
        string modelVersion = ComputeModelVersion();
        string key = CacheKeyOf(identity, modelVersion);

        lock (stateLock)
        {
            if (probedKey == key)
                return Task.FromResult(Active);
            if (runningProbe is not null && !runningProbe.IsCompleted)
                return runningProbe;
            runningProbe = Task.Run(() => ProbeWhenIdleAsync(identity, modelVersion, key, initialDelay, cancellationToken), cancellationToken);
            return runningProbe;
        }
    }

    // Repeats the probe until it has decided: each attempt waits until no user work is running or prepared, and starts
    // over after being interrupted. Attempts that ended for lack of video memory are spaced out more and more.
    private static async Task<UpscaleBackendKind> ProbeWhenIdleAsync(
        GpuIdentity? identity, string modelVersion, string key, TimeSpan? initialDelay, CancellationToken cancellationToken)
    {
        try
        {
            if (initialDelay is { TotalMilliseconds: > 0 } delay)
                await Task.Delay(delay, cancellationToken);
            for (int postponed = 0; AiSession.Upscaling.UseGpu;)
            {
                while (!AiSession.Idle)
                    await Task.Delay(1000, cancellationToken);
                var idle = AiSession.BeginIdleWork(cancellationToken);
                bool again = await RunProbeAsync(identity, modelVersion, key, idle);
                cancellationToken.ThrowIfCancellationRequested();
                if (!again)
                    break;
                if (!idle.IsCancellationRequested)
                    await Task.Delay(TimeSpan.FromSeconds(Math.Min(30 << Math.Min(postponed++, 5), 900)), cancellationToken);
            }
        }
        catch (OperationCanceledException) { }
        return Active;
    }

    // The probe works on engines of its own and never takes the Gate: opening one can take seconds and can't be interrupted,
    // and the user must not wait for it. Whatever was measured while the user came in is thrown away.
    private static void ThrowIfBusy(CancellationToken cancellationToken)
    {
        if (!AiSession.Idle || cancellationToken.IsCancellationRequested)
            throw new OperationCanceledException(cancellationToken);
    }

    // One attempt. Returns true if it should be repeated later (interrupted, or not enough free video memory).
    private static async Task<bool> RunProbeAsync(GpuIdentity? identity, string modelVersion, string key, CancellationToken cancellationToken)
    {
        try
        {
            var total = Stopwatch.StartNew();
            IUpscaleCandidate[] snapshot;
            lock (stateLock)
                snapshot = candidates.ToArray();

            var baseline = snapshot.FirstOrDefault(c => c.Kind == UpscaleBackendKind.DirectMlFp32);
            if (baseline is null || !baseline.IsAvailable())
                return false;

            float[] tile = BuildTestTile(Upscaler.TileSize);
            CandidateBenchmark baseResult;
            bool spilled = false;

            ThrowIfBusy(cancellationToken);
            if (!HasComfortableVramForProbe(out var memBefore))
                return true; // Postpone: do not save a decision made under memory pressure.
            baseResult = baseline.RunProbe(tile, Upscaler.TileSize, WarmupRuns, TimedRuns, cancellationToken);
            if (DidSpillToShared(memBefore))
                spilled = true;
            ThrowIfBusy(cancellationToken);

            if (spilled)
                return true;
            if (baseResult.HasNonFinite || !IsSaneImage(baseResult.Output) || !(baseResult.MedianMs > 0))
                return false;

            var timings = new Dictionary<string, double> { [baseline.Id] = Math.Round(baseResult.MedianMs, 2) };
            IUpscaleCandidate winner = baseline;
            IUpscaleCandidate bestDirectMl = baseline;
            double bestMs = baseResult.MedianMs;
            double bestDmlMs = baseResult.MedianMs;

            foreach (var candidate in snapshot)
            {
                if (candidate.Kind == UpscaleBackendKind.DirectMlFp32 || !candidate.IsAvailable())
                    continue;
                // DirectML at 16 bit only matters where our engine is not available or not better.
                if (candidate.Kind == UpscaleBackendKind.DirectMlFp16 && winner.Kind == UpscaleBackendKind.D3D12Fp16)
                    continue;
                await Task.Yield();
                cancellationToken.ThrowIfCancellationRequested();
                if (!AiSession.Upscaling.UseGpu)
                    return false;

                try
                {
                    CandidateBenchmark candResult;
                    bool candSpilled = false;
                    ThrowIfBusy(cancellationToken);
                    if (!HasComfortableVramForProbe(out var memNow))
                        return true;
                    candResult = candidate.RunProbe(tile, Upscaler.TileSize, WarmupRuns, TimedRuns, cancellationToken);
                    if (DidSpillToShared(memNow))
                        candSpilled = true;
                    ThrowIfBusy(cancellationToken);

                    if (candSpilled)
                        return true;
                    if (candResult.HasNonFinite || !(candResult.MedianMs > 0))
                        continue;
                    timings[candidate.Id] = Math.Round(candResult.MedianMs, 2);
                    if (!OutputsMatch(baseResult.Output, candResult.Output))
                        continue;
                    if (candidate.Kind == UpscaleBackendKind.DirectMlFp16 && candResult.MedianMs <= baseResult.MedianMs * MinSpeedupFactor && candResult.MedianMs < bestDmlMs)
                    {
                        bestDmlMs = candResult.MedianMs;
                        bestDirectMl = candidate;
                    }
                    if (candResult.MedianMs <= baseResult.MedianMs * MinSpeedupFactor && candResult.MedianMs < bestMs)
                    {
                        bestMs = candResult.MedianMs;
                        winner = candidate;
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception error)
                {
                    Debug.WriteLine($"Upscale probe candidate {candidate.Id} failed: {error.Message}");
                }
            }

            // Detailed uses different channel widths (192 trunk, 64 detail) and 4-quadrant EarlyCrop:
            // verify one real Detailed tile on D3D12 against the expected result before enabling D3D12 for Detailed.
            UpscaleBackendKind detailedChoice = winner.Kind == UpscaleBackendKind.D3D12Fp16 ? bestDirectMl.Kind : winner.Kind;
            bool detailedChecked = winner.Kind != UpscaleBackendKind.D3D12Fp16;
            if (winner.Kind == UpscaleBackendKind.D3D12Fp16)
            {
                await Task.Yield();
                cancellationToken.ThrowIfCancellationRequested();
                var (detPassed, detCompleted, detD3dMs) = VerifyDetailedD3D12(tile, cancellationToken);
                detailedChecked = detCompleted;
                if (detPassed)
                    detailedChoice = UpscaleBackendKind.D3D12Fp16;
                if (detD3dMs > 0)
                    timings["d3d12fp16_detailed"] = Math.Round(detD3dMs, 2);
            }

            lock (stateLock)
            {
                activeFast = winner.Kind;
                activeDetailed = detailedChoice;
                if (detailedChecked)
                    probedKey = key;
            }
            if (identity is { } gpu && detailedChecked)
                WriteCache(new CacheEntry(gpu.Adapter, gpu.Driver, modelVersion, winner.Id, IdOf(detailedChoice), timings, DateTime.UtcNow));
            AiLog.Write($"speed check: {string.Join(", ", timings.Select(t => $"{t.Key} {t.Value} ms"))} -> {winner.Id}, Detailed {IdOf(detailedChoice)}, took {total.ElapsedMilliseconds} ms");
            return !detailedChecked;
        }
        catch (OperationCanceledException)
        {
            return true;
        }
        catch (Exception error)
        {
            Debug.WriteLine($"Upscale probe failed, staying on FP32: {error.Message}");
            lock (stateLock)
            {
                activeFast = UpscaleBackendKind.DirectMlFp32;
                activeDetailed = UpscaleBackendKind.DirectMlFp32;
            }
            return false;
        }
    }

    // Runs one 512x512 tile of Detailed through D3D12 and compares it with the result computed in advance on the CPU.
    // Returns (passed, completedWithoutMemoryPostpone, d3d12Ms).
    private static (bool Passed, bool Completed, double D3D12Ms) VerifyDetailedD3D12(
        float[] tile, CancellationToken cancellationToken)
    {
        if (!D3D12Upscaler.IsSupported() || !File.Exists(AiSession.ModelPath(Upscaler.DetailedModelFile32)))
            return (false, true, 0);

        if (UpscaleReference.Read(UpscaleModel.Detailed, Upscaler.TileSize) is not { } expected)
            return (false, true, 0);
        ThrowIfBusy(cancellationToken);
        if (SafeReadMemory() is { } memory && memory.AvailableBytes(false) < DetailedD3D12MinVramBytes)
            return (false, false, 0); // Postpone until VRAM is available.
        try
        {
            using var engine = D3D12Upscaler.OpenProbe(Upscaler.DetailedModelFile32, Upscaler.TileSize, Upscaler.DetailedMargin, Upscaler.DetailedStrips, out _);
            if (engine is null)
                return (false, true, 0);
            int outSide = (Upscaler.TileSize - 2 * Upscaler.DetailedMargin) * 4;
            var output = new byte[3 * outSide * outSide];
            var watch = Stopwatch.StartNew();
            bool ok = engine.Run(tile, 4, output);
            watch.Stop();
            ThrowIfBusy(cancellationToken);
            return (ok && UpscaleReference.Matches(expected, output), true, watch.Elapsed.TotalMilliseconds);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Debug.WriteLine($"Detailed D3D12 pixel check failed: {error.Message}");
            return (false, true, 0);
        }
    }
    // Deterministic structured photo-like tile (smooth gradients, curves, edges and textures in 0..1; no random noise).
    internal static float[] BuildTestTile(int side)
    {
        int plane = side * side;
        var tile = new float[3 * plane];
        float inv = 1f / (side - 1);
        for (int y = 0; y < side; y++)
        {
            float ny = y * inv;
            float dy = ny - 0.5f;
            for (int x = 0; x < side; x++)
            {
                float nx = x * inv;
                float dx = nx - 0.5f;
                float dist = MathF.Sqrt(dx * dx + dy * dy);
                float r = 0.22f + 0.50f * nx + 0.14f * MathF.Sin(nx * 19f + ny * 7f);
                float g = 0.30f + 0.42f * ny + 0.12f * MathF.Cos(dist * 28f);
                float b = 0.72f - 0.36f * ny + 0.10f * MathF.Sin((nx - ny) * 23f);
                if (dist < 0.24f)
                {
                    r = 0.78f - 0.25f * dist;
                    g = 0.60f - 0.20f * dist;
                    b = 0.50f - 0.18f * dist;
                }
                if (MathF.Abs(nx - ny * 0.85f - 0.08f) < 0.008f || ((x / 18 + y / 18) % 2 == 0 && x > 280 && y > 280))
                {
                    r *= 0.28f;
                    g *= 0.32f;
                    b *= 0.38f;
                }
                int at = y * side + x;
                tile[at] = Math.Clamp(r, 0f, 1f);
                tile[plane + at] = Math.Clamp(g, 0f, 1f);
                tile[2 * plane + at] = Math.Clamp(b, 0f, 1f);
            }
        }
        return tile;
    }

    internal static bool IsSaneImage(byte[] pixels)
    {
        if (pixels.Length < 1024)
            return false;
        byte min = 255, max = 0;
        for (int i = 0; i < pixels.Length; i += 17)
        {
            byte v = pixels[i];
            if (v < min) min = v;
            if (v > max) max = v;
        }
        return max - min >= 20;
    }

    internal static bool OutputsMatch(byte[] reference, byte[] candidate)
    {
        if (reference.Length != candidate.Length || reference.Length == 0)
            return false;
        long sum = 0;
        long ge3 = 0;
        int max = 0;
        for (int i = 0; i < reference.Length; i++)
        {
            int diff = Math.Abs(reference[i] - candidate[i]);
            sum += diff;
            if (diff >= 3) ge3++;
            if (diff > max) max = diff;
        }
        double mean = (double)sum / reference.Length;
        double ge3Fraction = (double)ge3 / reference.Length;
        return max <= MaxAllowedLevelDiff && mean <= MaxAllowedMeanDiff && ge3Fraction <= MaxAllowedGe3Fraction;
    }

    private static GpuIdentity? SafeReadGpu()
    {
        try { return ReadGpuIdentity?.Invoke(); }
        catch (Exception) { return null; }
    }

    internal static GpuMemoryInfo? SafeReadMemory()
    {
        try { return ReadGpuMemory?.Invoke(); }
        catch (Exception) { return null; }
    }

    private static bool HasComfortableVramForProbe(out GpuMemoryInfo? snapshot)
    {
        snapshot = SafeReadMemory();
        if (snapshot is not { } mem)
            return true;
        long available = mem.AvailableBytes(willReleaseOwnSession: false);
        return available >= MinProbeAvailableVramBytes && mem.NonLocalUsageBytes < MaxProbeSharedSpillBytes;
    }

    private static bool DidSpillToShared(GpuMemoryInfo? before)
    {
        if (before is not { } b || SafeReadMemory() is not { } after)
            return false;
        return after.NonLocalUsageBytes - b.NonLocalUsageBytes > MaxProbeSharedSpillBytes;
    }

    private static string ComputeModelVersion()
    {
        static long FileLen(string path) => File.Exists(path) ? new FileInfo(path).Length : 0;
        long f32 = FileLen(AiSession.ModelPath(Upscaler.FastModelFile32));
        long f16 = FileLen(AiSession.ModelPath(Upscaler.FastModelFile16));
        long d32 = FileLen(AiSession.ModelPath(Upscaler.DetailedModelFile32));
        long d16 = FileLen(AiSession.ModelPath(Upscaler.DetailedModelFile16));
        string dllHash = "none";
        try
        {
            string dllPath = D3D12Upscaler.DllPath;
            if (File.Exists(dllPath))
            {
                using var stream = File.OpenRead(dllPath);
                dllHash = Convert.ToHexString(SHA256.HashData(stream), 0, 8);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return $"{ModelSchema}:{f32}:{f16}:{d32}:{d16}:{dllHash}";
    }

    private static string CacheKeyOf(GpuIdentity? gpu, string modelVersion) =>
        $"{gpu?.Adapter ?? "unknown"}|{gpu?.Driver ?? "unknown"}|{modelVersion}";

    private sealed record CacheEntry(
        string Adapter,
        string Driver,
        string ModelVersion,
        string Backend,
        string? DetailedBackend,
        Dictionary<string, double>? TimingsMs,
        DateTime MeasuredAtUtc);

    private static CacheEntry? ReadCache()
    {
        try
        {
            if (!File.Exists(CacheFile))
                return null;
            return JsonSerializer.Deserialize<CacheEntry>(File.ReadAllText(CacheFile));
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (JsonException) { }
        return null;
    }

    private static void WriteCache(CacheEntry entry)
    {
        try
        {
            string? folder = Path.GetDirectoryName(CacheFile);
            if (!string.IsNullOrEmpty(folder))
                Directory.CreateDirectory(folder);
            string temp = CacheFile + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(entry));
            File.Move(temp, CacheFile, overwrite: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private sealed class DirectMlCandidate(UpscaleBackendKind kind, string id, string modelFile) : IUpscaleCandidate
    {
        public UpscaleBackendKind Kind => kind;
        public string Id => id;

        public bool IsAvailable() =>
            kind == UpscaleBackendKind.DirectMlFp16
                ? AiSession.ModelPairMatches(modelFile, Upscaler.FastModelFile32)
                : File.Exists(AiSession.ModelPath(modelFile));

        public CandidateBenchmark RunProbe(float[] tileNchw, int tileSide, int warmup, int runs, CancellationToken cancellationToken)
        {
            using var session = AiSession.OpenProbeGpu(modelFile, disableFusion: true);
            var tensor = new DenseTensor<float>(tileNchw, new[] { 1, 3, tileSide, tileSide });
            var inputs = new[] { NamedOnnxValue.CreateFromTensor("lr", tensor) };
            string[] outputs = { "x4" };

            for (int i = 0; i < warmup; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var _ = session.Run(inputs, outputs);
            }

            var times = new double[runs];
            byte[]? sample = null;
            var watch = new Stopwatch();
            for (int i = 0; i < runs; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                watch.Restart();
                using var result = session.Run(inputs, outputs);
                times[i] = watch.Elapsed.TotalMilliseconds;
                sample ??= result[0].AsTensor<byte>().ToArray();
            }
            Array.Sort(times);
            return new CandidateBenchmark(times[times.Length / 2], sample ?? Array.Empty<byte>(), HasNonFinite: false);
        }
    }

    private sealed class D3D12Candidate(string id, string modelFile, int tile, int margin, int strips) : IUpscaleCandidate
    {
        public UpscaleBackendKind Kind => UpscaleBackendKind.D3D12Fp16;
        public string Id => id;

        public bool IsAvailable() =>
            D3D12Upscaler.IsSupported() && File.Exists(AiSession.ModelPath(modelFile));

        public bool IsCacheAvailable() =>
            OperatingSystem.IsWindows() && File.Exists(D3D12Upscaler.DllPath) && File.Exists(AiSession.ModelPath(modelFile));

        public CandidateBenchmark RunProbe(float[] tileNchw, int tileSide, int warmup, int runs, CancellationToken cancellationToken)
        {
            using var engine = D3D12Upscaler.OpenProbe(modelFile, tile, margin, strips, out string err)
                ?? throw new InvalidOperationException($"D3D12 probe open failed: {err}");
            int outSide = (tileSide - 2 * margin) * 4;
            var outBuf = new byte[3 * outSide * outSide];

            for (int i = 0; i < warmup; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!engine.Run(tileNchw, 4, outBuf))
                    throw new InvalidOperationException("D3D12 probe warmup failed.");
            }

            var times = new double[runs];
            byte[]? sample = null;
            var watch = new Stopwatch();
            for (int i = 0; i < runs; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                watch.Restart();
                if (!engine.Run(tileNchw, 4, outBuf))
                    throw new InvalidOperationException("D3D12 probe run failed.");
                times[i] = watch.Elapsed.TotalMilliseconds;
                sample ??= (byte[])outBuf.Clone();
            }
            Array.Sort(times);
            return new CandidateBenchmark(times[times.Length / 2], sample ?? Array.Empty<byte>(), HasNonFinite: false);
        }
    }
}
