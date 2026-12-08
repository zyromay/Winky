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
    private PhotoshopTransfer? offered;

    internal PhotoshopBridge()
    {
        try { Directory.CreateDirectory(folder); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        _ = Task.Run(LoopAsync);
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
                    foreach (string request in Directory.GetFiles(folder, "cutout-*.raw"))
                        await ProcessAsync(request);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (OperationCanceledException) { }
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

        string temp = Path.Combine(AppPaths.Temp, "Photoshop");
        string source = Path.Combine(temp, $"layer-{id}.png");
        string output = Path.Combine(temp, $"layer-{id}-cutout.png");
        string status = Path.Combine(folder, $"cutout-{id}.status");
        try
        {
            if (DateTime.UtcNow - File.GetLastWriteTimeUtc(work) > RequestLifetime)
                return; // The panel has given up on it.
            Directory.CreateDirectory(temp);
            WriteStatus(status, "Reading the layer…");
            var (pixels, width, height) = ReadRequest(work);
            await ImageCodec.Current.WriteAsync(pixels, width, height, true, source, "png", null, stop.Token);
            var cutout = await BackgroundRemover.RemoveAsync(source, false, output,
                new Steps(step => WriteStatus(status, step)), stop.Token);
            WriteStatus(status, "Building the mask…");
            var (result, resultWidth, resultHeight) = WpfImageCodec.ReadBgra(cutout.Output);
            string mask = Path.Combine(folder, $"cutout-{id}.mask");
            string staged = mask + ".tmp";
            Upscaler.Delete(staged);
            PhotoshopTransfer.SaveMask(staged, pixels, width, height, result, resultWidth, resultHeight, 0, 0);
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
            Upscaler.Delete(source);
            Upscaler.Delete(output);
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

        var data = reader.ReadBytes(width * height * components);
        var bgra = new byte[(long)width * height * 4];
        Parallel.For(0, height, y =>
        {
            long from = (long)y * width * components, to = (long)y * width * 4;
            for (int x = 0; x < width; x++, from += components, to += 4)
            {
                bgra[to] = data[from + 2];
                bgra[to + 1] = data[from + 1];
                bgra[to + 2] = data[from];
                bgra[to + 3] = components == 4 ? data[from + 3] : (byte)255;
            }
        });
        return (bgra, width, height);
    }

    // Called after a Remove background in Winky: the panel shows it with a preview and adds it with one click.
    internal void Offer(PhotoshopTransfer transfer)
    {
        if (!PanelOpen || ReferenceEquals(offered, transfer))
            return;
        offered = transfer;
        string name = Path.GetFileName(transfer.Source);
        _ = Task.Run(async () =>
        {
            try
            {
                string payload = await transfer.PrepareAsync();
                string url = payload[(payload.IndexOf('\n') + 1)..];
                var (pixels, width, height) = WpfImageCodec.ReadBgra(transfer.Output);
                double scale = Math.Min(1, (double)PreviewSide / Math.Max(width, height));
                int previewWidth = Math.Max(1, (int)Math.Round(width * scale)), previewHeight = Math.Max(1, (int)Math.Round(height * scale));
                var small = ImageCodec.Current.Resize(pixels, width, height, previewWidth, previewHeight, 4);
                OnChecker(small, previewWidth, previewHeight);
                string preview = Path.Combine(folder, "latest-preview.png");
                await ImageCodec.Current.WriteAsync(small, previewWidth, previewHeight, false, preview + ".tmp", "png", null, stop.Token);
                File.Move(preview + ".tmp", preview, overwrite: true);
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
                Write(Path.Combine(folder, "latest.json"), json);
            }
            catch (Exception error) when (error is ConversionException or IOException or UnauthorizedAccessException
                or NotSupportedException or OutOfMemoryException or OperationCanceledException) { }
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
        try
        {
            File.WriteAllText(path + ".tmp", text);
            File.Move(path + ".tmp", path, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private sealed class Steps(Action<string> report) : IProgress<string>
    {
        public void Report(string value) => report(value);
    }

    public void Dispose()
    {
        stop.Cancel();
        try { File.Delete(Path.Combine(folder, "winky-ready.txt")); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
