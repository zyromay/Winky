using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Winky;

internal sealed class ResultPreview : Window
{
    public ResultPreview(BitmapSource before, BitmapSource after, FrameworkElement theme)
    {
        Title = "Winky · Before and after";
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Width = Math.Min(980, SystemParameters.WorkArea.Width * .92);
        Height = Math.Min(720, SystemParameters.WorkArea.Height * .9);
        MinWidth = 470;
        MinHeight = 340;
        UseLayoutRounding = true;
        FontFamily = new FontFamily("Segoe UI");
        foreach (string key in new[] { "WheelInk", "Accent", "AccentInk", "AccentSurface", "WheelBorder", "ChipBackground", "HubBackground", "SourceSurface", "PanelSurface" })
            Resources[key] = theme.FindResource(key);
        SetResourceReference(BackgroundProperty, "PanelSurface");
        SetResourceReference(ForegroundProperty, "WheelInk");
        System.Windows.Shell.WindowChrome.SetWindowChrome(this, new System.Windows.Shell.WindowChrome
        {
            CaptionHeight = 52, GlassFrameThickness = new Thickness(0), ResizeBorderThickness = new Thickness(6),
            UseAeroCaptionButtons = false
        });
        var root = new DockPanel { Margin = new Thickness(20, 12, 20, 16) };
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        var close = new Button { Style = (Style)theme.FindResource("PrimaryChip"), Content = "Done",
            IsCancel = true, Padding = new Thickness(18, 6, 18, 6) };
        System.Windows.Shell.WindowChrome.SetIsHitTestVisibleInChrome(close, true);
        DockPanel.SetDock(close, Dock.Right);
        header.Children.Add(close);
        header.Children.Add(new TextBlock { Text = "Before & after", FontSize = 21, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });

        var bar = new DockPanel { Margin = new Thickness(0, 14, 0, 0) };
        DockPanel.SetDock(bar, Dock.Bottom);
        root.Children.Add(bar);
        var choices = new StackPanel { Orientation = Orientation.Horizontal };
        DockPanel.SetDock(choices, Dock.Right);
        bar.Children.Add(choices);
        bar.Children.Add(new TextBlock { Text = "Drag to compare  ·  ← → to adjust", Opacity = .8, FontSize = 13, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });

        var viewport = new Grid { ClipToBounds = true, Background = new SolidColorBrush(Color.FromArgb(38, 128, 128, 128)) };
        root.Children.Add(viewport);
        var stage = new Grid { Background = CheckerboardBrush };
        var result = new Image { Source = after, Stretch = Stretch.Fill };
        var original = new Image { Source = before, Stretch = Stretch.Fill };
        stage.Children.Add(result);
        stage.Children.Add(original);
        var scroll = new ScrollViewer { Content = stage, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center, PanningMode = PanningMode.Both, Focusable = false };
        viewport.Children.Add(scroll);
        var divider = new Grid { Width = 42, HorizontalAlignment = HorizontalAlignment.Left, IsHitTestVisible = false };
        divider.Children.Add(new Border { Background = Brushes.White, Width = 2 });
        divider.Children.Add(new Border { Background = Brushes.White, CornerRadius = new CornerRadius(20), Height = 40, Width = 40,
            Child = new TextBlock { Text = "‹  ›", FontSize = 22, Foreground = Brushes.Black, FontWeight = FontWeights.Bold,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } });
        divider.Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 9, ShadowDepth = 1, Opacity = .5 };
        viewport.Children.Add(divider);
        foreach (bool left in new[] { true, false })
            viewport.Children.Add(new Border { Background = new SolidColorBrush(Color.FromArgb(205, 20, 14, 32)),
                CornerRadius = new CornerRadius(12), Padding = new Thickness(12, 5, 12, 6), Margin = new Thickness(14),
                HorizontalAlignment = left ? HorizontalAlignment.Left : HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
                IsHitTestVisible = false, Child = new TextBlock { Text = left ? "Before" : "After", Foreground = Brushes.White,
                    FontWeight = FontWeights.SemiBold, FontSize = 13 } });

