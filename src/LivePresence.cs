using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Winky;

// Optional community numbers, when enabled in Settings: the live count of running copies and,
// for every processed file, which tool was used and whether it was a photo, a video or audio.
// File names, files and account details never leave the PC.
internal sealed class LivePresence : IDisposable
{
    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false
    })
    {
        Timeout = TimeSpan.FromSeconds(5),
        MaxResponseContentBufferSize = 4096
    };

    private const int MaxPending = 200;
    private readonly Uri? service = GetServiceUrl();
    private readonly object pendingLock = new();
    private readonly List<(string Tool, string Kind, int Count)> pending = new();
    private bool flushScheduled;
    internal bool HasPending
    {
        get { lock (pendingLock) return pending.Count > 0 || flushScheduled; }
    }
    private CancellationTokenSource? active;
    internal static LivePresence? Shared { get; private set; }
    internal bool IsConfigured => service is not null;
    internal string Status { get; private set; } = "";
    internal string Processed { get; private set; } = "";
    // Copies online right now, null when unknown (sharing off, no answer yet).
    internal int? Online { get; private set; }
    // How often the numbers refresh; only demos and tests shorten it.
    internal static TimeSpan RefreshInterval = TimeSpan.FromSeconds(30);
    // Files (photos, videos and audio) processed by everyone who shares, by period: "hour", "day", "month", "all".
    // Null until the first answer.
    internal IReadOnlyDictionary<string, long>? Files { get; private set; }
    internal event Action? Changed;

    internal LivePresence() => Shared = this;

    // Called on the WPF dispatcher so status changes can update Settings directly.
    internal void SetEnabled(bool enabled)
    {
        if (service is null)
        {
            SetStatus("Community numbers are unavailable in this build.", "");
            return;
        }

        if (enabled == (active is not null))
        {
            if (!enabled) SetStatus("Sharing is off.", "");
            return;
        }

        if (!enabled)
        {
            Dispose();
            lock (pendingLock)
            {
                pending.Clear();
                flushScheduled = false;
            }
            Files = null;
            Online = null;
            SetStatus("Sharing is off.", "");
            return;
        }

        active = new CancellationTokenSource();
        SetStatus("Connecting…", "");
        _ = RefreshAsync(active.Token);
    }

    // One processed file. Dropped when sharing is off, so nothing is queued while sharing is off.
    // Batched briefly so multi-file exports coalesce into single POST /events calls.
    internal static void Record(string tool, string kind)
    {
        var shared = Shared;
        if (shared?.active is not { } cts || shared.service is null)
            return;
        CancellationToken token;
        try { token = cts.Token; }
        catch (ObjectDisposedException) { return; }
        if (token.IsCancellationRequested)
            return;
        bool schedule = false;
        lock (shared.pendingLock)
        {
            if (token.IsCancellationRequested || shared.active != cts) return;
            shared.EnqueueLocked((tool, kind, 1));
            if (!shared.flushScheduled)
            {
                shared.flushScheduled = true;
                schedule = true;
            }
        }
        if (schedule)
            _ = shared.FlushSoonAsync(token);
    }

    private async Task FlushSoonAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(1500), token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        (string Tool, string Kind, int Count)[] batch;
        lock (pendingLock)
        {
            if (token.IsCancellationRequested) return;
            flushScheduled = false;
            if (pending.Count == 0)
                return;
            batch = pending.ToArray();
            pending.Clear();
        }
        await SendAsync(batch, token).ConfigureAwait(false);
    }

    private async Task SendAsync((string Tool, string Kind, int Count)[] events, CancellationToken token)
    {
        for (int index = 0; index < events.Length; index++)
        {
            if (token.IsCancellationRequested)
                return;
            var item = events[index];
            bool sent = false;
            try
            {
                string json = JsonSerializer.Serialize(new { tool = item.Tool, kind = item.Kind, count = item.Count });
                using var content = new StringContent(json, Encoding.UTF8, "application/json");
                using var response = await Http.PostAsync(new Uri(service!, "v2/events"), content, token).ConfigureAwait(false);
                sent = response.IsSuccessStatusCode || (int)response.StatusCode == 400; // 400: never retry a refused event
            }
            catch (HttpRequestException) { }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            catch (OperationCanceledException) { return; }
            if (!sent)
            {
                if (!token.IsCancellationRequested)
                {
                    // Stop hammering an unreachable server: requeue this and all remaining items for the next heartbeat.
                    lock (pendingLock)
                        for (int rest = index; !token.IsCancellationRequested && rest < events.Length; rest++)
                            EnqueueLocked(events[rest]);
                }
                return;
            }
        }
    }

    // A failed or batched event merges with others of the same kind (up to 50 per payload) and is bounded in size.
    private void EnqueueLocked((string Tool, string Kind, int Count) item)
    {
        int index = pending.FindIndex(p => p.Tool == item.Tool && p.Kind == item.Kind && p.Count + item.Count <= 50);
        if (index >= 0)
            pending[index] = (item.Tool, item.Kind, pending[index].Count + item.Count);
        else if (pending.Count < MaxPending)
            pending.Add(item);
    }

    private async Task RefreshAsync(CancellationToken token)
    {
        string file = AppPaths.LocalFile("presence.txt");
        string code = PresenceSession.Resume(file, DateTime.UtcNow);
        var session = new Uri(service!, $"v2/presence/{code}");
        using var timer = new PeriodicTimer(RefreshInterval);
        try
        {
            do
            {
                string status = "Live count is temporarily unavailable.", processed = Processed;
                int? online = null;
                try
                {
                    using var response = await Http.PutAsync(session, null, token);
                    token.ThrowIfCancellationRequested();
                    if (response.IsSuccessStatusCode &&
                        int.TryParse(await response.Content.ReadAsStringAsync(token), NumberStyles.None,
                            CultureInfo.InvariantCulture, out int count) && count > 0)
                    {
                        status = OnlineText(count);
                        online = count;
                        PresenceSession.Keep(file, code);
                    }
                    token.ThrowIfCancellationRequested();

                    if (online is not null)
                    {
                        (string, string, int)[] retry;
                        lock (pendingLock) { retry = pending.ToArray(); pending.Clear(); }
                        if (retry.Length > 0)
                            await SendAsync(retry, token);
                        token.ThrowIfCancellationRequested();
                    }

                    using var stats = await Http.GetAsync(new Uri(service!, "stats"), token);
                    token.ThrowIfCancellationRequested();
                    if (stats.IsSuccessStatusCode)
                    {
                        string statsBody = await stats.Content.ReadAsStringAsync(token);
                        token.ThrowIfCancellationRequested();
                        using var json = JsonDocument.Parse(statsBody);
                        // A service without "filesBy" (older version) only knows photos.
                        var by = json.RootElement.TryGetProperty("filesBy", out var files) ? files : json.RootElement.GetProperty("photosBy");
                        var periods = new[] { "hour", "day", "month", "all" }.ToDictionary(p => p, p => by.GetProperty(p).GetInt64());
                        long all = periods["all"];
                        processed = all == 1 ? "1 file processed with Winky" : $"{all.ToString("N0", CultureInfo.GetCultureInfo("en-US"))} files processed with Winky";
                        if (Files is null || !periods.OrderBy(p => p.Key).SequenceEqual(Files.OrderBy(p => p.Key)))
                        {
                            Files = periods;
                            Changed?.Invoke();
                        }
                    }
                }
                catch (HttpRequestException) { }
                catch (JsonException) { }
                catch (KeyNotFoundException) { }
                catch (InvalidOperationException) { }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { }

                token.ThrowIfCancellationRequested();
                if (Online != online)
                {
                    Online = online;
                    if (Status == status) Changed?.Invoke();
                }
                SetStatus(status, processed);
            } while (await timer.WaitForNextTickAsync(token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    internal static string OnlineText(long count) =>
        count == 1 ? "1 person online now" : $"{count.ToString("N0", CultureInfo.GetCultureInfo("en-US"))} people online now";

    private void SetStatus(string status, string processed)
    {
        if (Status == status && Processed == processed) return;
        Status = status;
        Processed = processed;
        Changed?.Invoke();
    }

    // Base address of the community service, ending with "/". Only HTTPS, or HTTP to this PC for local tests.
    private static Uri? GetServiceUrl()
    {
        string? value = typeof(LivePresence).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => attribute.Key == "WinkyServiceUrl")?.Value;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            !(uri.Scheme == "https" || (uri.Scheme == "http" && uri.IsLoopback)) ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            return null;
        return new Uri(uri.AbsoluteUri.TrimEnd('/') + "/");
    }

    public void Dispose()
    {
        active?.Cancel();
        active?.Dispose();
        active = null;
    }
}
