using System;
using System.IO;
using System.Runtime.InteropServices;

// Windows Compression API. Only large DLLs are buffered, one at a time.
// The build script compiles this same source with Windows PowerShell.
namespace WinkySetup
{
    public static class PackedLibrary
    {
        private const int Lzms = 5;
        [DllImport("cabinet.dll")] static extern bool CreateCompressor(int algorithm, IntPtr allocator, out IntPtr handle);
        [DllImport("cabinet.dll")] static extern bool CreateDecompressor(int algorithm, IntPtr allocator, out IntPtr handle);
        [DllImport("cabinet.dll")] static extern bool Compress(IntPtr handle, byte[] input, IntPtr size, byte[] output, IntPtr capacity, out IntPtr written);
        [DllImport("cabinet.dll")] static extern bool Decompress(IntPtr handle, byte[] input, IntPtr size, byte[] output, IntPtr capacity, out IntPtr written);
        [DllImport("cabinet.dll")] static extern bool CloseCompressor(IntPtr handle);
        [DllImport("cabinet.dll")] static extern bool CloseDecompressor(IntPtr handle);

        public static void Pack(string path, Stream target)
        {
            byte[] data = File.ReadAllBytes(path);
            byte[] buffer = new byte[data.Length * 2];
            IntPtr handle, written;
            if (!CreateCompressor(Lzms, IntPtr.Zero, out handle)) throw new IOException("Cannot initialize compression.");
            try
            {
                if (!Compress(handle, data, (IntPtr)data.Length, buffer, (IntPtr)buffer.Length, out written))
                    throw new IOException("Cannot pack " + path);
                target.Write(BitConverter.GetBytes(data.Length), 0, 4);
                target.Write(buffer, 0, written.ToInt32());
            }
            finally { CloseCompressor(handle); }
        }

        public static void Extract(Stream source, string path)
        {
            using (var reader = new BinaryReader(source))
            {
                int length = reader.ReadInt32();
                if (length <= 0 || length > 128 * 1024 * 1024) throw new InvalidDataException();
                byte[] data;
                using (var memory = new MemoryStream())
                {
                    source.CopyTo(memory);
                    data = memory.ToArray();
                }
                byte[] buffer = new byte[length];
                IntPtr handle, written;
                if (!CreateDecompressor(Lzms, IntPtr.Zero, out handle)) throw new IOException("Cannot initialize decompression.");
                try
                {
                    if (!Decompress(handle, data, (IntPtr)data.Length, buffer, (IntPtr)length, out written) || written.ToInt32() != length)
                        throw new InvalidDataException("A packed library is damaged.");
                    File.WriteAllBytes(path, buffer);
                }
                finally { CloseDecompressor(handle); }
            }
        }
    }
}
