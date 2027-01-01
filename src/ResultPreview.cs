using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Winky;

internal sealed class ResultPreview : Window
{
    // Reads both photos off the UI thread. Upscaled: more pixels are kept, since the fine detail is the whole point.
    internal static async Task<ResultPreview> OpenAsync(string source, string output, PhotoshopTransfer? crop, bool upscaled, FrameworkElement theme)
    {
        var before = LoadAnyAsync(source, crop, MaxSide);
        var after = LoadAnyAsync(output, null, upscaled ? MaxUpscaledSide : MaxSide);
        await Task.WhenAll(before, after);
        PixelSize? small = null, large = null;
        if (upscaled)
        {
            small = await Converter.MeasureAsync(source);
            large = await Converter.MeasureAsync(output);
        }
        return new ResultPreview(before.Result, after.Result, theme, upscaled, small, large);
    }

    private ResultPreview(BitmapSource before, BitmapSource after, FrameworkElement theme, bool upscaled, PixelSize? small, PixelSize? large)
    {
        Title = "Winky · Before and after";
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Width = Math.Min(980, SystemParameters.WorkArea.Width * .92);
        Height = Math.Min(720, SystemParameters.WorkArea.Height * .9);
        MinWidth = 470;
        MinHeight = 340;
        UseLayoutRounding = true;
        FontFamily = new FontFamily("Segoe UI");
        foreach (string key in new[] { "WheelInk", "Accent", "AccentInk", "AccentSurface", "AccentGlass", "ButtonEdge", "ButtonCorners", "WheelBorder", "ChipBackground", "HubBackground", "SourceSurface", "PanelSurface" })
            Resources[key] = theme.FindResource(key);
        if (theme.TryFindResource(typeof(ToolTip)) is Style tip)
            Resources[typeof(ToolTip)] = tip;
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
            IsCancel = true, Padding = new Thickness(18, 6, 18, 6), Margin = new Thickness(4, 4, 0, 4) };
        System.Windows.Shell.WindowChrome.SetIsHitTestVisibleInChrome(close, true);
        DockPanel.SetDock(close, Dock.Right);
        header.Children.Add(close);
        header.Children.Add(new TextBlock { Text = "Before & after", FontSize = 21, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });

