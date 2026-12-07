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

// Anonymous community numbers, only with the user's consent: the live count of running copies and,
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
    private readonly string sessionId = Guid.NewGuid().ToString("N");
    private readonly object pendingLock = new();
    private readonly List<(string Tool, string Kind, int Count)> pending = new();
    private CancellationTokenSource? active;
    internal static LivePresence? Shared { get; private set; }
    internal bool IsConfigured => service is not null;
    internal string Status { get; private set; } = "";
    internal string Processed { get; private set; } = "";
    // Copies online right now, null when unknown (sharing off, no answer yet).
    internal int? Online { get; private set; }
    // How often the numbers refresh; only demos and tests shorten it.
    internal static TimeSpan RefreshInterval = TimeSpan.FromSeconds(30);
    // Photos processed by everyone who shares, by period: "hour", "day", "month", "all". Null until the first answer.
    internal IReadOnlyDictionary<string, long>? Photos { get; private set; }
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
            lock (pendingLock) pending.Clear();
            Photos = null;
            Online = null;
            SetStatus("Sharing is off.", "");
            return;
        }

        active = new CancellationTokenSource();
        SetStatus("Connecting…", "");
        _ = RefreshAsync(active.Token);
    }

    // One processed file. Dropped when sharing is off, so nothing is queued without consent.
    internal static void Record(string tool, string kind)
    {
        var shared = Shared;
        if (shared?.active is not { } token || shared.service is null)
            return;
        _ = shared.SendAsync(new[] { (tool, kind, 1) }, token.Token);
    }

    private async Task SendAsync(IEnumerable<(string Tool, string Kind, int Count)> events, CancellationToken token)
    {
        foreach (var item in events)
        {
            bool sent = false;
            try
            {
                string json = JsonSerializer.Serialize(new { tool = item.Tool, kind = item.Kind, count = item.Count });
                using var content = new StringContent(json, Encoding.UTF8, "application/json");
                using var response = await Http.PostAsync(new Uri(service!, "events"), content, token);
                sent = response.IsSuccessStatusCode || (int)response.StatusCode == 400; // 400: never retry a refused event
            }
            catch (HttpRequestException) { }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            catch (OperationCanceledException) { return; }
            if (!sent)
                Requeue(item);
        }
    }

    // A failed event waits for the next heartbeat, merged with others of the same kind and bounded in size.
    private void Requeue((string Tool, string Kind, int Count) item)
    {
        lock (pendingLock)
        {
            int index = pending.FindIndex(p => p.Tool == item.Tool && p.Kind == item.Kind && p.Count + item.Count <= 50);
            if (index >= 0)
                pending[index] = (item.Tool, item.Kind, pending[index].Count + item.Count);
            else if (pending.Count < MaxPending)
                pending.Add(item);
        }
    }

    private async Task RefreshAsync(CancellationToken token)
    {
        var session = new Uri(service!, $"presence/{sessionId}");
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
                    if (response.IsSuccessStatusCode &&
                        int.TryParse(await response.Content.ReadAsStringAsync(token), NumberStyles.None,
                            CultureInfo.InvariantCulture, out int count) && count > 0)
                    {
                        status = OnlineText(count);
                        online = count;
                    }

                    (string, string, int)[] retry;
                    lock (pendingLock) { retry = pending.ToArray(); pending.Clear(); }
                    if (retry.Length > 0)
                        await SendAsync(retry, token);

                    using var stats = await Http.GetAsync(new Uri(service!, "stats"), token);
                    if (stats.IsSuccessStatusCode)
                    {
                        using var json = JsonDocument.Parse(await stats.Content.ReadAsStringAsync(token));
                        long photos = json.RootElement.GetProperty("photos").GetInt64();
                        processed = photos == 1 ? "1 photo processed with Winky" : $"{photos:N0} photos processed with Winky";
                        var by = json.RootElement.GetProperty("photosBy");
                        var periods = new[] { "hour", "day", "month", "all" }.ToDictionary(p => p, p => by.GetProperty(p).GetInt64());
                        if (Photos is null || !periods.OrderBy(p => p.Key).SequenceEqual(Photos.OrderBy(p => p.Key)))
                        {
                            Photos = periods;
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
