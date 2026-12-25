using System;
using System.IO;
using System.Text;

namespace Winky;

// What the upscaling models must answer for UpscaleBackend.BuildTestTile, computed in advance on the CPU in 32 bit:
// one output byte every Step, per model and tile size. Lets a new PC trust our GPU engine after a single tile.
// Written by the test bench (Write); tied to the size of the model files, so it can't outlive the models it belongs to.
internal static class UpscaleReference
{
    internal const string FileName = "upscale-check.bin";
    private const int Step = 61;
    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("WKUC1");

    private static long ModelBytes(UpscaleModel model) =>
        new FileInfo(AiSession.ModelPath(model == UpscaleModel.Fast ? Upscaler.FastModelFile32 : Upscaler.DetailedModelFile32)).Length;

    internal static byte[]? Read(UpscaleModel model, int tile)
    {
        try
        {
            using var reader = new BinaryReader(File.OpenRead(AiSession.ModelPath(FileName)));
            if (!reader.ReadBytes(Magic.Length).AsSpan().SequenceEqual(Magic))
                return null;
            for (int left = reader.ReadInt32(); left > 0; left--)
            {
                int kind = reader.ReadInt32(), size = reader.ReadInt32();
                long bytes = reader.ReadInt64();
                var samples = reader.ReadBytes(reader.ReadInt32());
                if (kind == (int)model && size == tile)
                    return bytes == ModelBytes(model) ? samples : null;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return null;
    }

    internal static byte[] Sample(byte[] output)
    {
        var samples = new byte[(output.Length + Step - 1) / Step];
        for (int i = 0; i < samples.Length; i++)
            samples[i] = output[i * Step];
        return samples;
    }

    internal static bool Matches(byte[] expected, byte[] output) => UpscaleBackend.OutputsMatch(expected, Sample(output));

    internal static void Write(string path, params (UpscaleModel Model, int Tile, byte[] Output)[] entries)
    {
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write(Magic);
        writer.Write(entries.Length);
        foreach (var (model, tile, output) in entries)
        {
            var samples = Sample(output);
            writer.Write((int)model);
            writer.Write(tile);
            writer.Write(ModelBytes(model));
            writer.Write(samples.Length);
            writer.Write(samples);
        }
    }
}