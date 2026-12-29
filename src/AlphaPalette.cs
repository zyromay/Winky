using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Winky;

// Compress, PNG Medium and Low: a palette whose colors also carry their own opacity, for photos with soft edges.
// Colors are compared premultiplied (as they look on a background), so nearly invisible pixels don't waste the palette.
internal static class AlphaPalette
{
    // True when the photo has pixels that are neither fully visible nor fully transparent.
    public static bool HasSoftAlpha(byte[] pixels)
    {
        for (int index = 3; index < pixels.Length; index += 4)
            if (pixels[index] is not (0 or 255))
                return true;
        return false;
    }

    private struct Tone
    {
        public float B, G, R, A, Weight;
        public readonly float this[int channel] => channel switch { 0 => B, 1 => G, 2 => R, _ => A };
    }

    public static void WritePng(byte[] pixels, int width, int height, double dpiX, double dpiY, int colors, string path,
        CancellationToken cancellationToken)
    {
        // The first color is always "nothing": empty areas never depend on what the others turn out to be.
        var tones = Histogram(pixels).Where(tone => tone.A > 0).ToArray();
        cancellationToken.ThrowIfCancellationRequested();
        var palette = Refine(tones, Split(tones, colors - 1), cancellationToken).Prepend(default).ToArray();
        cancellationToken.ThrowIfCancellationRequested();
        var indexes = Map(pixels, width, height, palette, cancellationToken);

        var entries = palette.Select(tone =>
        {
            float alpha = Math.Clamp(tone.A, 0, 255);
            byte Channel(float value) => alpha < 0.5f ? (byte)0 : (byte)Math.Clamp(value * 255 / alpha + 0.5f, 0, 255);
            return Color.FromArgb((byte)(alpha + 0.5f), Channel(tone.R), Channel(tone.G), Channel(tone.B));
        }).ToList();
        var image = BitmapSource.Create(width, height, dpiX, dpiY, PixelFormats.Indexed8, new BitmapPalette(entries), indexes, width);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var file = new FileStream(path, FileMode.CreateNew);
        encoder.Save(file);
    }

    private static (int B, int G, int R, int A) Premultiplied(byte[] pixels, int at)
    {
        int alpha = pixels[at + 3];
        return ((pixels[at] * alpha + 127) / 255, (pixels[at + 1] * alpha + 127) / 255, (pixels[at + 2] * alpha + 127) / 255, alpha);
    }

    // 5 bits per channel are enough to choose the colors; each cell keeps the true average of its pixels.
    private static Tone[] Histogram(byte[] pixels)
    {
        var sums = new Dictionary<int, (long B, long G, long R, long A, long Count)>();
        for (int at = 0; at < pixels.Length; at += 4)
        {
            var (b, g, r, a) = Premultiplied(pixels, at);
            int key = b >> 3 << 15 | g >> 3 << 10 | r >> 3 << 5 | a >> 3;
            ref var sum = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(sums, key, out _);
            sum = (sum.B + b, sum.G + g, sum.R + r, sum.A + a, sum.Count + 1);
        }
        return sums.Values.Select(sum => new Tone
        {
            B = (float)sum.B / sum.Count, G = (float)sum.G / sum.Count, R = (float)sum.R / sum.Count, A = (float)sum.A / sum.Count, Weight = sum.Count
        }).ToArray();
    }

    // Median cut: the group with the largest total error is divided at its mean, along its widest channel.
    private static Tone[] Split(Tone[] tones, int colors)
    {
        var groups = new List<(Tone[] Tones, Tone Mean, int Channel, double Error)> { Describe(tones) };
        while (groups.Count < colors)
        {
            int worst = 0;
            for (int index = 1; index < groups.Count; index++)
                if (groups[index].Error > groups[worst].Error)
                    worst = index;
            var (members, mean, channel, error) = groups[worst];
            if (error <= 0)
                break;
            var low = members.Where(tone => tone[channel] <= mean[channel]).ToArray();
            var high = members.Where(tone => tone[channel] > mean[channel]).ToArray();
            if (low.Length == 0 || high.Length == 0)
            {
                groups[worst] = (members, mean, channel, 0);
                continue;
            }
            groups[worst] = Describe(low);
            groups.Add(Describe(high));
        }
        return groups.Select(group => group.Mean).ToArray();
    }

