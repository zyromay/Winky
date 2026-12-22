using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Point = System.Drawing.Point;
using Rectangle = System.Drawing.Rectangle;

namespace Winky;

// Finds the picture around a point from pixels alone, for pages and apps that do not describe their images.
internal sealed class PictureFinder
{
    private const int MinSide = 48;
    private readonly int[] pixels;
    private readonly int width;
    private readonly Rectangle bounds;
    private readonly int[] surfaces;

    internal PictureFinder(BitmapSource shot, Point origin)
    {
        width = shot.PixelWidth;
        bounds = new Rectangle(origin.X, origin.Y, width, shot.PixelHeight);
        pixels = new int[width * shot.PixelHeight];
        (shot.Format == PixelFormats.Bgr32 ? shot : new FormatConvertedBitmap(shot, PixelFormats.Bgr32, null, 0))
            .CopyPixels(pixels, width * 4, 0);

        // Pages and windows are painted in a few exact colors; photos almost never repeat one that often.
        var counts = new Dictionary<int, int>();
        int samples = 0;
        for (int y = 0; y < bounds.Height; y += 3)
            for (int x = 0; x < width; x += 3, samples++)
            {
                int color = pixels[y * width + x] & 0xFFFFFF;
                counts[color] = counts.GetValueOrDefault(color) + 1;
            }
        surfaces = counts.Where(c => c.Value > samples * .012).OrderByDescending(c => c.Value).Take(8).Select(c => c.Key).ToArray();
    }

    private static bool Near(int a, int b) =>
        Math.Abs((a & 255) - (b & 255)) <= 2 && Math.Abs((a >> 8 & 255) - (b >> 8 & 255)) <= 2
        && Math.Abs((a >> 16 & 255) - (b >> 16 & 255)) <= 2;

    // A gutter is a line painted almost entirely in one surface color.
    private bool IsGutter(int start, int step, int count)
    {
        int allowed = count / 50;
        foreach (int surface in surfaces)
        {
            int misses = 0;
            for (int i = 0, at = start; i < count && misses <= allowed; i++, at += step)
                if (!Near(pixels[at], surface)) misses++;
            if (misses <= allowed) return true;
        }
        return false;
    }

    // Grows a box from the point until every side meets a gutter. Screen coordinates in and out.
    internal Rectangle Around(Point point, Rectangle clip)
    {
        clip.Intersect(bounds);
        if (!clip.Contains(point)) return Rectangle.Empty;
        clip.Offset(-bounds.X, -bounds.Y);
        int x = point.X - bounds.X, y = point.Y - bounds.Y;
        int left = Math.Max(clip.Left, x - 4), right = Math.Min(clip.Right, x + 5);
        int top = Math.Max(clip.Top, y - 4), bottom = Math.Min(clip.Bottom, y + 5);
        for (bool grew = true; grew;)
        {
            grew = false;
            while (left > clip.Left && !IsGutter(top * width + left - 1, width, bottom - top)) { left--; grew = true; }
            while (right < clip.Right && !IsGutter(top * width + right, width, bottom - top)) { right++; grew = true; }
            while (top > clip.Top && !IsGutter((top - 1) * width + left, 1, right - left)) { top--; grew = true; }
            while (bottom < clip.Bottom && !IsGutter(bottom * width + left, 1, right - left)) { bottom++; grew = true; }
        }
        // Reaching every edge means nothing separated the picture from the rest of the window.
        if (left == clip.Left && right == clip.Right && top == clip.Top && bottom == clip.Bottom) return Rectangle.Empty;
        var found = Rectangle.FromLTRB(left + bounds.X, top + bounds.Y, right + bounds.X, bottom + bounds.Y);
        return LooksLikePicture(found) ? found : Rectangle.Empty;
    }

    // Text, buttons and icons are mostly surface color, or use very few colors.
    internal bool LooksLikePicture(Rectangle area)
    {
        if (area.Width < MinSide || area.Height < MinSide || !bounds.Contains(area)) return false;
        int step = Math.Max(1, (int)Math.Sqrt(area.Width * (double)area.Height / 6000)), total = 0, painted = 0;
        var colors = new HashSet<int>();
        for (int y = area.Top - bounds.Y; y < area.Bottom - bounds.Y; y += step)
            for (int x = area.Left - bounds.X; x < area.Right - bounds.X; x += step, total++)
            {
                int color = pixels[y * width + x] & 0xFFFFFF;
                if (Array.Exists(surfaces, s => Near(color, s))) continue;
                painted++;
                colors.Add(color);
            }
        return painted > total * .4 && colors.Count >= 96;
    }

    internal BitmapSource? Crop(Rectangle area)
    {
        area.Intersect(bounds);
        if (area.Width <= 0 || area.Height <= 0) return null;
        var copy = new int[area.Width * area.Height];
        for (int y = 0; y < area.Height; y++)
            Array.Copy(pixels, (area.Y - bounds.Y + y) * width + area.X - bounds.X, copy, y * area.Width, area.Width);
        var image = BitmapSource.Create(area.Width, area.Height, 96, 96, PixelFormats.Bgr32, null, copy, area.Width * 4);
        image.Freeze();
        return image;
    }
}