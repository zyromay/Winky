using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace Winky;

// What changed in this version: opens once after an update or a new run of the setup, for whoever already used Winky,
// and again from the tray or Settings, About. Nothing to accept here. For a new release, change Items.
internal sealed class WhatsNew : SoftWindow
{
    private static readonly (string Icon, string Title, string Text)[] Items =
    {
        ("M 5,5 H 13 V 13 H 5 Z M 7.5,2 V 5 M 10.5,2 V 5 M 7.5,13 V 16 M 10.5,13 V 16 M 2,7.5 H 5 M 2,10.5 H 5 M 13,7.5 H 16 M 13,10.5 H 16",
            "Much lighter on memory", "Uses up to 85% less RAM on 4K displays and far less memory and VRAM in the background, when opening the menu, and while tweaking Glass in Settings."),
        ("M 2,10 H 5 L 7.5,4 L 10.5,14 L 13,8 L 14.5,10 H 16",
            "Glass that rests when you do", "Stays smooth at 60+ fps over videos and scrolling pages, then slows to one check a second when the screen behind is still."),
        ("M 10,2 L 4,10 H 9 L 8,16 L 14,8 H 9 Z",
            "Faster start", "Opens in half the time and checks your GPU in a separate quick step on first launch, so the AI engines stay out of memory until you use them."),
        ("M 3,9.5 L 7,13.5 L 15,4.5",
            "Small fixes", "Before & after now frees its images when closed, copied phone photos stay upright, area screenshots handle screen edges cleanly, and link retries start fresh."),
    };

