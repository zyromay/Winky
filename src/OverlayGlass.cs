using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace LucaUtils;

internal sealed class OverlayGlass : FrameworkElement
{
    internal readonly record struct Surface(Rect Bounds, double Radius)
    {
        internal bool IsVisible => !Bounds.IsEmpty && Bounds.Width > 0 && Bounds.Height > 0;
    }

    private const int MaxSceneSide = 4096;
    private Surface picker;
    private Surface panel;
    private int sceneWidth;
    private int sceneHeight;
    private double scale;
    private BitmapSource? desktop;
    private byte[]? pixels;
    private BitmapSource? pickerGlass;
    private BitmapSource? panelGlass;

    private static void Draw(DrawingContext dc, Surface surface, BitmapSource? bitmap)
    {
        if (bitmap is null)
            return;
        dc.PushClip(new RectangleGeometry(surface.Bounds, surface.Radius, surface.Radius));
        dc.DrawImage(bitmap, surface.Bounds);
        dc.Pop();
    }

    private void Redraw()
    {
        InvalidateVisual();
        Refracted?.Invoke();
    }

    // Brightness (0–1) of what shows through the center of each surface: the overlay uses it
    // to darken or lighten the tint just enough to keep text readable, like Apple's glass does.
    private double pickerLight, panelLight;
    internal double? PickerLight => pickerGlass is null ? null : pickerLight;
    internal double? PanelLight => panelGlass is null ? null : panelLight;
    internal event Action? Refracted;

    // Glass strength chosen in Settings (0 = subtle, 1 = strong): lens, blur, light and colors.
    internal double Strength { get; private set; } = .5;

    // Dispersion (0–1): how much the refractive index changes with wavelength. Red bends less than violet,
    // so where there's contrast behind, the edge opens into a spectrum, like sunlight in a drop or a prism.
    internal double Prism { get; private set; } = .5;

    internal void SetPrism(double prism)
    {
        prism = Math.Clamp(prism, 0, 1);
        if (prism == Prism)
            return;
        Prism = prism;
        if (desktop is not null && pixels is not null)
        {
            pickerGlass = Refract(picker, out pickerLight);
            panelGlass = Refract(panel, out panelLight);
            Redraw();
        }
    }

