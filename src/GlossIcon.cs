using System;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Winky;

// Winky's Gloss icon drawn as vectors, with the theme colors.
// With the Winky theme (#C77BFF on #190D26) it recreates the colors of the approved file
// (Assets/Brand/winky-gloss-icon.svg); with another accent the gradient follows it.
internal static class GlossIcon
{
    private static readonly Geometry Plate = Geometry.Parse("M72 8H184C229 8 248 27 248 72V184C248 229 229 248 184 248H72C27 248 8 229 8 184V72C8 27 27 8 72 8Z");
    private static readonly Geometry Eyes = Geometry.Parse(
        "M75 0C33 0 0 33 0 75S33 150 75 150S150 117 150 75S117 0 75 0Z " +
        "M236 48Q302 18 372 48Q388 54 383 73L375 96Q371 107 357 101Q302 78 250 102Q237 108 231 94L224 72Q219 55 236 48Z");
    // The same two eyes apart, plus the winking eye opened (same size as the round one, centred
    // under the arc): the palette logo opens the wink and closes it again.
    private static readonly Geometry OpenEye = Geometry.Parse("M75 0C33 0 0 33 0 75S33 150 75 150S150 117 150 75S117 0 75 0Z");
    private static readonly Geometry WinkOpen = new EllipseGeometry(new Point(WinkCenterX, WinkCenterY), 75, 75);
    // Both the arc and the open eye fold onto the same line (y 75, the eyes' middle), so one
    // can take over from the other without jumping.
    internal const double WinkCenterX = 306, WinkCenterY = 75;
    private static readonly Geometry ClosedEye = Geometry.Parse(
        "M236 48Q302 18 372 48Q388 54 383 73L375 96Q371 107 357 101Q302 78 250 102Q237 108 231 94L224 72Q219 55 236 48Z");
    private static readonly Geometry Box = new RectangleGeometry(new Rect(0, 0, 256, 256));
    private static readonly Drawing BoxDrawing = new GeometryDrawing(Brushes.Transparent, null, Box);
    private static readonly Transform ShadowTransform = EyesAt(28, 91);
    private static readonly Transform EyesTransform = EyesAt(28, 88);

    static GlossIcon()
    {
        Plate.Freeze();
        Eyes.Freeze();
        OpenEye.Freeze();
        WinkOpen.Freeze();
        ClosedEye.Freeze();
        Box.Freeze();
        BoxDrawing.Freeze();
        ShadowTransform.Freeze();
        EyesTransform.Freeze();
    }

    internal readonly record struct Palette(Color Light, Color Middle, Color Deep, Color Shadow, Color RimEnd, Color InkTop, Color InkMiddle, Color InkBottom);

    // The plate gradient: a very light tint at the top, the accent in the middle, a deeper and
    // slightly cooler version at the bottom (like #F3E0FF → #C58DFF → #7640F3 for Winky's violet).
    internal static Palette Colors(Color accent, Color background)
    {
        var (h, s, l) = ToHsl(accent);
        double sat = s < 0.02 ? 0 : Math.Max(s, .35);
        Color light = FromHsl(h + 1, Math.Min(1, sat), Math.Max(.92, Math.Min(.95, l + .2)));
        Color middle = FromHsl(h, sat, Math.Clamp(l + .04, .45, .80));
        Color deep = FromHsl(h - 18, Math.Min(1, sat * .9), Math.Clamp(l - .14, .30, .60));
        Color shadow = FromHsl(h - 9, Math.Min(1, sat * .62), .35);
        Color rimEnd = FromHsl(h + 2, Math.Min(1, sat), .90);

        // Eyes: the theme background if it is dark, otherwise a very dark ink in the accent's hue.
        var (bh, bs, bl) = ToHsl(background);
        if (bl > .35)
            (bh, bs, bl) = (h, Math.Min(.6, sat), .10);
        Color inkTop = FromHsl(bh, bs * .9, bl * .7);
        Color inkMiddle = FromHsl(bh, bs, bl);
        Color inkBottom = FromHsl(bh + 6, Math.Min(1, bs * 1.25), Math.Min(.30, bl + .08));
        return new Palette(light, middle, deep, shadow, rimEnd, inkTop, inkMiddle, inkBottom);
    }

    internal static DrawingImage Create(Color accent, Color background) => Create(accent, background, null);

    // The two transforms the palette logo animates: the wink arc (ScaleY 1 = shown) and the
    // opened right eye (ScaleY 0 = hidden, 1 = open).
    internal sealed record WinkRig(ScaleTransform Arc, ScaleTransform Open)
    {
        internal static WinkRig Create() => new(new ScaleTransform(1, 1, WinkCenterX, WinkCenterY), new ScaleTransform(1, 0, WinkCenterX, WinkCenterY));
    }

    // Version for the palette, not frozen so the rig can animate.
    internal static DrawingImage CreateWinking(Color accent, Color background, WinkRig rig) => Create(accent, background, rig);