        var bar = new DockPanel { Margin = new Thickness(0, 14, 0, 0) };
        DockPanel.SetDock(bar, Dock.Bottom);
        root.Children.Add(bar);
        var tools = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, -4, 0) };
        DockPanel.SetDock(tools, Dock.Right);
        bar.Children.Add(tools);
        bar.Children.Add(new TextBlock { Text = "Drag the handle to compare  ·  Scroll to zoom  ·  Drag the photo to move it", Opacity = .75, FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 12, 0) });

        // No scroll bars: the photo is moved by dragging it, zoomed with the wheel around the pointer.
        viewport = new Grid { ClipToBounds = true, Background = new SolidColorBrush(Color.FromArgb(38, 128, 128, 128)) };
        root.Children.Add(viewport);
        stage = new Grid { Background = CheckerboardBrush, RenderTransform = pan };
        var result = new Image { Source = after, Stretch = Stretch.Fill, Clip = resultClip };
        RenderOptions.SetBitmapScalingMode(result, BitmapScalingMode.HighQuality);
        var original = new Image { Source = before, Stretch = Stretch.Fill, Clip = clip };
        RenderOptions.SetBitmapScalingMode(original, BitmapScalingMode.HighQuality);
        stage.Children.Add(result);
        stage.Children.Add(original);
        var canvas = new Canvas();
        canvas.Children.Add(stage);
        viewport.Children.Add(canvas);
        photo = new Size(before.PixelWidth, before.PixelHeight);

        var divider = new Grid { Width = 44, HorizontalAlignment = HorizontalAlignment.Left, IsHitTestVisible = false, RenderTransform = dividerShift };
        divider.Children.Add(new Border { Background = Brushes.White, Width = 2 });
        divider.Children.Add(new Border { Background = Brushes.White, CornerRadius = new CornerRadius(20), Height = 40, Width = 40,
            Child = new System.Windows.Shapes.Path { Data = Geometry.Parse("M 6,1 L 1,6 L 6,11 M 14,1 L 19,6 L 14,11"), Stroke = new SolidColorBrush(Color.FromRgb(25, 13, 38)),
                StrokeThickness = 2, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } });
        divider.Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 9, ShadowDepth = 1, Opacity = .5 };
        viewport.Children.Add(divider);
        Border Tag(string text, HorizontalAlignment side) => new()
        {
            Background = new SolidColorBrush(Color.FromArgb(205, 20, 14, 32)), CornerRadius = new CornerRadius(12), Padding = new Thickness(12, 5, 12, 6),
            Margin = new Thickness(14), HorizontalAlignment = side, VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = false,
            Child = new TextBlock { Text = text, Foreground = Brushes.White, FontWeight = FontWeights.SemiBold, FontSize = 13 }
        };
        viewport.Children.Add(beforeTag = Tag(Label("Before", small), HorizontalAlignment.Left));
        viewport.Children.Add(afterTag = Tag(Label("After", large), HorizontalAlignment.Right));

        static string Label(string text, PixelSize? size) => size is { } known ? $"{text} · {known.Width} × {known.Height} px" : text;

        // Invisible, for the keyboard and screen readers: the divider's position.
        slider = new Slider { Minimum = 0, Maximum = 100, Value = 50, SmallChange = 2, LargeChange = 10, Opacity = 0, Height = 1, IsHitTestVisible = false };
        System.Windows.Automation.AutomationProperties.SetName(slider, "Before and after divider");
        viewport.Children.Add(slider);
        slider.ValueChanged += (_, _) => Split();
        viewport.SizeChanged += (_, e) => { viewport.Clip = new RectangleGeometry(new Rect(e.NewSize), 14, 14); PlacePhoto(); };
        viewport.MouseLeftButtonDown += Press;
        viewport.MouseMove += Move;
        viewport.MouseLeftButtonUp += (_, _) => viewport.ReleaseMouseCapture();
        viewport.LostMouseCapture += (_, _) => drag = DragKind.None;
        viewport.MouseWheel += (_, e) => { ZoomTo(zoom * Math.Pow(1.2, e.Delta / 120.0), e.GetPosition(viewport)); e.Handled = true; };

        Button Step(string text, string name, double factor)
        {
            var button = new Button { Style = (Style)theme.FindResource("Chip"), Content = text, Width = 38, Padding = new Thickness(0, 6, 0, 6), ToolTip = name };
            System.Windows.Automation.AutomationProperties.SetName(button, name);
            button.Click += (_, _) => ZoomTo(zoom * factor, Middle);
            return button;
        }
        fit = new Button { Style = (Style)theme.FindResource("Chip"), Content = "Fit", Padding = new Thickness(14, 6, 14, 6), ToolTip = "Fit the window (0)" };
        fit.Click += (_, _) => { ZoomTo(1, Middle); slider.Focus(); };
        percent = new TextBox { Style = (Style)theme.FindResource("SizeBox"), FontSize = 15, Margin = new Thickness(4), ToolTip = "Type a zoom from 100 to 800%. 100% fits the window." };
        System.Windows.Automation.AutomationProperties.SetName(percent, "Zoom percent");
        percent.GotKeyboardFocus += (_, _) => percent.SelectAll();
        percent.PreviewMouseLeftButtonDown += (_, e) => { if (!percent.IsKeyboardFocusWithin) { percent.Focus(); e.Handled = true; } };
        percent.LostKeyboardFocus += (_, _) => CommitPercent();
        percent.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) CommitPercent();
            else if (e.Key == Key.Escape) ShowZoom();
            else return;
            slider.Focus();
            e.Handled = true;
        };
        foreach (UIElement item in new UIElement[] { fit, Step("−", "Zoom out", 1 / 1.25), percent, Step("+", "Zoom in", 1.25) })
            tools.Children.Add(item);
        ShowZoom();
        PreviewKeyDown += Keys;
        Loaded += (_, _) =>
        {
            PlacePhoto();
            // With the whole photo in view both sides are shrunk and look alike: an upscaled one opens closer, never past its real pixels.
            if (upscaled && double.IsFinite(stage.Width) && stage.Width > 0)
                ZoomTo(Math.Min(2, after.PixelWidth / (stage.Width * VisualTreeHelper.GetDpi(this).DpiScaleX)), Middle);
            slider.Focus();
        };
        Content = root;
    }

    private const double MaxZoom = 8;
    private enum DragKind { None, Divider, Photo }

    private readonly Grid viewport, stage;
    private readonly Slider slider;
    private readonly TextBox percent;
    private readonly Button fit;
    private readonly Border beforeTag, afterTag;
    private readonly Size photo;
    private readonly TranslateTransform pan = new(), dividerShift = new();
    private readonly RectangleGeometry clip = new(), resultClip = new();
    private double zoom = 1;
    private DragKind drag;
    private Point grabbed;

    private Point Middle => new(viewport.ActualWidth / 2, viewport.ActualHeight / 2);
    // The part of the photo in view: the divider travels across it, whatever the zoom.
    private double ViewStart => Math.Max(0, pan.X);
    private double ViewWidth => Math.Max(1, Math.Min(stage.Width, viewport.ActualWidth));
    private double DividerX => ViewStart + ViewWidth * slider.Value / 100;

    // Zoom 1 fits the window; the point under the pointer stays where it is.
    private void ZoomTo(double value, Point around)
    {
        if (!double.IsFinite(value))
            return;
        value = Math.Clamp(value, 1, MaxZoom);
        double change = value / zoom;
        zoom = value;
        pan.X = around.X - (around.X - pan.X) * change;
        pan.Y = around.Y - (around.Y - pan.Y) * change;
        PlacePhoto();
        ShowZoom();
    }

    private void PlacePhoto()
    {
        if (viewport.ActualWidth <= 0 || viewport.ActualHeight <= 0)
            return;
        double scale = Math.Min(viewport.ActualWidth / photo.Width, viewport.ActualHeight / photo.Height) * zoom;
        stage.Width = photo.Width * scale;
        stage.Height = photo.Height * scale;
        pan.X = Keep(pan.X, stage.Width, viewport.ActualWidth);
        pan.Y = Keep(pan.Y, stage.Height, viewport.ActualHeight);
        Split();

        // Smaller than the window: centered. Larger: never dragged past its own edges.
        static double Keep(double at, double size, double room) => size <= room ? (room - size) / 2 : Math.Clamp(at, room - size, 0);
    }

    private void Split()
    {
        if (double.IsNaN(stage.Width))
            return;
        double x = DividerX;
        dividerShift.X = x - 22;
        clip.Rect = new Rect(0, 0, Math.Clamp(x - pan.X, 0, stage.Width), stage.Height);
        // Each photo only on its own side: through a transparent original the result would show.
        resultClip.Rect = new Rect(clip.Rect.Width, 0, stage.Width - clip.Rect.Width, stage.Height);
        beforeTag.Visibility = x > beforeTag.ActualWidth + 28 ? Visibility.Visible : Visibility.Hidden;
        afterTag.Visibility = viewport.ActualWidth - x > afterTag.ActualWidth + 28 ? Visibility.Visible : Visibility.Hidden;
    }

    private void Press(object sender, MouseButtonEventArgs e)
    {
        slider.Focus();
        var at = e.GetPosition(viewport);
        if (e.ClickCount == 2)
        {
            ZoomTo(zoom > 1 ? 1 : 2, at);
            return;
        }
        // With the whole photo in view there is nothing to move: anywhere drags the divider.
        drag = zoom <= 1 || Math.Abs(at.X - DividerX) <= 24 ? DragKind.Divider : DragKind.Photo;
        grabbed = drag == DragKind.Photo ? at : new Point(Math.Abs(at.X - DividerX) <= 24 ? at.X - DividerX : 0, 0);
        viewport.CaptureMouse();
        Move(sender, e);
        e.Handled = true;
    }

    private void Move(object sender, MouseEventArgs e)
    {
        var at = e.GetPosition(viewport);
        if (drag == DragKind.Divider)
            slider.Value = Math.Clamp(100 * (at.X - grabbed.X - ViewStart) / ViewWidth, 0, 100);
        else if (drag == DragKind.Photo)
        {
            pan.X += at.X - grabbed.X;
            pan.Y += at.Y - grabbed.Y;
            grabbed = at;
            PlacePhoto();
        }
        viewport.Cursor = drag == DragKind.Photo || drag == DragKind.None && zoom > 1 && Math.Abs(at.X - DividerX) > 24 ? Cursors.SizeAll : Cursors.SizeWE;
    }

    // Left and right move the divider (the slider does it); up and down move a zoomed photo; + − 0 zoom.
    private void Keys(object sender, KeyEventArgs e)
    {
        if (percent.IsKeyboardFocusWithin)
            return;
        switch (e.Key)
        {
            case Key.OemPlus or Key.Add: ZoomTo(zoom * 1.25, Middle); break;
            case Key.OemMinus or Key.Subtract: ZoomTo(zoom / 1.25, Middle); break;
            case Key.D0 or Key.NumPad0: ZoomTo(1, Middle); break;
            case Key.Up or Key.Down when zoom > 1:
                pan.Y += e.Key == Key.Up ? 40 : -40;
                PlacePhoto();
                break;
            default: return;
        }
        e.Handled = true;
    }

    private void CommitPercent()
    {
        if (int.TryParse(percent.Text.Trim().TrimEnd('%').Trim(), out int value) && value != (int)Math.Round(zoom * 100))
            ZoomTo(value / 100.0, Middle);
        ShowZoom();
    }

    private void ShowZoom()
    {
        percent.Text = $"{Math.Round(zoom * 100)}%";
        fit.IsEnabled = zoom > 1;
    }

    private const int MaxSide = 3000; // enough detail to zoom in without holding two full photos in memory

    private const int MaxUpscaledSide = 6000;

    // What Windows cannot read by itself (WebP without its extension, PSD, HEIC…) goes through a PNG made by Convert.
    private static async Task<BitmapSource> LoadAnyAsync(string path, PhotoshopTransfer? crop, int maxSide)
    {
        try
        {
            return await Task.Run(() => Load(path, crop, maxSide));
        }
        catch (Exception error) when (error is NotSupportedException or FileFormatException or ArgumentException or InvalidOperationException
            or OverflowException or System.Runtime.InteropServices.COMException)
        {
            string copy = Path.Combine(Path.GetTempPath(), $"winky-compare-{Guid.NewGuid():N}.png");
            try
            {
                await Converter.ConvertAsync(path, "png", null, copy);
                return await Task.Run(() => Load(copy, crop, maxSide));
            }
            finally
            {
                ExternalTools.Delete(copy);
            }
        }
    }

    internal static BitmapSource Load(string path, PhotoshopTransfer? crop = null, int maxSide = MaxSide)
    {
        using var stream = File.OpenRead(path);
        var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.OnDemand);
        if (decoder is IconBitmapDecoder)
        {
            // An icon is at most 256 px: its largest picture as it is.
            BitmapSource icon = new WriteableBitmap(Converter.MainFrame(decoder));
            if (crop != null)
                icon = new CroppedBitmap(icon, new Int32Rect(crop.Left, crop.Top, crop.Size.Width, crop.Size.Height));
            icon.Freeze();
            return icon;
        }
        var frame = decoder.Frames[0];
        int width = frame.PixelWidth, height = frame.PixelHeight;
        int orientation = Converter.Orientation(frame);
        stream.Position = 0;
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = stream;
        if (width >= height)
            image.DecodePixelWidth = Math.Min(maxSide, width);
        else
            image.DecodePixelHeight = Math.Min(maxSide, height);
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
