using System;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace Winky;

// Second channel with the Winky plugin for Photoshop (2.1+), in the folder PhotoshopShortcut already shares with it.
// Only active while the panel is open (its ready-paste.txt heartbeat is fresh):
// - winky-ready.txt every 2 s, so the panel can say Winky is running;
// - "Remove background" from the panel: the plugin writes the active layer as cutout-<id>.raw ("WKYR", width,
//   height, components, then 8-bit RGB(A) rows). Winky answers with cutout-<id>.status (current step), then
//   cutout-<id>.mask (the mask.bin format: width, height, one byte per pixel) or cutout-<id>.error (a message);
// - after a Remove background in Winky, latest.json and latest-preview.png let the panel add it with one click.
internal sealed class PhotoshopBridge : IDisposable
{
    private const uint RequestMagic = 0x52594B57; // "WKYR"
    private static readonly TimeSpan RequestLifetime = TimeSpan.FromMinutes(2);
    private const int PreviewSide = 240;
    private readonly string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        AppPaths.Name, "PhotoshopShortcut");
    private readonly string version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0";
    private readonly CancellationTokenSource stop = new();
    private long lastBeat; // Environment.TickCount64 is well past 2 s after boot, so 0 means "never".
    private readonly object offerSync = new();
    private PhotoshopTransfer? offered;
    private int offerGeneration;
    private Task? activeJob;
    private Task? loopTask;

    internal PhotoshopBridge()
    {
        try { Directory.CreateDirectory(folder); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        loopTask = Task.Run(LoopAsync);
    }

    internal bool PanelOpen
    {
        get
        {
            try
            {
                var age = DateTime.UtcNow - File.GetLastWriteTimeUtc(Path.Combine(folder, "ready-paste.txt"));
                return age >= TimeSpan.FromSeconds(-2) && age < TimeSpan.FromSeconds(4);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
        }
    }

    private async Task LoopAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(400));
        try
        {
            while (await timer.WaitForNextTickAsync(stop.Token))
            {
                try
                {
                    if (!PanelOpen)
                        continue;
                    long now = Environment.TickCount64;
                    if (now - lastBeat >= 2000)
                    {
                        File.WriteAllText(Path.Combine(folder, "winky-ready.txt"), version);
                        lastBeat = now;
                    }
                    // Run cutout work on a separate serialized task so the heartbeat keeps firing every 2 s.
                    if (activeJob is null || activeJob.IsCompleted)
                    {
                        string[] requests = Directory.GetFiles(folder, "cutout-*.raw");
                        if (requests.Length > 0)
                            activeJob = ProcessQueueAsync(requests);
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task ProcessQueueAsync(string[] requests)
    {
        foreach (string request in requests)
        {
            if (stop.IsCancellationRequested)
                return;
            await ProcessAsync(request);
        }
    }

    private async Task ProcessAsync(string request)
    {
        string id = Path.GetFileNameWithoutExtension(request)["cutout-".Length..];
        if (id.Length != 32 || !Guid.TryParseExact(id, "N", out _))
        {
            Upscaler.Delete(request);
            return;
        }
        // Claimed with a rename, so a request is never processed twice.
        string work = Path.Combine(folder, $"cutout-{id}.work");
        try { File.Move(request, work, overwrite: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return; }

        string status = Path.Combine(folder, $"cutout-{id}.status");
        string mask = Path.Combine(folder, $"cutout-{id}.mask");
        string staged = mask + ".tmp";
        try
        {
            if (DateTime.UtcNow - File.GetLastWriteTimeUtc(work) > RequestLifetime)
                return; // The panel has given up on it.
            WriteStatus(status, "Reading the layer…");
            var (pixels, width, height) = ReadRequest(work);
            var alpha = await BackgroundRemover.RemoveMaskAsync(pixels, width, height,
                new Steps(step => WriteStatus(status, step)), stop.Token);
            WriteStatus(status, "Building the mask…");
            Upscaler.Delete(staged);
            PhotoshopTransfer.SaveMaskFromAlpha(staged, pixels, alpha, width, height);
            File.Move(staged, mask, overwrite: true);
            Application.Current?.Dispatcher.BeginInvoke(() => LivePresence.Record("background", "photo"));
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (error is not ConversionException)
                App.LogError(error);
            Write(Path.Combine(folder, $"cutout-{id}.error"), error is ConversionException ? error.Message
                : error is OutOfMemoryException ? "Not enough memory. Try a smaller layer." : "Background removal failed.");
        }
        finally
        {
            Upscaler.Delete(work);
            Upscaler.Delete(staged);
            Upscaler.Delete(status);
        }
    }

    private static (byte[] Pixels, int Width, int Height) ReadRequest(string path)
    {
        using var stream = File.OpenRead(path);
        using var reader = new BinaryReader(stream);
        if (stream.Length < 16 || reader.ReadUInt32() != RequestMagic)
            throw new ConversionException("Photoshop sent an unreadable layer. Try again.");
        int width = reader.ReadInt32(), height = reader.ReadInt32(), components = reader.ReadInt32();
        if (width <= 0 || height <= 0 || components is not (3 or 4))
            throw new ConversionException("Photoshop sent an unreadable layer. Try again.");
        if (!BackgroundRemover.Fits(new PixelSize(width, height)))
            throw new ConversionException("This layer is too large (over 50 MP).");
        if (stream.Length != 16 + (long)width * height * components)
            throw new ConversionException("Photoshop sent an incomplete layer. Try again.");

        if (components == 4)
        {
            // Convert RGBA → BGRA in place to avoid allocating a second 200 MB buffer.
            var bgra = new byte[(long)width * height * 4];
            stream.ReadExactly(bgra);
            Parallel.For(0, height, y =>
            {
                long row = (long)y * width * 4;
                for (int x = 0; x < width; x++, row += 4)
                    (bgra[row], bgra[row + 2]) = (bgra[row + 2], bgra[row]);
            });
            return (bgra, width, height);
        }
        else
        {
            // Read RGB in row chunks directly into the BGRA buffer.
            var bgra = new byte[(long)width * height * 4];
            int rowRgbBytes = width * 3;
            int chunkRows = Math.Max(1, (256 * 1024) / Math.Max(1, rowRgbBytes));
            var chunk = new byte[chunkRows * rowRgbBytes];
            int y = 0;
            while (y < height)
            {
                int rows = Math.Min(chunkRows, height - y);
                int bytes = rows * rowRgbBytes;
                stream.ReadExactly(chunk.AsSpan(0, bytes));
                int startY = y;
                Parallel.For(0, rows, ry =>
                {
                    int from = ry * rowRgbBytes;
                    long to = (long)(startY + ry) * width * 4;
                    for (int x = 0; x < width; x++, from += 3, to += 4)
                    {
                        bgra[to] = chunk[from + 2];
                        bgra[to + 1] = chunk[from + 1];
                        bgra[to + 2] = chunk[from];
                        bgra[to + 3] = 255;
                    }
                });
                y += rows;
            }
            return (bgra, width, height);
        }
    }

    // Called after a Remove background in Winky: the panel shows it with a preview and adds it with one click.
    internal void Offer(PhotoshopTransfer transfer)
    {
        int generation;
        lock (offerSync)
        {
            if (!PanelOpen || ReferenceEquals(offered, transfer))
                return;
            generation = ++offerGeneration;
        }
        string name = Path.GetFileName(transfer.Source);
        _ = Task.Run(async () =>
        {
            string preview = Path.Combine(folder, "latest-preview.png");
            string previewTemp = Path.Combine(folder, $"latest-preview-{Guid.NewGuid():N}.tmp");
            try
            {
                CancellationToken token;
                try { token = stop.Token; }
                catch (ObjectDisposedException) { return; }

                string payload = await transfer.PrepareAsync();
                if (generation != Volatile.Read(ref offerGeneration))
                    return;
                string url = payload[(payload.IndexOf('\n') + 1)..];
                var (pixels, width, height) = WpfImageCodec.ReadBgra(transfer.Output);
                double scale = Math.Min(1, (double)PreviewSide / Math.Max(width, height));
                int previewWidth = Math.Max(1, (int)Math.Round(width * scale)), previewHeight = Math.Max(1, (int)Math.Round(height * scale));
                var small = ImageCodec.Current.Resize(pixels, width, height, previewWidth, previewHeight, 4);
                OnChecker(small, previewWidth, previewHeight);
                await ImageCodec.Current.WriteAsync(small, previewWidth, previewHeight, false, previewTemp, "png", null, token);
                // The panel adds the whole photo (with the mask), so it shows the photo's size, not the cutout's.
                var photo = new byte[24];
                using (var stream = File.OpenRead(Path.Combine(new Uri(url).LocalPath, "photo.png")))
                    stream.ReadExactly(photo);
                string json = JsonSerializer.Serialize(new
                {
                    name,
                    width = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(photo.AsSpan(16)),
                    height = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(photo.AsSpan(20)),
                    time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    transfer = url
                });
                lock (offerSync)
                {
                    if (generation != offerGeneration)
                        return;
                    File.Move(previewTemp, preview, overwrite: true);
                    Write(Path.Combine(folder, "latest.json"), json);
                    offered = transfer;
                }
            }
            catch (Exception error) when (error is ConversionException or IOException or UnauthorizedAccessException
                or NotSupportedException or OutOfMemoryException or OperationCanceledException or ObjectDisposedException) { }
            finally
            {
                Upscaler.Delete(previewTemp);
            }
        });
    }

    // The panel can't draw a checkerboard behind an image, so the preview carries it.
    private static void OnChecker(byte[] pixels, int width, int height)
    {
        for (int y = 0; y < height; y++)
            for (int x = 0, i = y * width * 4; x < width; x++, i += 4)
            {
                int back = ((x / 8 + y / 8) & 1) == 0 ? 236 : 204;
                int alpha = pixels[i + 3];
                for (int c = 0; c < 3; c++)
                    pixels[i + c] = (byte)((pixels[i + c] * alpha + back * (255 - alpha) + 127) / 255);
                pixels[i + 3] = 255;
            }
    }

    private static void WriteStatus(string path, string text) => Write(path, text);

    private static void Write(string path, string text)
    {
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, text);
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        finally
        {
            Upscaler.Delete(temp);
        }
    }

    private sealed class Steps(Action<string> report) : IProgress<string>
    {
        public void Report(string value) => report(value);
    }

    public void Dispose()
    {
        try { stop.Cancel(); }
        catch (ObjectDisposedException) { }
        try { loopTask?.Wait(500); }
        catch (Exception) { }
        stop.Dispose();
        try { File.Delete(Path.Combine(folder, "winky-ready.txt")); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
