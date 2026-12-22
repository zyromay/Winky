using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Winky;

// Lossless PNG written on every processor core: the image is cut into bands of rows, each filtered and compressed on its own,
// then joined into one ordinary zlib stream. The system encoder does the same work on a single core.
internal static class PngWriter
{
    private const int BandBytes = 1 << 20;

    // pixels: BGRA, 8 bits per channel. Without alpha the file is 24-bit RGB.
    public static void Write(Stream file, byte[] pixels, int width, int left, int top, int columns, int rows, bool alpha,
        CancellationToken cancellationToken = default)
    {
        int channels = alpha ? 4 : 3, stride = columns * channels;
        int bandRows = Math.Clamp(BandBytes / stride, 1, rows), count = (rows + bandRows - 1) / bandRows;
        var bands = new (byte[] Data, int Length, uint Adler, long Raw)[count];
        Parallel.For(0, count, new ParallelOptions { CancellationToken = cancellationToken }, band =>
        {
            int from = band * bandRows, until = Math.Min(rows, from + bandRows);
            var raw = new byte[(until - from) * (stride + 1)];
            var above = new byte[stride];
            var line = new byte[stride];
            var trial = new byte[stride];
            if (from > 0)
                Read(from - 1, above);
            for (int row = from; row < until; row++)
            {
                Read(row, line);
                Filter(line, above, trial, channels, raw.AsSpan((row - from) * (stride + 1), stride + 1));
                (above, line) = (line, above);
            }
            var packed = new MemoryStream(raw.Length / 2 + 64);
            if (band == 0)
                packed.Write(stackalloc byte[] { 0x78, 0x9C });
            int length;
            using (var deflate = new DeflateStream(packed, CompressionLevel.Optimal, true))
            {
                deflate.Write(raw);
                // Ends the band on a whole byte without closing the stream; what Dispose adds afterwards is left out.
                deflate.Flush();
                length = (int)packed.Length;
            }
            bands[band] = (packed.GetBuffer(), length, Adler(raw), raw.Length);
        });

        file.Write(stackalloc byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10 });
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, columns);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), rows);
        header[8] = 8;
        header[9] = (byte)(alpha ? 6 : 2);
        Chunk(file, "IHDR", header);
        Chunk(file, "sRGB", new byte[] { 0 });
        Chunk(file, "gAMA", new byte[] { 0, 0, 0xB1, 0x8F });
        Chunk(file, "pHYs", new byte[] { 0, 0, 0x0E, 0xC4, 0, 0, 0x0E, 0xC4, 1 }); // 96 dpi
        uint adler = 1;
        foreach (var band in bands)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Chunk(file, "IDAT", band.Data.AsSpan(0, band.Length));
            adler = Join(adler, band.Adler, band.Raw);
        }
        var end = new byte[6] { 3, 0, 0, 0, 0, 0 }; // an empty last block, then the checksum of the whole image
        BinaryPrimitives.WriteUInt32BigEndian(end.AsSpan(2), adler);
        Chunk(file, "IDAT", end);
        Chunk(file, "IEND", default);

        void Read(int row, byte[] to)
        {
            long at = ((long)(top + row) * width + left) * 4;
            for (int x = 0; x < to.Length; x += channels, at += 4)
            {
                to[x] = pixels[at + 2];
                to[x + 1] = pixels[at + 1];
                to[x + 2] = pixels[at];
                if (alpha)
                    to[x + 3] = pixels[at + 3];
            }
        }
    }

    // Tries the five PNG filters on a row and keeps the one with the smallest differences, the usual rule of thumb.
    private static void Filter(byte[] line, byte[] above, byte[] trial, int channels, Span<byte> output)
    {
        long best = long.MaxValue;
        for (int kind = 0; kind < 5; kind++)
        {
            for (int x = 0; x < channels; x++)
                trial[x] = (byte)(line[x] - kind switch { 2 or 4 => above[x], 3 => above[x] >> 1, _ => 0 });
            switch (kind)
            {
                case 0: Array.Copy(line, trial, line.Length); break;
                case 1: for (int x = channels; x < line.Length; x++) trial[x] = (byte)(line[x] - line[x - channels]); break;
                case 2: for (int x = channels; x < line.Length; x++) trial[x] = (byte)(line[x] - above[x]); break;
                case 3: for (int x = channels; x < line.Length; x++) trial[x] = (byte)(line[x] - ((line[x - channels] + above[x]) >> 1)); break;
                default:
                    for (int x = channels; x < line.Length; x++)
                    {
                        int a = line[x - channels], b = above[x], c = above[x - channels];
                        int pa = Math.Abs(b - c), pb = Math.Abs(a - c), pc = Math.Abs(a + b - 2 * c);
                        trial[x] = (byte)(line[x] - (pa <= pb && pa <= pc ? a : pb <= pc ? b : c));
                    }
                    break;
            }
            long sum = 0;
            for (int x = 0; x < trial.Length; x++)
                sum += Math.Abs((int)(sbyte)trial[x]);
            if (sum >= best)
                continue;
            best = sum;
            output[0] = (byte)kind;
            trial.CopyTo(output[1..]);
        }
    }

    private const uint AdlerBase = 65521;

    private static uint Adler(ReadOnlySpan<byte> data)
    {
        uint a = 1, b = 0;
        while (data.Length > 0)
        {
            int part = Math.Min(5552, data.Length); // the longest run that can't overflow
            for (int i = 0; i < part; i++)
                b += a += data[i];
            a %= AdlerBase;
            b %= AdlerBase;
            data = data[part..];
        }
        return b << 16 | a;
    }

    // Checksum of two pieces in a row, from the checksum of each.
    private static uint Join(uint first, uint second, long secondLength)
    {
        ulong a1 = first & 0xFFFF, b1 = first >> 16, a2 = second & 0xFFFF, b2 = second >> 16, length = (ulong)(secondLength % AdlerBase);
        ulong a = (a1 + a2 + AdlerBase - 1) % AdlerBase;
        ulong b = (b1 + b2 + length * (a1 + AdlerBase - 1)) % AdlerBase;
        return (uint)(b << 16 | a);
    }

    private static readonly uint[] CrcTable = MakeCrcTable();

    private static uint[] MakeCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320 ^ c >> 1 : c >> 1;
            table[n] = c;
        }
        return table;
    }

    private static void Chunk(Stream file, string name, ReadOnlySpan<byte> data)
    {
        Span<byte> head = stackalloc byte[8], tail = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(head, data.Length);
        Encoding.ASCII.GetBytes(name, head[4..]);
        file.Write(head);
        file.Write(data);
        uint crc = 0xFFFFFFFF;
        foreach (byte value in head[4..])
            crc = CrcTable[(crc ^ value) & 0xFF] ^ crc >> 8;
        foreach (byte value in data)
            crc = CrcTable[(crc ^ value) & 0xFF] ^ crc >> 8;
        BinaryPrimitives.WriteUInt32BigEndian(tail, crc ^ 0xFFFFFFFF);
        file.Write(tail);
    }
}