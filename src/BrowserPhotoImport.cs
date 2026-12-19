using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;
using IDataObject = System.Windows.IDataObject;

namespace Winky;

internal sealed record BrowserPhotoImport(Uri? Address, BitmapSource? Bitmap, byte[]? FileContents = null)
{
    private const string VirtualFileDescriptor = "FileGroupDescriptorW";
    private const string VirtualFileContents = "FileContents";
    private static readonly string ImportFolder = Path.Combine(AppPaths.Temp, "Importazioni");
    internal static bool IsImportedFile(string file) =>
        Path.GetFullPath(file).StartsWith(ImportFolder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private const int MaxBytes = 64 * 1024 * 1024;
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = true,
        MaxAutomaticRedirections = 4,
        UseCookies = false,
        UseProxy = false,
        ConnectCallback = ConnectPublicAsync
    });
    private static readonly Regex ImageSource = new(
        """<img\b[^>]*?\s+src\s*=\s*(?:"([^"]+)"|'([^']+)'|([^\s>]+))""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static bool MayContainPhoto(IDataObject data) =>
        data.GetDataPresent(DataFormats.Bitmap) || data.GetDataPresent(DataFormats.Html)
        || data.GetDataPresent("text/html", false) || data.GetDataPresent("text/uri-list", false)
        || data.GetDataPresent("UniformResourceLocatorW") || data.GetDataPresent(DataFormats.UnicodeText)
        || data.GetDataPresent(VirtualFileDescriptor, false) || data.GetDataPresent(VirtualFileContents, false);

    internal static BrowserPhotoImport? Read(IDataObject data, bool allowBareUrl)
    {
        if (ReadVirtualFile(data) is byte[] contents && ImageExtension(contents) is not null)
            return new BrowserPhotoImport(null, null, contents);

        if (data.GetData(DataFormats.Bitmap) is BitmapSource bitmap)
        {
            if ((long)bitmap.PixelWidth * bitmap.PixelHeight > 50_000_000)
                throw new InvalidDataException("The copied image exceeds 50 megapixels.");
            // Decoded frames keep their decoder on the UI thread, even when frozen.
            // Copy just their pixels before the background PNG encoder reads them.
            if (bitmap is BitmapFrame)
                bitmap = new WriteableBitmap(bitmap);
            if (!bitmap.IsFrozen)
                bitmap = (BitmapSource)bitmap.GetAsFrozen();
            return new BrowserPhotoImport(null, bitmap);
        }

        string? html = ReadText(data.GetData(DataFormats.Html), Encoding.UTF8, 1_000_000)
            ?? ReadText(data.GetData("text/html"), Encoding.UTF8, 1_000_000);
        if (html is not null)
        {
            foreach (Match match in ImageSource.Matches(html))
            {
                string address = match.Groups[1].Success ? match.Groups[1].Value
                    : match.Groups[2].Success ? match.Groups[2].Value : match.Groups[3].Value;
                if (ReadAddress(WebUtility.HtmlDecode(address), isImageSource: true) is { } image)
                    return image;
            }
        }

        return ReadAddress(ReadText(data.GetData("UniformResourceLocatorW"), Encoding.Unicode, 32_000), allowBareUrl)
            ?? ReadAddress(ReadText(data.GetData("UniformResourceLocator"), Encoding.UTF8, 32_000), allowBareUrl)
            ?? ReadUriList(ReadText(data.GetData("text/uri-list"), Encoding.UTF8, 32_000), allowBareUrl)
            ?? ReadAddress(data.GetData(DataFormats.UnicodeText) as string, allowBareUrl);
    }

    private static BrowserPhotoImport? ReadUriList(string? text, bool allowBareUrl)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        foreach (string rawLine in text.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line[0] == '#')
                continue;
            if (ReadAddress(line, allowBareUrl) is { } found)
                return found;
        }
        return null;
    }

    private static string? ReadText(object? value, Encoding encoding, int limit) => value switch
    {
        string text when text.Length <= limit => text.TrimEnd('\0'),
        MemoryStream stream when stream.Length <= limit => encoding.GetString(stream.ToArray()).TrimEnd('\0'),
        _ => null
    };

    private static byte[]? ReadVirtualFile(IDataObject data)
    {
        if (!data.GetDataPresent(VirtualFileDescriptor, false) && !data.GetDataPresent(VirtualFileContents, false))
            return null;

        if (data is System.Runtime.InteropServices.ComTypes.IDataObject native)
        {
            // Chromium exposes the first virtual file at index 0. WPF's GetData uses index -1.
            var format = new FORMATETC
            {
                cfFormat = unchecked((short)DataFormats.GetDataFormat(VirtualFileContents).Id),
                dwAspect = DVASPECT.DVASPECT_CONTENT,
                lindex = 0,
                tymed = TYMED.TYMED_HGLOBAL | TYMED.TYMED_ISTREAM
            };
            try
            {
                if (native.QueryGetData(ref format) == 0)
                {
                    native.GetData(ref format, out var medium);
                    try
                    {
                        return medium.tymed switch
                        {
                            TYMED.TYMED_HGLOBAL => ReadGlobalBytes(medium.unionmember),
                            TYMED.TYMED_ISTREAM => ReadComStream(medium.unionmember),
                            _ => null
                        };
                    }
                    finally
                    {
                        ReleaseStgMedium(ref medium);
                    }
                }
            }
            catch (COMException)
            {
                // A browser may publish a descriptor without providing the bytes.
            }
        }

        return data.GetData(VirtualFileContents, false) switch
        {
            byte[] bytes when bytes.Length <= MaxBytes => bytes,
            MemoryStream stream when stream.Length <= MaxBytes => stream.ToArray(),
            _ => null
        };
    }

    private static byte[]? ReadGlobalBytes(IntPtr handle)
    {
        ulong length = GlobalSize(handle).ToUInt64();
        if (length == 0 || length > MaxBytes)
            return null;

        var pointer = GlobalLock(handle);
        if (pointer == IntPtr.Zero)
            return null;
        try
        {
            var bytes = new byte[(int)length];
            Marshal.Copy(pointer, bytes, 0, bytes.Length);
            return bytes;
        }
        finally
        {
            GlobalUnlock(handle);
        }
    }

    private static byte[]? ReadComStream(IntPtr pointer)
    {
        if (pointer == IntPtr.Zero)
            return null;
        var stream = (IStream)Marshal.GetObjectForIUnknown(pointer);
        try
        {
            int capacity = 0;
            try
            {
                stream.Stat(out var stat, 1);
                if (stat.cbSize > MaxBytes)
                    return null;
                if (stat.cbSize > 0)
                    capacity = (int)stat.cbSize;
            }
            catch (COMException) { }

            try { stream.Seek(0, 0, IntPtr.Zero); }
            catch (COMException) { }

            using var buffer = new MemoryStream(capacity);
            var chunk = new byte[64 * 1024];
            var count = Marshal.AllocHGlobal(sizeof(int));
            try
            {
                while (true)
                {
                    Marshal.WriteInt32(count, 0);
                    stream.Read(chunk, chunk.Length, count);
                    int read = Marshal.ReadInt32(count);
                    if (read <= 0)
                        break;
                    if (buffer.Length + read > MaxBytes)
                        return null;
                    buffer.Write(chunk, 0, read);
                }
                return buffer.Length > 0 ? buffer.ToArray() : null;
            }
            finally
            {
                Marshal.FreeHGlobal(count);
            }
        }
        finally
        {
            Marshal.ReleaseComObject(stream);
        }
    }

    [DllImport("ole32.dll")]
    private static extern void ReleaseStgMedium(ref STGMEDIUM medium);

    [DllImport("kernel32.dll")]
    private static extern UIntPtr GlobalSize(IntPtr memory);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalLock(IntPtr memory);

    [DllImport("kernel32.dll")]
    private static extern bool GlobalUnlock(IntPtr memory);

    private static BrowserPhotoImport? ReadAddress(string? text, bool isImageSource = false)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        text = text.Trim();
        if (text.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
        {
            int comma = text.IndexOf(',');
            if (comma is < 0 or > 100 || !text.AsSpan(0, comma).EndsWith(";base64", StringComparison.OrdinalIgnoreCase)
                || text.Length > 4_000_000)
                return null;

            try
            {
                var image = Convert.FromBase64String(text[(comma + 1)..]);
                return ImageExtension(image) is not null ? new BrowserPhotoImport(null, null, image) : null;
            }
            catch (FormatException)
            {
                return null;
            }
        }

        if (!TryWebAddress(text, out var address))
            return null;

        var host = address.IdnHost;
        string? wrappedImage = null;
        if ((host is "www.google.com" or "www.google.it" or "images.google.com") && address.AbsolutePath == "/imgres")
            wrappedImage = QueryValue(address, "imgurl");
        else if ((host is "www.bing.com" or "bing.com") && address.AbsolutePath.StartsWith("/images/", StringComparison.Ordinal))
            wrappedImage = QueryValue(address, "mediaurl");
        if (wrappedImage is not null && TryWebAddress(wrappedImage, out var original))
            return new BrowserPhotoImport(original, null);

        bool imageHost = host is "lh3.googleusercontent.com" or "lh4.googleusercontent.com"
            or "lh5.googleusercontent.com" or "lh3.google.com" or "images.bing.com" or "th.bing.com"
            || host.EndsWith(".mm.bing.net", StringComparison.Ordinal)
            || host.EndsWith(".gstatic.com", StringComparison.Ordinal) && host.StartsWith("encrypted-tbn", StringComparison.Ordinal);
        bool imagePath = Path.GetExtension(address.AbsolutePath).ToLowerInvariant() is
            ".jpg" or ".jpeg" or ".png" or ".webp" or ".gif" or ".avif" or ".bmp" or ".tiff";
        return isImageSource || imageHost || imagePath ? new BrowserPhotoImport(address, null) : null;
    }

    private static bool TryWebAddress(string value, out Uri address)
    {
        address = null!;
        if (value.Length > 32_000 || !Uri.TryCreate(value, UriKind.Absolute, out var url)
            || url.Scheme is not ("http" or "https") || !url.IsDefaultPort || url.UserInfo.Length != 0
            || url.IsLoopback || url.HostNameType != UriHostNameType.Dns || !url.IdnHost.Contains('.'))
            return false;
        address = url;
        return true;
    }

    private static string? QueryValue(Uri address, string name)
    {
        foreach (var item in address.Query.TrimStart('?').Split('&'))
        {
            int separator = item.IndexOf('=');
            if (separator > 0 && item[..separator].Equals(name, StringComparison.OrdinalIgnoreCase))
                return WebUtility.UrlDecode(item[(separator + 1)..]);
        }
        return null;
    }

    private static async ValueTask<Stream> ConnectPublicAsync(SocketsHttpConnectionContext context, CancellationToken token)
    {
        var endpoint = context.DnsEndPoint;
        if (endpoint.Port is not (80 or 443))
            throw new HttpRequestException("The image URL uses an invalid port.");

        foreach (var address in await Dns.GetHostAddressesAsync(endpoint.Host, token).ConfigureAwait(false))
        {
            if (!IsPublicAddress(address))
                continue;
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, endpoint.Port), token).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException)
            {
                socket.Dispose();
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        throw new HttpRequestException("The public image address is unreachable.");
    }

    private static bool IsPublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        var bytes = address.GetAddressBytes();

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            return (bytes[0] & 0xE0) == 0x20 && !(bytes[0] == 0x20 && bytes[1] == 0x02);
        return bytes[0] is not (0 or 10 or 127) && bytes[0] < 224
            && !(bytes[0] == 169 && bytes[1] == 254)
            && !(bytes[0] == 172 && bytes[1] is >= 16 and <= 31)
            && !(bytes[0] == 192 && bytes[1] == 168)
            && !(bytes[0] == 100 && bytes[1] is >= 64 and <= 127);
    }

    internal async Task<string> SaveAsync(CancellationToken token)
    {
        ReadOnlyMemory<byte> payload;
        MemoryStream? ownedBuffer = null;
        string extension;
        try
        {
            if (FileContents is { } contents)
            {
                payload = contents;
                extension = ImageExtension(contents) ?? throw new InvalidDataException("The browser did not provide a readable image.");
            }
            else if (Bitmap is { } bitmap)
            {
                ownedBuffer = await Converter.OnSta(() =>
                {
                    token.ThrowIfCancellationRequested();
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(bitmap));
                    var buffer = new MemoryStream();
                    encoder.Save(buffer);
                    return buffer;
                }).ConfigureAwait(false);
                payload = ownedBuffer.TryGetBuffer(out var seg) ? seg : ownedBuffer.ToArray();
                extension = "png";
            }
            else
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(20));
                using var response = await Client.GetAsync(Address, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentType?.MediaType is "text/html" or "application/xhtml+xml")
                    throw new InvalidDataException("You dragged the page. Drag the image itself, or copy it and press Ctrl + V.");
                long? contentLength = response.Content.Headers.ContentLength;
                if (contentLength > MaxBytes)
                    throw new InvalidDataException("The online image exceeds 64 MB.");

                await using var input = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                int initialCapacity = contentLength is > 0 and <= MaxBytes ? (int)contentLength.Value : 0;
                ownedBuffer = new MemoryStream(initialCapacity);
                var chunk = new byte[64 * 1024];
                int read;
                while ((read = await input.ReadAsync(chunk, timeout.Token).ConfigureAwait(false)) != 0)
                {
                    if (ownedBuffer.Length + read > MaxBytes)
                        throw new InvalidDataException("The online image exceeds 64 MB.");
                    ownedBuffer.Write(chunk, 0, read);
                }
                payload = ownedBuffer.TryGetBuffer(out var seg) ? seg : ownedBuffer.ToArray();
                extension = ImageExtension(payload.Span) ?? throw new InvalidDataException("The browser did not provide a readable image.");
            }

            token.ThrowIfCancellationRequested();
            Directory.CreateDirectory(ImportFolder);
            RemoveExpiredImports();
            string folder = Path.Combine(ImportFolder, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            string file = Path.Combine(folder, $"{(Bitmap is not null ? "Clipboard image" : "Imported image")}.{extension}");
            try
            {
                await using (var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true))
                    await output.WriteAsync(payload, token).ConfigureAwait(false);
                return file;
            }
            catch
            {
                try { File.Delete(file); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                try { Directory.Delete(folder); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                throw;
            }
        }
        finally
        {
            ownedBuffer?.Dispose();
        }
    }

    private static void RemoveExpiredImports()
    {
        try
        {
            foreach (var old in new DirectoryInfo(ImportFolder).EnumerateDirectories())
            {
                if (!Guid.TryParseExact(old.Name, "N", out _) ||
                    (old.Attributes & FileAttributes.ReparsePoint) != 0 ||
                    old.LastWriteTimeUtc >= DateTime.UtcNow.AddDays(-1))
                    continue;
                try
                {
                    foreach (var file in old.EnumerateFiles())
                        file.Delete();
                    old.Delete();
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static string? ImageExtension(ReadOnlySpan<byte> image)
    {
        if (image.StartsWith(new byte[] { 0xff, 0xd8, 0xff })) return "jpg";
        if (image.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) return "png";
        if (image.StartsWith("GIF87a"u8) || image.StartsWith("GIF89a"u8)) return "gif";
        if (image.Length >= 12 && image.StartsWith("RIFF"u8) && image[8..].StartsWith("WEBP"u8)) return "webp";
        if (image.Length >= 12 && (image[4..12].SequenceEqual("ftypavif"u8) || image[4..12].SequenceEqual("ftypavis"u8))) return "avif";
        if (image.StartsWith("BM"u8)) return "bmp";
        if (image.StartsWith("II*\0"u8) || image.StartsWith("MM\0*"u8)) return "tiff";
        return null;
    }
}
