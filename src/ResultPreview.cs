using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Winky;

internal sealed class ResultPreview : Window
{
    // The theme comes from the palette: same colors, same rounded chips, no stock Windows controls.
    public ResultPreview(BitmapSource before, BitmapSource after, FrameworkElement theme)
    {
        Title = "Winky · Before and after";
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Width = Math.Min(880, SystemParameters.WorkArea.Width * 0.92);
        Height = Math.Min(600, SystemParameters.WorkArea.Height * 0.9);
        UseLayoutRounding = true;
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 14;
        foreach (string key in new[] { "WheelInk", "Accent", "AccentInk", "AccentSurface", "WheelBorder", "ChipBackground", "HubBackground", "SourceSurface" })
            if (theme.TryFindResource(key) is object value)
                Resources[key] = value;
        SetResourceReference(BackgroundProperty, "HubBackground");
        SetResourceReference(ForegroundProperty, "WheelInk");
        var root = new DockPanel { Margin = new Thickness(16) };
        var tools = new DockPanel { LastChildFill = false };
        DockPanel.SetDock(tools, Dock.Bottom);
        root.Children.Add(tools);
        var columns = new Grid { Margin = new Thickness(0, 0, 0, 12) };
        columns.ColumnDefinitions.Add(new ColumnDefinition());
        columns.ColumnDefinitions.Add(new ColumnDefinition());
        root.Children.Add(columns);

        int scaleChoice = 1;
        var left = AddImage("Original", before, 0);
        var right = AddImage("Background removed", after, 1);

        // zoom as rounded chips (it was a stock square ComboBox)
        var chip = (Style)theme.FindResource("FormatChip");
        var zoomChoices = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        System.Windows.Automation.AutomationProperties.SetName(zoomChoices, "Preview zoom");
        foreach (int scale in new[] { 1, 2, 3 })
        {
            var choice = new RadioButton
            {
                Style = chip, GroupName = "Zoom", Content = scale == 1 ? "Fit" : $"{scale * 100}%",
                FontSize = 13.5, Padding = new Thickness(12, 5, 12, 5), IsChecked = scale == 1
            };
            choice.Checked += (_, _) => { scaleChoice = scale; Resize(left); Resize(right); };
            zoomChoices.Children.Add(choice);
        }
        tools.Children.Add(new TextBlock { Text = "Zoom", Opacity = 0.75, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 6, 0) });
        tools.Children.Add(zoomChoices);
        var close = new Button
        {
            Style = (Style)theme.FindResource("PrimaryChip"), Content = "Close", IsCancel = true,
            FontSize = 13.5, Padding = new Thickness(20, 6, 20, 6)
        };
        close.Click += (_, _) => Close();
        DockPanel.SetDock(close, Dock.Right);
        tools.Children.Add(close);
        Content = root;

        (ScrollViewer Scroll, Image Image) AddImage(string title, ImageSource image, int column)
        {
            var panel = new DockPanel { Margin = new Thickness(5) };
            Grid.SetColumn(panel, column);
            columns.Children.Add(panel);
            var label = new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, Margin = new Thickness(2, 0, 0, 8) };
            DockPanel.SetDock(label, Dock.Top);
            panel.Children.Add(label);
            var photo = new Image { Source = image, Stretch = Stretch.Uniform };
            System.Windows.Automation.AutomationProperties.SetName(photo, title);
            var scroll = new ScrollViewer
            {
                Background = CheckerboardBrush,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Content = photo
            };
            // rounded frame around each picture, like the palette's cards
            var frame = new Border { CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(1), Child = scroll };
            frame.SetResourceReference(Border.BorderBrushProperty, "WheelBorder");
            scroll.SizeChanged += (_, e) =>
            {
                var clip = new RectangleGeometry(new Rect(e.NewSize), 11, 11);
                clip.Freeze();
                scroll.Clip = clip;
            };
            panel.Children.Add(frame);
            scroll.SizeChanged += (_, _) => Resize((scroll, photo));
            return (scroll, photo);
        }

        void Resize((ScrollViewer Scroll, Image Image) view)
        {
            int scale = scaleChoice;
            view.Image.Width = Math.Max(1, view.Scroll.ActualWidth - 20) * scale;
            view.Image.Height = Math.Max(1, view.Scroll.ActualHeight - 20) * scale;
        }
    }

    internal static BitmapSource Load(string path)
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
        upright.Freeze();
        return upright;
    }

    private static readonly Brush CheckerboardBrush = CreateCheckerboard();

    private static Brush CreateCheckerboard()
    {
        var squares = new DrawingGroup();
        squares.Children.Add(new GeometryDrawing(Brushes.Gainsboro, null, new RectangleGeometry(new Rect(0, 0, 20, 20))));
        squares.Children.Add(new GeometryDrawing(Brushes.WhiteSmoke, null, new RectangleGeometry(new Rect(0, 0, 10, 10))));
        squares.Children.Add(new GeometryDrawing(Brushes.WhiteSmoke, null, new RectangleGeometry(new Rect(10, 10, 10, 10))));
        squares.Freeze();
        var brush = new DrawingBrush(squares) { TileMode = TileMode.Tile, ViewportUnits = BrushMappingMode.Absolute, Viewport = new Rect(0, 0, 20, 20) };
        RenderOptions.SetCachingHint(brush, CachingHint.Cache);
        brush.Freeze();
        return brush;
    }
}
