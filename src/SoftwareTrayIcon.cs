using System;
using System.Drawing;
using System.Runtime.InteropServices;

namespace Winky;

// Pure software 4x4 supersampled Gloss tray icon renderer.
// Produces the same theme-colored Gloss icon without initializing WPF's D3D9/NVIDIA render thread at startup.
internal static class SoftwareTrayIcon
{
    internal static Icon Create(uint accentRgb, uint bgRgb, int size)
    {
        size = Math.Clamp(size, 16, 64);
        var (h, s, l) = RgbToHsl(accentRgb);
        double sat = s < 0.02 ? 0 : Math.Max(s, .35);
        var light = HslToRgb(h + 1, Math.Min(1, sat), Math.Max(.92, Math.Min(.95, l + .2)));
        var middle = HslToRgb(h, sat, Math.Clamp(l + .04, .45, .80));
        var deep = HslToRgb(h - 18, Math.Min(1, sat * .9), Math.Clamp(l - .14, .30, .60));
        var (bh, bs, bl) = RgbToHsl(bgRgb);
        if (bl > .35) (bh, bs, bl) = (h, Math.Min(.6, sat), .10);
        var ink = HslToRgb(bh, bs, Math.Min(.25, bl + .04));

        byte[] bgra = new byte[size * size * 4];
        const int ss = 4;
        for (int py = 0; py < size; py++)
        {
            for (int px = 0; px < size; px++)
            {
                double sumR = 0, sumG = 0, sumB = 0, sumA = 0;
                for (int sy = 0; sy < ss; sy++)
                {
                    double vy = (py + (sy + 0.5) / ss) * (256.0 / size);
                    for (int sx = 0; sx < ss; sx++)
                    {
                        double vx = (px + (sx + 0.5) / ss) * (256.0 / size);
                        double dx = Math.Max(0, Math.Abs(vx - 128) - 56);
                        double dy = Math.Max(0, Math.Abs(vy - 128) - 56);
                        if (Math.Sqrt(dx * dx + dy * dy) > 64) continue;

                        double t = Math.Clamp(((vx - 34) * 131 + (vy - 6) * 242) / (131.0 * 131 + 242.0 * 242), 0, 1);
                        double r, g, b;
                        if (t < 0.43)
                        {
                            double u = t / 0.43;
                            r = light.R + (middle.R - light.R) * u;
                            g = light.G + (middle.G - light.G) * u;
                            b = light.B + (middle.B - light.B) * u;
                        }
                        else
                        {
                            double u = (t - 0.43) / 0.57;
                            r = middle.R + (deep.R - middle.R) * u;
                            g = middle.G + (deep.G - middle.G) * u;
                            b = middle.B + (deep.B - middle.B) * u;
                        }

                        double bd = Math.Sqrt((vx - 26) * (vx - 26) + (vy - 12) * (vy - 12)) / 242.0;
                        double ba = Math.Max(0, 1 - bd / 0.78) * 0.75;
                        r += (255 - r) * ba; g += (248 - g) * ba; b += (254 - b) * ba;

                        double ex = (vx - 28) / 0.52, ey = (vy - 88) / 0.52;
                        bool inLeftEye = (ex - 75) * (ex - 75) + (ey - 75) * (ey - 75) <= 75 * 75;
                        bool inRightEye = false;
                        if (ex >= 224 && ex <= 384)
                        {
                            double nx = (ex - 304) / 80.0;
                            double archY = 58 + 20 * nx * nx;
                            inRightEye = Math.Abs(ey - archY) <= 19;
                        }
                        if (inLeftEye || inRightEye)
                        {
                            r = ink.R; g = ink.G; b = ink.B;
                        }

                        sumR += r; sumG += g; sumB += b; sumA += 1;
                    }
                }
                if (sumA > 0)
                {
                    int idx = (py * size + px) * 4;
                    double a = sumA / (ss * ss);
                    bgra[idx] = (byte)Math.Clamp(Math.Round(sumB / sumA), 0, 255);
                    bgra[idx + 1] = (byte)Math.Clamp(Math.Round(sumG / sumA), 0, 255);
                    bgra[idx + 2] = (byte)Math.Clamp(Math.Round(sumR / sumA), 0, 255);
                    bgra[idx + 3] = (byte)Math.Clamp(Math.Round(a * 255), 0, 255);
                }
            }
        }

        var bmi = new BITMAPV5HEADER
        {
            bV5Size = (uint)Marshal.SizeOf<BITMAPV5HEADER>(),
            bV5Width = size,
            bV5Height = -size,
            bV5Planes = 1,
            bV5BitCount = 32,
            bV5Compression = 3,
            bV5RedMask = 0x00FF0000,
            bV5GreenMask = 0x0000FF00,
            bV5BlueMask = 0x000000FF,
            bV5AlphaMask = 0xFF000000
        };
        IntPtr colorBmp = CreateDIBSection(IntPtr.Zero, ref bmi, 0, out IntPtr bits, IntPtr.Zero, 0);
        if (colorBmp == IntPtr.Zero || bits == IntPtr.Zero)
            throw new InvalidOperationException("CreateDIBSection failed.");
        Marshal.Copy(bgra, 0, bits, bgra.Length);
        IntPtr maskBmp = CreateBitmap(size, size, 1, 1, IntPtr.Zero);
        var ii = new ICONINFO { fIcon = true, hbmColor = colorBmp, hbmMask = maskBmp };
        IntPtr handle = CreateIconIndirect(ref ii);
        DeleteObject(colorBmp);
        if (maskBmp != IntPtr.Zero) DeleteObject(maskBmp);
        if (handle == IntPtr.Zero)
            throw new InvalidOperationException("CreateIconIndirect failed.");
        try
        {
            using var temp = Icon.FromHandle(handle);
            return (Icon)temp.Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    private static (double H, double S, double L) RgbToHsl(uint rgb)
    {
        double r = ((rgb >> 16) & 255) / 255.0, g = ((rgb >> 8) & 255) / 255.0, b = (rgb & 255) / 255.0;
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), d = max - min;
        double l = (max + min) / 2, h = 0, s = 0;
        if (d > 0)
        {
            s = l > .5 ? d / (2 - max - min) : d / (max + min);
            h = max == r ? (g - b) / d + (g < b ? 6 : 0) : max == g ? (b - r) / d + 2 : (r - g) / d + 4;
            h *= 60;
        }
        return (h, s, l);
    }

    private static (double R, double G, double B) HslToRgb(double h, double s, double l)
    {
        h = ((h % 360) + 360) % 360 / 360;
        static double Ch(double p, double q, double t)
        {
            if (t < 0) t += 1; if (t > 1) t -= 1;
            return t < 1 / 6.0 ? p + (q - p) * 6 * t : t < .5 ? q : t < 2 / 3.0 ? p + (q - p) * (2 / 3.0 - t) * 6 : p;
        }
        if (s == 0) return (l * 255, l * 255, l * 255);
        double q = l < .5 ? l * (1 + s) : l + s - l * s, p = 2 * l - q;
        return (Ch(p, q, h + 1 / 3.0) * 255, Ch(p, q, h) * 255, Ch(p, q, h - 1 / 3.0) * 255);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPV5HEADER
    {
        public uint bV5Size;
        public int bV5Width, bV5Height;
        public ushort bV5Planes, bV5BitCount;
        public uint bV5Compression, bV5SizeImage;
        public int bV5XPelsPerMeter, bV5YPelsPerMeter;
        public uint bV5ClrUsed, bV5ClrImportant;
        public uint bV5RedMask, bV5GreenMask, bV5BlueMask, bV5AlphaMask, bV5CSType;
        public int bV5Endpoints0, bV5Endpoints1, bV5Endpoints2, bV5Endpoints3, bV5Endpoints4, bV5Endpoints5, bV5Endpoints6, bV5Endpoints7, bV5Endpoints8;
        public uint bV5GammaRed, bV5GammaGreen, bV5GammaBlue, bV5Intent, bV5ProfileData, bV5ProfileSize, bV5Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO { public bool fIcon; public int xHotspot, yHotspot; public IntPtr hbmMask, hbmColor; }

    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPV5HEADER bmi, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateBitmap(int w, int h, uint planes, uint bpp, IntPtr bits);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("user32.dll")] private static extern IntPtr CreateIconIndirect(ref ICONINFO info);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);
}