        double zoom = 1;
        var slider = new Slider { Minimum = 0, Maximum = 100, Value = 50, SmallChange = 2, LargeChange = 10,
            Opacity = 0, Height = 1, IsHitTestVisible = false };
        System.Windows.Automation.AutomationProperties.SetName(slider, "Before and after divider");
        viewport.Children.Add(slider);
        var clip = new RectangleGeometry();
        original.Clip = clip;
        void Split()
        {
            if (!stage.IsArrangeValid || stage.ActualWidth <= 0) return;
            var origin = stage.TranslatePoint(new Point(), viewport);
            double x = Math.Max(0, origin.X) + Math.Min(stage.ActualWidth, scroll.ViewportWidth) * slider.Value / 100;
            divider.RenderTransform = new TranslateTransform(x - 21, 0);
            clip.Rect = new Rect(0, 0, Math.Max(0, x - origin.X), stage.ActualHeight);
        }
        void Resize()
        {
            double fit = Math.Min(viewport.ActualWidth / before.PixelWidth, viewport.ActualHeight / before.PixelHeight);
            stage.Width = Math.Floor(before.PixelWidth * fit * zoom);
            stage.Height = Math.Floor(before.PixelHeight * fit * zoom);
        }
        viewport.SizeChanged += (_, e) => { viewport.Clip = new RectangleGeometry(new Rect(e.NewSize), 14, 14); Resize(); };
        stage.SizeChanged += (_, _) => Split();
        scroll.ScrollChanged += (_, _) => Split();
        slider.ValueChanged += (_, _) => Split();
        stage.Cursor = System.Windows.Input.Cursors.SizeWE;
        void Drag(double x)
        {
            double start = Math.Max(0, stage.TranslatePoint(new Point(), viewport).X);
            slider.Value = Math.Clamp(100 * (x - start) / Math.Max(1, Math.Min(stage.ActualWidth, scroll.ViewportWidth)), 0, 100);
        }
        stage.MouseLeftButtonDown += (_, e) => { slider.Focus(); stage.CaptureMouse(); Drag(e.GetPosition(viewport).X); e.Handled = true; };
        stage.MouseMove += (_, e) => { if (stage.IsMouseCaptured) Drag(e.GetPosition(viewport).X); };
        stage.MouseLeftButtonUp += (_, _) => stage.ReleaseMouseCapture();
        Loaded += (_, _) => { Split(); slider.Focus(); };
        foreach (int factor in new[] { 1, 2, 3 })
        {
            var choice = new RadioButton { Style = (Style)theme.FindResource("FormatChip"), GroupName = "Zoom",
                Content = factor == 1 ? "Fit" : $"{factor}×", IsChecked = factor == 1, Padding = new Thickness(14, 6, 14, 6) };
            choice.Checked += (_, _) =>
            {
                zoom = factor;
                Resize();
                scroll.ScrollToHorizontalOffset(Math.Max(0, (stage.Width - viewport.ActualWidth) / 2));
                scroll.ScrollToVerticalOffset(Math.Max(0, (stage.Height - viewport.ActualHeight) / 2));
                slider.Focus();
            };
            choices.Children.Add(choice);
        }
        Content = root;
    }

    internal static BitmapSource Load(string path, PhotoshopTransfer? crop = null)
    {
        using var stream = File.OpenRead(path);
        var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.OnDemand).Frames[0];
        int width = frame.PixelWidth, height = frame.PixelHeight;
        int orientation = Converter.Orientation(frame);
        stream.Position = 0;
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = stream;
        if (width >= height)
            image.DecodePixelWidth = Math.Min(1600, width);
        else
            image.DecodePixelHeight = Math.Min(1600, height);
        image.EndInit();
        var upright = Converter.Upright(image, orientation);
        if (crop != null)
        {
            double scale = (double)upright.PixelWidth / (orientation is >= 5 and <= 8 ? height : width);
            int x = Math.Clamp((int)Math.Round(crop.Left * scale), 0, upright.PixelWidth - 1);
            int y = Math.Clamp((int)Math.Round(crop.Top * scale), 0, upright.PixelHeight - 1);
            upright = new CroppedBitmap(upright, new Int32Rect(x, y,
                Math.Clamp((int)Math.Round(crop.Size.Width * scale), 1, upright.PixelWidth - x),
                Math.Clamp((int)Math.Round(crop.Size.Height * scale), 1, upright.PixelHeight - y)));
        }
        upright.Freeze();
        return upright;
    }

    private static readonly Brush CheckerboardBrush = CreateCheckerboard();

    private static Brush CreateCheckerboard()
    {
        var squares = new DrawingGroup();
        squares.Children.Add(new GeometryDrawing(new SolidColorBrush(Color.FromRgb(66, 62, 76)), null, new RectangleGeometry(new Rect(0, 0, 20, 20))));
        squares.Children.Add(new GeometryDrawing(new SolidColorBrush(Color.FromRgb(77, 73, 87)), null, new RectangleGeometry(new Rect(0, 0, 10, 10))));
        squares.Children.Add(new GeometryDrawing(new SolidColorBrush(Color.FromRgb(77, 73, 87)), null, new RectangleGeometry(new Rect(10, 10, 10, 10))));
        squares.Freeze();
        var brush = new DrawingBrush(squares) { TileMode = TileMode.Tile, ViewportUnits = BrushMappingMode.Absolute, Viewport = new Rect(0, 0, 20, 20) };
        RenderOptions.SetCachingHint(brush, CachingHint.Cache);
        brush.Freeze();
        return brush;
    }
}