    internal void SetStrength(double strength)
    {
        strength = Math.Clamp(strength, 0, 1);
        if (strength == Strength)
            return;
        Strength = strength;
        if (desktop is not null)
        {
            pixels = null;
            frost = null;
            Update(picker, panel);
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetWindowDisplayAffinity(IntPtr window, uint affinity);

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmFlush();

    // Capture while the palette is open: Winky's window is excluded from the capture (Windows 10 2004+),
    // so the glass follows windows that open or move underneath. Without exclusion nothing is captured,
    // otherwise the glass would photograph itself. The "fingerprint" value skips useless updates.
    internal static BitmapSource? CaptureBehind(IntPtr window, System.Drawing.Rectangle bounds, out long fingerprint)
    {
        fingerprint = 0;
        if (!SetWindowDisplayAffinity(window, 0x11))
            return null;
        try
        {
            DwmFlush();
            return CaptureDesktop(bounds, out fingerprint);
        }
        finally
        {
            SetWindowDisplayAffinity(window, 0);
        }
    }

    internal static BitmapSource? CaptureDesktop(System.Drawing.Rectangle bounds) => CaptureDesktop(bounds, out _);

    private static BitmapSource? CaptureDesktop(System.Drawing.Rectangle bounds, out long fingerprint)
    {
        fingerprint = 0;
        try
        {
            using var bitmap = new System.Drawing.Bitmap(bounds.Width, bounds.Height, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
            using (var graphics = System.Drawing.Graphics.FromImage(bitmap))
                graphics.CopyFromScreen(bounds.Location, System.Drawing.Point.Empty, bounds.Size);

            var data = bitmap.LockBits(new System.Drawing.Rectangle(System.Drawing.Point.Empty, bounds.Size),
                System.Drawing.Imaging.ImageLockMode.ReadOnly, bitmap.PixelFormat);
            try
            {
                long hash = 17;
                for (int y = 0; y < bounds.Height; y += 6)
                    for (int x = y % 12; x < bounds.Width; x += 12)
                        hash = hash * 31 + (System.Runtime.InteropServices.Marshal.ReadInt32(data.Scan0, y * data.Stride + x * 4) & 0xFFFFFF);
                fingerprint = hash;
                var snapshot = BitmapSource.Create(bounds.Width, bounds.Height, 96, 96,
                    PixelFormats.Bgr32, null, data.Scan0, data.Stride * bounds.Height, data.Stride);
                snapshot.Freeze();
                return snapshot;
            }
            finally
            {
                bitmap.UnlockBits(data);
            }
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    internal void SetDesktop(BitmapSource? snapshot)
    {
        desktop = snapshot;
        pixels = null;
        frost = null;
        pickerGlass = panelGlass = null;
        Redraw();
    }

    // New capture with the same surfaces: scene, frost and glass are recomputed.
    internal void Refresh(BitmapSource snapshot)
    {
        desktop = snapshot;
        pixels = null;
        frost = null;
        Update(picker, panel);
    }

    internal void Update(Surface picker, Surface panel)
    {
        if (desktop is null || ActualWidth <= 0 || ActualHeight <= 0)
            return;

        // at the screen's real resolution (Windows scaling included), otherwise edges come out jagged
        double dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        double newScale = Math.Min(dpi, MaxSceneSide / Math.Max(ActualWidth, ActualHeight));
        int width = Math.Max(1, (int)Math.Ceiling(ActualWidth * newScale));
        int height = Math.Max(1, (int)Math.Ceiling(ActualHeight * newScale));
        bool rebuild = pixels is null || width != sceneWidth || height != sceneHeight || newScale != scale;
        if (rebuild)
        {
            sceneWidth = width;
            sceneHeight = height;
            scale = newScale;
            SampleDesktop();
        }

        if (rebuild || picker != this.picker)
            pickerGlass = Refract(picker, out pickerLight);
        if (rebuild || panel != this.panel)
            panelGlass = Refract(panel, out panelLight);
        if (!rebuild && picker == this.picker && panel == this.panel)
            return;

        this.picker = picker;
        this.panel = panel;
        Redraw();
    }

    protected override void OnRender(DrawingContext dc)
    {
        Draw(dc, picker, pickerGlass);
        Draw(dc, panel, panelGlass);
    }

    private void SampleDesktop()
    {
        // the capture already has the scene size: pixels are copied without redrawing
        if (desktop!.PixelWidth == sceneWidth && desktop.PixelHeight == sceneHeight &&
            (desktop.Format == PixelFormats.Bgr32 || desktop.Format == PixelFormats.Bgra32 || desktop.Format == PixelFormats.Pbgra32))
        {
            pixels = new byte[sceneWidth * sceneHeight * 4];
            desktop.CopyPixels(pixels, sceneWidth * 4, 0);
            BuildFrost();
            return;
        }
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
            dc.DrawImage(desktop!, new Rect(0, 0, sceneWidth, sceneHeight));

        var bitmap = new RenderTargetBitmap(sceneWidth, sceneHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        pixels = new byte[sceneWidth * sceneHeight * 4];
        bitmap.CopyPixels(pixels, sceneWidth * 4, 0);
        BuildFrost();
    }

    // Two blur levels of the scene: "frost" (1/4, strong, for frosted glass when the Glass slider is low)
    // and "soft" (1/2, light, the almost clear transparency of Apple's glass). The center blends between them with the slider.
    private const int FrostStep = 4, SoftStep = 2;
    private int frostWidth, frostHeight, softWidth, softHeight;
    private float[]? frost;
    private float[]? soft;

    private void BuildFrost()
    {
        frost = Blurred(FrostStep, Math.Max(1, (int)Math.Round(4 * scale)), 3, out frostWidth, out frostHeight);
        soft = Blurred(SoftStep, Math.Max(1, (int)Math.Round(1.5 * scale)), 2, out softWidth, out softHeight);
    }

    private float[] Blurred(int step, int radius, int passes, out int width, out int height)
    {
        int w = width = Math.Max(1, sceneWidth / step);
        height = Math.Max(1, sceneHeight / step);
        var a = new float[width * height * 3];
        System.Threading.Tasks.Parallel.For(0, height, y =>
        {
            for (int x = 0; x < w; x++)
            {
                float r = 0, g = 0, b = 0; int n = 0;
                for (int sy = y * step; sy < Math.Min(sceneHeight, (y + 1) * step); sy++)
                    for (int sx = x * step; sx < Math.Min(sceneWidth, (x + 1) * step); sx++)
                    {
                        int i = (sy * sceneWidth + sx) * 4;
                        b += pixels![i]; g += pixels[i + 1]; r += pixels[i + 2]; n++;
                    }
                int o = (y * w + x) * 3;
                a[o] = b / n; a[o + 1] = g / n; a[o + 2] = r / n;
            }
        });
        var t = new float[a.Length];
        for (int pass = 0; pass < passes; pass++)
        {
            BoxBlur(a, t, width, height, radius, true);
            BoxBlur(t, a, width, height, radius, false);
        }
        return a;
    }

    private static void BoxBlur(float[] source, float[] target, int width, int height, int radius, bool horizontal)
    {
        int lines = horizontal ? height : width, length = horizontal ? width : height;
        System.Threading.Tasks.Parallel.For(0, lines, line =>
        {
            for (int c = 0; c < 3; c++)
            {
                int At(int k) => (horizontal ? line * width + Math.Clamp(k, 0, length - 1) : Math.Clamp(k, 0, length - 1) * width + line) * 3 + c;
                float sum = 0;
                for (int k = -radius; k <= radius; k++) sum += source[At(k)];
                for (int k = 0; k < length; k++)
                {
                    target[At(k)] = sum / (2 * radius + 1);
                    sum += source[At(k + radius + 1)] - source[At(k - radius)];
                }
            }
        });
    }

    // Bilinear interpolation of the three channels at a point of the blurred scene.
    private static void Bilinear3(float[] buffer, int width, int height, int step, double x, double y,
        out double blue, out double green, out double red)
    {
        x = Math.Clamp(x / step - .5, 0, width - 1);
        y = Math.Clamp(y / step - .5, 0, height - 1);
        int left = (int)x, top = (int)y;
        int right = Math.Min(left + 1, width - 1), bottom = Math.Min(top + 1, height - 1);
        double h = x - left, v = y - top;
        double w00 = (1 - h) * (1 - v), w10 = h * (1 - v), w01 = (1 - h) * v, w11 = h * v;
        int i00 = (top * width + left) * 3, i10 = (top * width + right) * 3;
        int i01 = (bottom * width + left) * 3, i11 = (bottom * width + right) * 3;
        blue = buffer[i00] * w00 + buffer[i10] * w10 + buffer[i01] * w01 + buffer[i11] * w11;
        green = buffer[i00 + 1] * w00 + buffer[i10 + 1] * w10 + buffer[i01 + 1] * w01 + buffer[i11 + 1] * w11;
        red = buffer[i00 + 2] * w00 + buffer[i10 + 2] * w10 + buffer[i01 + 2] * w01 + buffer[i11 + 2] * w11;
    }

    // Glass color at a point of the scene: blend between frosted and clear (clarity 0 → frosted, 1 → clear).
    private void Look(double x, double y, double clarity, out double blue, out double green, out double red)
    {
        Bilinear3(frost!, frostWidth, frostHeight, FrostStep, x, y, out double fb, out double fg, out double fr);
        Bilinear3(soft!, softWidth, softHeight, SoftStep, x, y, out double sb, out double sg, out double sr);
        blue = fb + (sb - fb) * clarity;
        green = fg + (sg - fg) * clarity;
        red = fr + (sr - fr) * clarity;
    }

    // Spectrum samples: t = -1 red … +1 violet, with their weight on R, G and B (normalized Gaussians,
    // a bit of red in violet too). With zero dispersion the sum gives back the original color.
    private const int SpectrumSamples = 9;
    private static readonly double[] SpectrumT = new double[SpectrumSamples];
    private static readonly double[,] SpectrumWeight = BuildSpectrum();

    private static double[,] BuildSpectrum()
    {
        var weight = new double[SpectrumSamples, 3]; // B, G, R like the pixels
        var sum = new double[3];
        for (int k = 0; k < SpectrumSamples; k++)
        {
            double t = -1 + 2.0 * k / (SpectrumSamples - 1);
            SpectrumT[k] = t;
            static double Bell(double t, double center, double width) => Math.Exp(-Math.Pow((t - center) / width, 2));
            weight[k, 2] = Bell(t, -.7, .45) + .3 * Bell(t, 1, .25);
            weight[k, 1] = Bell(t, 0, .42);
            weight[k, 0] = Bell(t, .7, .45);
            for (int c = 0; c < 3; c++)
                sum[c] += weight[k, c];
        }
        for (int k = 0; k < SpectrumSamples; k++)
            for (int c = 0; c < 3; c++)
                weight[k, c] /= sum[c];
        return weight;
    }

    // Glass modeled on Apple's: the surface is a slab whose edge is rounded like a convex lens.
    // Edge height = circular arc; where the surface drops, light bends inward and the image
    // is compressed against the outline (offset = 1 − height). The center is almost clear, slightly blurred.
    // On the outline a thin highlight on two opposite sides (light from the top left, bounce at the bottom right)
    // and an inner glow; dispersion separates wavelengths where the lens bends most.
    private BitmapSource? Refract(Surface surface, out double luminance)
    {
        luminance = 0;
        if (!surface.IsVisible || pixels is null || frost is null || soft is null)
            return null;

        var bounds = surface.Bounds;
        int left = (int)Math.Round(bounds.Left * scale);
        int top = (int)Math.Round(bounds.Top * scale);
        int width = Math.Max(1, (int)Math.Round(bounds.Width * scale));
        int height = Math.Max(1, (int)Math.Round(bounds.Height * scale));
        double halfWidth = width / 2.0, halfHeight = height / 2.0;
        double radius = Math.Min(surface.Radius * scale, Math.Min(halfWidth, halfHeight));
        double bevel = Math.Min((18 + 22 * Strength) * scale, Math.Min(halfWidth, halfHeight) * .45);
        double maxBend = bevel * (1.1 + 1.2 * Strength);
        double clarity = Math.Clamp(Strength * 1.25, 0, 1);
        double rimWidth = 1.6 * scale;
        const double lightX = -.6, lightY = -.8;
        double saturationBoost = 1 + .25 * Strength;
        double dispersion = .9 * Prism;
        var glass = new byte[width * height * 4];
        var rowLight = new double[height];
        var rowCount = new int[height];

        // Rows are independent: they're computed on all cores, so the glass follows the palette while dragging.
        System.Threading.Tasks.Parallel.For(0, height, row =>
        {
            double lightSum = 0; int lightCount = 0;
            double y = row + .5 - halfHeight;
            double dy = Math.Abs(y) - halfHeight + radius;
            for (int column = 0; column < width; column++)
            {
                double x = column + .5 - halfWidth;
                double dx = Math.Abs(x) - halfWidth + radius;
                double cornerX = Math.Max(0, dx), cornerY = Math.Max(0, dy);
                double cornerLength = Math.Sqrt(cornerX * cornerX + cornerY * cornerY);
                double edge = radius - cornerLength - Math.Min(Math.Max(dx, dy), 0);
                if (edge < -1)
                    continue;

                double normalX = 0, normalY = 0;
                if (cornerLength > 0)
                {
                    normalX = Math.CopySign(cornerX / cornerLength, x);
                    normalY = Math.CopySign(cornerY / cornerLength, y);
                }
                else if (dx >= dy)
                    normalX = Math.Sign(x);
                else
                    normalY = Math.Sign(y);

                // lens profile: d = 0 on the outline, 1 where the curve ends; circular-arc height
                double d = Math.Clamp(Math.Max(0, edge) / bevel, 0, 1);
                double heightProfile = Math.Sqrt(1 - (1 - d) * (1 - d));
                double drop = 1 - heightProfile; // 1 on the outline, 0 on the flat part
                double bend = -maxBend * drop;
                double px = left + column, py = top + row;
                // inside the curve the view is sharper (less frost), blended smoothly with the center
                double localClarity = clarity + (1 - clarity) * Math.Min(1, drop * 1.6);
                double blue = 0, green = 0, red = 0;
                if (dispersion > 0 && drop > .002)
                {
                    double spread = maxBend * drop * dispersion * .5;
                    for (int k = 0; k < SpectrumSamples; k++)
                    {
                        double b = bend - spread * SpectrumT[k];
                        Look(px + normalX * b, py + normalY * b, localClarity, out double kb, out double kg, out double kr);
                        blue += SpectrumWeight[k, 0] * kb;
                        green += SpectrumWeight[k, 1] * kg;
                        red += SpectrumWeight[k, 2] * kr;
                    }
                }
                else
                    Look(px + normalX * bend, py + normalY * bend, localClarity, out blue, out green, out red);

                // light: thin highlight on the outline (sides facing the light and the opposite side) and a glow inside the curve
                double facing = Math.Max(0, -(normalX * lightX + normalY * lightY));
                double backFacing = Math.Max(0, normalX * lightX + normalY * lightY);
                double rim = edge < rimWidth ? Math.Pow(1 - Math.Max(0, edge) / rimWidth, 1.5) : 0;
                double specular = rim * (.35 + .65 * Math.Pow(facing, 2) + .55 * Math.Pow(backFacing, 2));
                double innerGlow = Math.Pow(drop, 3) * (.10 + .22 * facing + .12 * backFacing);
                double light = Math.Clamp((specular + innerGlow) * (.7 + .6 * Strength), 0, 1);
                int index = (row * width + column) * 4;
                glass[index] = (byte)Math.Clamp(blue + (255 - blue) * light, 0, 255);
                glass[index + 1] = (byte)Math.Clamp(green + (255 - green) * light, 0, 255);
                glass[index + 2] = (byte)Math.Clamp(red + (255 - red) * light, 0, 255);
                double gray = (glass[index] + glass[index + 1] + glass[index + 2]) / 3.0;
                for (int c = 0; c < 3; c++)
                    glass[index + c] = (byte)Math.Clamp(gray + (glass[index + c] - gray) * saturationBoost, 0, 255);
                if (drop == 0 && (row & 3) == 0 && (column & 3) == 0)
                {
                    // quadratic mean: bright areas weigh more, they're the ones that cover white text
                    double luma = (.0722 * glass[index] + .7152 * glass[index + 1] + .2126 * glass[index + 2]) / 255;
                    lightSum += luma * luma;
                    lightCount++;
                }
                // non-premultiplied Bgra32, antialiased edge
                glass[index + 3] = (byte)(255 * Math.Clamp(edge + .5, 0, 1));
            }
            rowLight[row] = lightSum;
            rowCount[row] = lightCount;
        });

        double totalLight = 0; int totalCount = 0;
        for (int row = 0; row < height; row++)
        {
            totalLight += rowLight[row];
            totalCount += rowCount[row];
        }
        luminance = totalCount > 0 ? Math.Sqrt(totalLight / totalCount) : 0;
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, glass, width * 4);
        bitmap.Freeze();
        return bitmap;
    }
    private byte Sample(double x, double y, int channel)
    {
        x = Math.Clamp(x, 0, sceneWidth - 1);
        y = Math.Clamp(y, 0, sceneHeight - 1);
        int left = (int)x;
        int top = (int)y;
        int right = Math.Min(left + 1, sceneWidth - 1);
        int bottom = Math.Min(top + 1, sceneHeight - 1);
        double horizontal = x - left;
        double vertical = y - top;
        double a = Pixel(left, top) * (1 - horizontal) + Pixel(right, top) * horizontal;
        double b = Pixel(left, bottom) * (1 - horizontal) + Pixel(right, bottom) * horizontal;
        return (byte)(a * (1 - vertical) + b * vertical);

        byte Pixel(int column, int row) => pixels![(row * sceneWidth + column) * 4 + channel];
    }
}