    // One quiet line after the news: where to talk about them.
    private TextBlock More()
    {
        var line = new TextBlock { FontSize = Small, Foreground = MutedBrush, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 14, 0, 0) };
        var link = new System.Windows.Documents.Hyperlink(new System.Windows.Documents.Run("Join the Discord")) { ToolTip = Links.Discord };
        link.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "AccentMark");
        link.Click += (_, _) => Links.Open(Links.Discord);
        line.Inlines.Add("Found a bug or have an idea? ");
        line.Inlines.Add(link);
        return line;
    }

    // next: what the main button does after closing (open the palette, start the tour); null leaves a single Done button.
    internal WhatsNew(WheelTheme theme, string? nextLabel = null, Action? next = null) : base(theme, "Winky • What's new", 600, 788)
    {
        var layout = new Grid { Margin = new Thickness(28, 24, 28, 24) };
        foreach (var height in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto })
            layout.RowDefinitions.Add(new RowDefinition { Height = height });
        Content = layout;
        layout.Children.Add(Header($"What's new in Winky {Updater.Current}", "Your styles and settings are still here."));

        var page = new StackPanel();
        page.Children.Add(Coffee());
        foreach (var (icon, title, text) in Items)
            page.Children.Add(Row(icon, title, text));
        page.Children.Add(More());
        var scroll = new ScrollViewer { Content = page, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false };
        Grid.SetRow(scroll, 1);
        layout.Children.Add(scroll);

        var buttons = new UniformGrid { Rows = 1, Margin = new Thickness(-5, 16, -5, 0) };
        Grid.SetRow(buttons, 2);
        layout.Children.Add(buttons);
        Button Add(string text, string style)
        {
            var button = new Button { Content = text, Margin = new Thickness(5, 0, 5, 0), Style = (Style)Resources[style], MinHeight = 44 * Zoom };
            buttons.Children.Add(button);
            return button;
        }
        var close = Add(next is null ? "Done" : "Close", next is null ? "Primary" : "Choice");
        close.IsCancel = true;
        close.IsDefault = next is null;
        close.Click += (_, _) => Close();
        if (next is not null)
        {
            var go = Add(nextLabel ?? "Open Winky", "Primary");
            go.IsDefault = true;
            go.Click += (_, _) => { Close(); next(); };
        }
    }

    private FrameworkElement Row(string icon, string title, string text)
    {
        var row = new DockPanel { Margin = new Thickness(2, 12, 6, 0) };
        row.Children.Add(new Border
        {
            Width = 34 * Zoom, Height = 34 * Zoom, CornerRadius = new CornerRadius(10), Background = (Brush)Resources["Raised"],
            VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 1, 14, 0),
            Child = new Viewbox
            {
                Width = 17 * Zoom, Height = 17 * Zoom,
                Child = new Path { Data = Geometry.Parse(icon), Width = 18, Height = 18, Stroke = MarkBrush, StrokeThickness = 1.6,
                    StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round }
            }
        });
        var words = new StackPanel();
        words.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        words.Children.Add(new TextBlock { Text = text, Foreground = MutedBrush, FontSize = Small, LineHeight = Small * 1.4, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 1, 0, 0) });
        row.Children.Add(words);
        return row;
    }

    // The card on top: Winky is free, and this is the way to help. Same world as the site: meadow by day, midnight for dark
    // styles, Space Grotesk, a pill button and a glossy mug that winks, in the color of the theme. Sizes are for a 544 px wide card.
    private FrameworkElement Coffee()
    {
        const string assets = "pack://application:,,,/Winky;component/Assets/News/";
        static SolidColorBrush Tone(byte r, byte g, byte b) => new(Color.FromRgb(r, g, b));
        static BitmapImage Read(string name, int decodeWidth)
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.UriSource = new Uri(assets + name);
            image.DecodePixelWidth = decodeWidth;
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.EndInit();
            image.Freeze();
            return image;
        }
        var ink = Dark ? Tone(255, 250, 243) : Tone(23, 19, 38);
        var paper = Dark ? Tone(23, 19, 48) : Brushes.White;
        var display = new FontFamily(new Uri(assets), "./#Winky Display");

        var lift = new TranslateTransform();
        var tilt = new RotateTransform(-8);
        var mug = new Canvas { Width = 520, Height = 480, RenderTransformOrigin = new Point(.42, .6), RenderTransform = new TransformGroup { Children = { tilt, lift } } };
        foreach (var source in new BitmapSource[] { Tinted(Read("mug.png", 360), Shades), Read("coffee.png", 360) })
        {
            var picture = new Image { Source = source, Width = 520, Height = 480 };
            RenderOptions.SetBitmapScalingMode(picture, BitmapScalingMode.HighQuality);
            mug.Children.Add(picture);
        }
        var blink = new ScaleTransform(1, 1, 75, 75);
        var face = new Canvas { RenderTransform = new MatrixTransform(.42, 0, 0, .42, 136, 256) };
        foreach (var (data, eye) in new[] { ("M75 0C33 0 0 33 0 75S33 150 75 150S150 117 150 75S117 0 75 0Z", true),
            ("M236 48Q302 18 372 48Q388 54 383 73L375 96Q371 107 357 101Q302 78 250 102Q237 108 231 94L224 72Q219 55 236 48Z", false) })
        {
            var part = new Path { Data = Geometry.Parse(data), Fill = new LinearGradientBrush(Shades.InkMiddle, Shades.InkBottom, 90) };
            if (eye)
                part.RenderTransform = blink;
            face.Children.Add(part);
        }
        mug.Children.Add(face);

        var steam = new Canvas { Width = 520, Height = 480, IsHitTestVisible = false };
        var wisps = new List<(Path Shape, TranslateTransform Rise)>();
        foreach (string data in new[] { "M 158,98 C 128,66 186,42 156,2", "M 216,92 C 184,52 250,24 214,-28", "M 272,98 C 244,66 300,42 272,2" })
        {
            var rise = new TranslateTransform();
            var wisp = new Path
            {
                Data = Geometry.Parse(data), StrokeThickness = 17, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, RenderTransform = rise,
                Stroke = new LinearGradientBrush(Color.FromArgb(0, 255, 255, 255), Color.FromArgb(235, 255, 255, 255), 90), Effect = new BlurEffect { Radius = 11 }
            };
            wisps.Add((wisp, rise));
            steam.Children.Add(wisp);
        }
        var cup = new Grid { Children = { steam, mug } };
        var scene = new Viewbox { Width = 216 * Zoom, Height = 200 * Zoom, Child = cup, HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(20 * Zoom, 0, 0, 6 * Zoom) };

        var words = new StackPanel { HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(246 * Zoom, 28 * Zoom, 0, 0) };
        words.Children.Add(new TextBlock { Text = "Winky is free.\nCoffee isn’t.", FontFamily = display, FontSize = 36 * Zoom, LineHeight = 36 * Zoom,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight, Foreground = ink });
        words.Children.Add(new TextBlock { Text = "If it saves you time, buy me one.", FontSize = 14 * Zoom, FontWeight = FontWeights.SemiBold, Foreground = ink, Margin = new Thickness(1, 9 * Zoom, 0, 14 * Zoom) });
        var support = new Button { Content = "Buy me a coffee", Style = (Style)Resources["Pill"], FontFamily = display, FontSize = 15.5 * Zoom, Height = 42 * Zoom,
            Padding = new Thickness(21 * Zoom, 0, 21 * Zoom, 3), Background = ink, Foreground = paper, HorizontalAlignment = HorizontalAlignment.Left, ToolTip = Links.Support };
        support.Click += (_, _) => Links.Open(Links.Support);
        words.Children.Add(support);

        var card = new Grid { Height = 236 * Zoom, Margin = new Thickness(0, 0, 0, 6) };
        var land = new Image { Source = Read(Dark ? "night.jpg" : "day.jpg", 720), Stretch = Stretch.UniformToFill, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom };
        RenderOptions.SetBitmapScalingMode(land, BitmapScalingMode.HighQuality);
        card.Children.Add(land);
        card.Children.Add(scene);
        card.Children.Add(words);
        card.SizeChanged += (_, e) => card.Clip = new RectangleGeometry(new Rect(e.NewSize), 18, 18);

        void Wink(int after = 0)
        {
            if (!SystemParameters.ClientAreaAnimation)
                return;
            var shut = new DoubleAnimationUsingKeyFrames { BeginTime = TimeSpan.FromMilliseconds(after), FillBehavior = FillBehavior.Stop };
            foreach (var (at, value) in new[] { (0, 1.0), (110, .12), (190, .12), (380, 1) })
                shut.KeyFrames.Add(new EasingDoubleKeyFrame(value, TimeSpan.FromMilliseconds(at), new QuadraticEase()));
            blink.BeginAnimation(ScaleTransform.ScaleYProperty, shut);
        }
        // As the objects on the site: a small lift and half the tilt.
        void Lift(bool up)
        {
            var time = TimeSpan.FromMilliseconds(SystemParameters.ClientAreaAnimation ? 360 : 0);
            var ease = new BackEase { Amplitude = .5, EasingMode = EasingMode.EaseOut };
            tilt.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(up ? -3 : -8, time) { EasingFunction = ease });
            lift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(up ? -12 : 0, time) { EasingFunction = ease });
            if (up)
                Wink();
        }
        foreach (var target in new UIElement[] { mug, support })
        {
            target.MouseEnter += (_, _) => Lift(true);
            target.MouseLeave += (_, _) => Lift(false);
        }
        mug.MouseLeftButtonDown += (_, _) => Wink();
        Loaded += (_, _) =>
        {
            Wink(900);
            if (!SystemParameters.ClientAreaAnimation)
                return;
            // The steam moves for a while, then rests.
            for (int i = 0; i < wisps.Count; i++)
            {
                DoubleAnimation Drift(double from, double to) => new(from, to, TimeSpan.FromMilliseconds(1500 + 250 * i))
                {
                    AutoReverse = true, RepeatBehavior = new RepeatBehavior(6), FillBehavior = FillBehavior.Stop, EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
                };
                wisps[i].Rise.BeginAnimation(TranslateTransform.YProperty, Drift(0, -16));
                wisps[i].Shape.BeginAnimation(OpacityProperty, Drift(1, .5));
            }
        };
        return card;
    }

    // The mug is drawn in Winky's violet. Each brightness takes the matching step of the icon's gradient in this theme,
    // so mug and icon always have the same color; the white highlights stay white.
    private static BitmapSource Tinted(BitmapSource source, GlossIcon.Palette shades)
    {
        static Color Dim(Color c, double by) => Color.FromRgb((byte)(c.R * by), (byte)(c.G * by), (byte)(c.B * by));
        var steps = new[] { (0, Dim(shades.Deep, .12)), (50, Dim(shades.Deep, .55)), (100, shades.Deep), (171, shades.Middle), (233, shades.Light), (255, Colors.White) };
        var map = new Color[256];
        for (int i = 0, step = 0; i < 256; i++)
        {
            if (i > steps[step + 1].Item1)
                step++;
            var (from, low) = steps[step];
            var (to, high) = steps[step + 1];
            double share = (i - from) / (double)(to - from);
            map[i] = Color.FromRgb((byte)(low.R + (high.R - low.R) * share), (byte)(low.G + (high.G - low.G) * share), (byte)(low.B + (high.B - low.B) * share));
        }
        var plain = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        int stride = plain.PixelWidth * 4;
        var pixels = new byte[stride * plain.PixelHeight];
        plain.CopyPixels(pixels, stride, 0);
        for (int i = 0; i < pixels.Length; i += 4)
        {
            var color = map[(pixels[i] * 29 + pixels[i + 1] * 150 + pixels[i + 2] * 77) >> 8];
            (pixels[i], pixels[i + 1], pixels[i + 2]) = (color.B, color.G, color.R);
        }
        var result = BitmapSource.Create(plain.PixelWidth, plain.PixelHeight, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
        result.Freeze();
        return result;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    // After an update Windows leaves a window opened by another program behind the others, blinking in the taskbar. This one
    // stays above every app until the user has been here and moves on; then it is a normal window again.
    internal void ShowInFront()
    {
        bool seen = false;
        Topmost = true;
        Activated += (_, _) => seen |= GetForegroundWindow() == new WindowInteropHelper(this).Handle;
        PreviewMouseDown += (_, _) => seen = true;
        Deactivated += (_, _) => { if (seen) Topmost = false; };
        Show();
        Activate();
    }
}
