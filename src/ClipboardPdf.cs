using System;
using System.Buffers;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace Winky;

// Illustrator on Windows ignores clipboard PNG and flattens the fallback bitmap.
// Supply a single raster with a PDF soft mask, at one point per image pixel.
internal static class ClipboardPdf
{
    private const int MaxPdf14Side = 14400;

    internal static MemoryStream Encode(byte[] bgra, int width, int height)
    {
        int initialCapacity = (int)Math.Clamp((long)width * height / 2, 4096, 16 * 1024 * 1024);
        var pdf = new MemoryStream(initialCapacity);
        var offsets = new long[7];
        void Write(string text) => pdf.Write(Encoding.ASCII.GetBytes(text));
        void Begin(int number)
        {
            offsets[number] = pdf.Position;
            Write($"{number} 0 obj\n");
        }

        // PDF 1.4 limits MediaBox coordinates to 14400 pt; use PDF 1.6 UserUnit for very large upscaled images.
        int maxSide = Math.Max(width, height);
        int userUnit = maxSide > MaxPdf14Side ? (maxSide + MaxPdf14Side - 1) / MaxPdf14Side : 1;
        string boxWidth = userUnit == 1 ? width.ToString(CultureInfo.InvariantCulture)
            : ((double)width / userUnit).ToString("0.####", CultureInfo.InvariantCulture);
        string boxHeight = userUnit == 1 ? height.ToString(CultureInfo.InvariantCulture)
            : ((double)height / userUnit).ToString("0.####", CultureInfo.InvariantCulture);
        string unitEntry = userUnit == 1 ? "" : $"/UserUnit {userUnit} ";

        Write(userUnit == 1 ? "%PDF-1.4\n" : "%PDF-1.6\n");
        Begin(1);
        Write("<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");
        Begin(2);
        Write("<< /Type /Pages /Kids [3 0 R] /Count 1 >>\nendobj\n");
        Begin(3);
        Write($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {boxWidth} {boxHeight}] {unitEntry}" +
            "/Resources << /XObject << /Im 5 0 R >> >> /Contents 4 0 R >>\nendobj\n");
        Begin(4);
        string paint = $"q {boxWidth} 0 0 {boxHeight} 0 0 cm /Im Do Q";
        Write($"<< /Length {paint.Length} >>\nstream\n{paint}\nendstream\nendobj\n");
        WritePlane(false);
        WritePlane(true);
        long xref = pdf.Position;
        Write("xref\n0 7\n0000000000 65535 f \n");
        for (int i = 1; i < offsets.Length; i++)
            Write($"{offsets[i]:D10} 00000 n \n");
        Write($"trailer\n<< /Size 7 /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        pdf.Position = 0;
        return pdf;

        void WritePlane(bool alpha)
        {
            Begin(alpha ? 6 : 5);
            Write($"<< /Type /XObject /Subtype /Image /Width {width} /Height {height} /BitsPerComponent 8 ");
            Write(alpha ? "/ColorSpace /DeviceGray " : "/ColorSpace /DeviceRGB /SMask 6 0 R ");
            Write("/Filter /FlateDecode /Length ");
            long lengthAt = pdf.Position;
            Write("          >>\nstream\n");
            long start = pdf.Position;
            // Batch scanlines into a pooled chunk to avoid branch-per-pixel and thousands of small ZLibStream.Write calls.
            int rowBytes = width * (alpha ? 1 : 3);
            int rowsPerChunk = Math.Max(1, (64 * 1024) / Math.Max(1, rowBytes));
            byte[] chunk = ArrayPool<byte>.Shared.Rent(rowsPerChunk * rowBytes);
            try
            {
                using var z = new ZLibStream(pdf, CompressionLevel.Fastest, leaveOpen: true);
                ReadOnlySpan<byte> src = bgra;
                int y = 0;
                int srcIndex = 0;
                if (alpha)
                {
                    while (y < height)
                    {
                        int rows = Math.Min(rowsPerChunk, height - y);
                        int dst = 0;
                        int count = rows * width;
                        for (int k = 0; k < count; k++, srcIndex += 4)
                            chunk[dst++] = src[srcIndex + 3];
                        z.Write(chunk, 0, dst);
                        y += rows;
                    }
                }
                else
                {
                    while (y < height)
                    {
                        int rows = Math.Min(rowsPerChunk, height - y);
                        int dst = 0;
                        int count = rows * width;
                        for (int k = 0; k < count; k++, srcIndex += 4)
                        {
                            chunk[dst++] = src[srcIndex + 2];
                            chunk[dst++] = src[srcIndex + 1];
                            chunk[dst++] = src[srcIndex];
                        }
                        z.Write(chunk, 0, dst);
                        y += rows;
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(chunk);
            }
            long end = pdf.Position;
            pdf.Position = lengthAt;
            Write($"{end - start}");
            pdf.Position = end;
            Write("\nendstream\nendobj\n");
        }
    }
}
