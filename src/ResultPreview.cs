using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace LucaUtils;

internal sealed class ResultPreview : Window
{
    public ResultPreview(BitmapSource before, BitmapSource after)
    {
        Title = "Winky · Before and after";
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Width = Math.Min(880, SystemParameters.WorkArea.Width * 0.92);
        Height = Math.Min(600, SystemParameters.WorkArea.Height * 0.9);
        Background = SystemColors.WindowBrush;
        Foreground = SystemColors.WindowTextBrush;
        var root = new DockPanel { Margin = new Thickness(16) };
        var tools = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        DockPanel.SetDock(tools, Dock.Bottom);
        root.Children.Add(tools);
        var columns = new Grid { Margin = new Thickness(0, 0, 0, 12) };
        columns.ColumnDefinitions.Add(new ColumnDefinition());
        columns.ColumnDefinitions.Add(new ColumnDefinition());
        root.Children.Add(columns);

        var zoom = new ComboBox { Margin = new Thickness(8, 0, 12, 0), MinWidth = 90 };
        System.Windows.Automation.AutomationProperties.SetName(zoom, "Preview zoom");
        zoom.Items.Add("Fit");
        zoom.Items.Add("200%");
        zoom.Items.Add("300%");
        zoom.SelectedIndex = 0;
        var left = AddImage("Original", before, 0);
        var right = AddImage("Background removed", after, 1);
        zoom.SelectionChanged += (_, _) => { Resize(left); Resize(right); };
        tools.Children.Add(new TextBlock { Text = "Zoom", VerticalAlignment = VerticalAlignment.Center });
        tools.Children.Add(zoom);
        var close = new Button { Content = "Close", Padding = new Thickness(12, 3, 12, 3), IsCancel = true };
        tools.Children.Add(close);
        Content = root;

        (ScrollViewer Scroll, Image Image) AddImage(string title, ImageSource image, int column)
        {
            var panel = new DockPanel { Margin = new Thickness(5) };
            Grid.SetColumn(panel, column);
            columns.Children.Add(panel);
            var label = new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) };
            DockPanel.SetDock(label, Dock.Top);
            panel.Children.Add(label);
            var photo = new Image { Source = image, Stretch = Stretch.Uniform };
            System.Windows.Automation.AutomationProperties.SetName(photo, title);
            var scroll = new ScrollViewer
            {
                Background = Checkerboard(),
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Content = photo
            };
            panel.Children.Add(scroll);
            scroll.SizeChanged += (_, _) => Resize((scroll, photo));
            return (scroll, photo);
        }

        void Resize((ScrollViewer Scroll, Image Image) view)
        {
            int scale = Math.Max(1, zoom.SelectedIndex + 1);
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

    private static Brush Checkerboard()
    {
        var squares = new DrawingGroup();
        squares.Children.Add(new GeometryDrawing(Brushes.Gainsboro, null, new RectangleGeometry(new Rect(0, 0, 20, 20))));
        squares.Children.Add(new GeometryDrawing(Brushes.WhiteSmoke, null, new RectangleGeometry(new Rect(0, 0, 10, 10))));
        squares.Children.Add(new GeometryDrawing(Brushes.WhiteSmoke, null, new RectangleGeometry(new Rect(10, 10, 10, 10))));
        return new DrawingBrush(squares) { TileMode = TileMode.Tile, ViewportUnits = BrushMappingMode.Absolute, Viewport = new Rect(0, 0, 20, 20) };
    }
}