    private static DrawingImage Create(Color accent, Color background, WinkRig? blink)
    {
        var p = Colors(accent, background);
        var group = new DrawingGroup();

        var plate = new LinearGradientBrush { MappingMode = BrushMappingMode.Absolute, StartPoint = new Point(34, 6), EndPoint = new Point(165, 248) };
        plate.GradientStops.Add(new GradientStop(p.Light, 0));
        plate.GradientStops.Add(new GradientStop(p.Middle, .43));
        plate.GradientStops.Add(new GradientStop(p.Deep, 1));
        plate.Freeze();
        var plateDrawing = new GeometryDrawing(plate, null, Plate);
        plateDrawing.Freeze();
        group.Children.Add(plateDrawing);

        var bounce = new RadialGradientBrush
        {
            MappingMode = BrushMappingMode.Absolute, Center = new Point(26, 12), GradientOrigin = new Point(26, 12), RadiusX = 242, RadiusY = 242
        };
        bounce.GradientStops.Add(new GradientStop(Color.FromArgb(217, 0xFF, 0xF8, 0xFE), 0));
        bounce.GradientStops.Add(new GradientStop(Color.FromArgb(0, 0xFF, 0xF8, 0xFE), .78));
        bounce.Freeze();
        var bounceDrawing = new GeometryDrawing(bounce, null, Plate);
        bounceDrawing.Freeze();
        group.Children.Add(bounceDrawing);

        var rim = new LinearGradientBrush { MappingMode = BrushMappingMode.Absolute, StartPoint = new Point(30, 5), EndPoint = new Point(160, 250) };
        rim.GradientStops.Add(new GradientStop(Color.FromArgb(217, 255, 255, 255), 0));
        rim.GradientStops.Add(new GradientStop(Color.FromArgb(54, 255, 255, 255), .42));
        rim.GradientStops.Add(new GradientStop(Color.FromArgb(110, p.RimEnd.R, p.RimEnd.G, p.RimEnd.B), 1));
        rim.Freeze();
        var rimPen = new Pen(rim, 2.2);
        rimPen.Freeze();
        var rimDrawing = new GeometryDrawing(null, rimPen, Plate);
        rimDrawing.Freeze();
        group.Children.Add(rimDrawing);

        var shadowBrush = new SolidColorBrush(p.Shadow);
        shadowBrush.Freeze();
        var shadow = new DrawingGroup { Opacity = .24, Transform = ShadowTransform };
        AddEyes(shadow, shadowBrush, blink);
        group.Children.Add(shadow);

        var ink = new LinearGradientBrush { MappingMode = BrushMappingMode.Absolute, StartPoint = new Point(0, 0), EndPoint = new Point(0, 150) };
        ink.GradientStops.Add(new GradientStop(p.InkTop, 0));
        ink.GradientStops.Add(new GradientStop(p.InkMiddle, .24));
        ink.GradientStops.Add(new GradientStop(p.InkBottom, 1));
        ink.Freeze();
        var eyes = new DrawingGroup { Transform = EyesTransform };
        AddEyes(eyes, ink, blink);
        group.Children.Add(eyes);

        // fixed 256 × 256 box, so the icon doesn't move whatever the drawing
        group.Children.Insert(0, BoxDrawing);
        if (blink is not null)
            return new DrawingImage(group);
        group.Freeze();
        var image = new DrawingImage(group);
        image.Freeze();
        return image;
    }

    private static void AddEyes(DrawingGroup target, Brush fill, WinkRig? rig)
    {
        if (rig is null)
        {
            target.Children.Add(new GeometryDrawing(fill, null, Eyes));
            return;
        }
        target.Children.Add(new GeometryDrawing(fill, null, OpenEye));
        var arc = new DrawingGroup { Transform = rig.Arc };
        arc.Children.Add(new GeometryDrawing(fill, null, ClosedEye));
        target.Children.Add(arc);
        var open = new DrawingGroup { Transform = rig.Open };
        open.Children.Add(new GeometryDrawing(fill, null, WinkOpen));
        target.Children.Add(open);
    }

    private static Transform EyesAt(double x, double y) => new MatrixTransform(.52, 0, 0, .52, x, y);

    // Icon bitmap at the requested size (tray, windows).
    internal static BitmapSource Render(ImageSource icon, int size)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
            dc.DrawImage(icon, new Rect(0, 0, size, size));
        var bitmap = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    // Icon for the Windows Forms tray.
    internal static System.Drawing.Icon TrayIcon(ImageSource icon, int size)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(Render(icon, size)));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        stream.Position = 0;
        using var bitmap = new System.Drawing.Bitmap(stream);
        IntPtr handle = bitmap.GetHicon();
        try
        {
            using var temporary = System.Drawing.Icon.FromHandle(handle);
            return (System.Drawing.Icon)temporary.Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);

    internal static (double H, double S, double L) ToHsl(Color c)
    {
        double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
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

    internal static Color FromHsl(double h, double s, double l)
    {
        h = ((h % 360) + 360) % 360 / 360;
        static double Channel(double p, double q, double t)
        {
            if (t < 0) t += 1;
            if (t > 1) t -= 1;
            return t < 1 / 6.0 ? p + (q - p) * 6 * t : t < .5 ? q : t < 2 / 3.0 ? p + (q - p) * (2 / 3.0 - t) * 6 : p;
        }
        double r, g, b;
        if (s == 0) r = g = b = l;
        else
        {
            double q = l < .5 ? l * (1 + s) : l + s - l * s, p = 2 * l - q;
            r = Channel(p, q, h + 1 / 3.0); g = Channel(p, q, h); b = Channel(p, q, h - 1 / 3.0);
        }
        return Color.FromRgb((byte)Math.Round(r * 255), (byte)Math.Round(g * 255), (byte)Math.Round(b * 255));
    }
}