    private static (Tone[] Tones, Tone Mean, int Channel, double Error) Describe(Tone[] tones)
    {
        var mean = Average(tones);
        var spread = new double[4];
        foreach (var tone in tones)
            for (int channel = 0; channel < 4; channel++)
            {
                double away = tone[channel] - mean[channel];
                spread[channel] += away * away * tone.Weight;
            }
        int widest = Array.IndexOf(spread, spread.Max());
        return (tones, mean, widest, tones.Length > 1 ? spread.Sum() : 0);
    }

    private static Tone Average(IEnumerable<Tone> tones)
    {
        double b = 0, g = 0, r = 0, a = 0, weight = 0;
        foreach (var tone in tones)
        {
            b += tone.B * tone.Weight;
            g += tone.G * tone.Weight;
            r += tone.R * tone.Weight;
            a += tone.A * tone.Weight;
            weight += tone.Weight;
        }
        return new Tone { B = (float)(b / weight), G = (float)(g / weight), R = (float)(r / weight), A = (float)(a / weight), Weight = (float)weight };
    }

    // A few rounds of k-means: each color moves to the middle of the pixels that use it.
    private static Tone[] Refine(Tone[] tones, Tone[] palette, CancellationToken cancellationToken)
    {
        var nearest = new int[tones.Length];
        for (int round = 0; round < 4; round++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = palette;
            Parallel.For(0, tones.Length, index =>
                nearest[index] = Nearest(current, tones[index].B, tones[index].G, tones[index].R, tones[index].A));
            var members = tones.Zip(nearest).ToLookup(pair => pair.Second, pair => pair.First);
            palette = palette.Select((tone, index) => members.Contains(index) ? Average(members[index]) : tone).ToArray();
        }
        // Empty areas and solid ones stay exactly so: never a faint veil, never a slightly see-through subject.
        for (int index = 0; index < palette.Length; index++)
        {
            if (palette[index].A < 1.5f)
                palette[index] = default;
            else if (palette[index].A > 253.5f)
                palette[index].A = 255;
        }
        return palette;
    }

    private static int Nearest(Tone[] palette, float b, float g, float r, float a)
    {
        int best = 0;
        float smallest = float.MaxValue;
        for (int index = 0; index < palette.Length; index++)
        {
            ref var tone = ref palette[index];
            float db = tone.B - b, dg = tone.G - g, dr = tone.R - r, da = tone.A - a;
            float distance = db * db + dg * dg + dr * dr + da * da;
            if (distance < smallest)
            {
                smallest = distance;
                best = index;
            }
        }
        return best;
    }

    // A light ordered dither hides the steps between palette colors; fully clear and fully solid pixels keep their opacity.
    private static byte[] Map(byte[] pixels, int width, int height, Tone[] palette, CancellationToken cancellationToken)
    {
        ReadOnlySpan<byte> bayer = new byte[] { 0, 8, 2, 10, 12, 4, 14, 6, 3, 11, 1, 9, 15, 7, 13, 5 };
        var pattern = bayer.ToArray();
        float strength = palette.Length > 128 ? 6 : 12;
        var indexes = new byte[(long)width * height];
        var solid = palette.Select((tone, index) => (tone, index)).Where(pair => pair.tone.A == 255).ToArray();
        var solidTones = solid.Select(pair => pair.tone).ToArray();
        Parallel.For(0, height, new ParallelOptions { CancellationToken = cancellationToken }, () => new Dictionary<int, byte>(), (y, _, known) =>
        {
            if (known.Count > 200_000)
                known.Clear();
            for (int x = 0; x < width; x++)
            {
                int at = (y * width + x) * 4;
                var (b, g, r, a) = Premultiplied(pixels, at);
                if (a == 0)
                    continue; // color 0
                int cell = pattern[(y & 3) * 4 + (x & 3)];
                float shift = (cell / 15f - 0.5f) * strength * a / 255f;
                int cb = Math.Clamp((int)(b + shift + 0.5f), 0, a), cg = Math.Clamp((int)(g + shift + 0.5f), 0, a), cr = Math.Clamp((int)(r + shift + 0.5f), 0, a);
                int key = cb << 24 | cg << 16 | cr << 8 | a;
                if (!known.TryGetValue(key, out byte index))
                {
                    index = (byte)(a == 255 && solidTones.Length > 0
                        ? solid[Nearest(solidTones, cb, cg, cr, 255)].index
                        : Nearest(palette, cb, cg, cr, a));
                    known[key] = index;
                }
                indexes[y * width + x] = index;
            }
            return known;
        }, _ => { });
        return indexes;
    }
}
