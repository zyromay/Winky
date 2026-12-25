using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace Winky;

// What changed in this version: opens once after an update or a new run of the setup, for whoever already used Winky,
// and again from the tray or Settings, About. Nothing to accept here. For a new release, change Items and the two photos.
internal sealed class WhatsNew : SoftWindow
{
    private static readonly (string Icon, string Title, string Text)[] Items =
    {
        ("M 2,7 V 2 H 7 M 11,2 H 16 V 7 M 16,11 V 16 H 11 M 7,16 H 2 V 11 M 6,12 L 12,6 M 8,6 H 12 V 10",
            "More natural upscaling", "WinkyUpscaler V2 makes faces, hair and text look more natural, and blurry photos come out clearer. It is also faster."),
        ("M 10,1 L 3,10 H 8.5 L 8,17 L 15,8 H 9.5 Z",
            "Much faster Remove background", "A new engine gives the same result with far less graphics memory: about a second per photo on a GTX 1660 Ti."),
        ("M 9,1 V 17 M 6,5 L 2,9 L 6,13 M 12,5 L 16,9 L 12,13",
            "Before & after for upscaling", "Select Compare on the result, then drag the handle or zoom in to check the detail."),
        ("M 2,3 H 16 V 15 H 2 Z M 2,12 L 6.5,8 L 10,11.5 L 12,9.5 L 16,13",
            "Much larger photos", "Upscale to 500 megapixels, up from 150, if your PC has enough memory."),
        ("M 3,9.5 L 7,13.5 L 15,4.5",
            "Smoother all around", "Your PC stays responsive while Winky works, and buttons and tips look tidier."),
    };

    private readonly RectangleGeometry clip = new();
    private readonly TranslateTransform shift = new();
    private readonly Slider slider = new() { Minimum = 0, Maximum = 100, Value = 50, SmallChange = 2, LargeChange = 10, Opacity = 0, Height = 1, IsHitTestVisible = false };

    // next: what the main button does after closing (open the palette, start the tour); null leaves a single Done button.
    internal WhatsNew(WheelTheme theme, string? nextLabel = null, Action? next = null) : base(theme, "Winky • What's new", 600, 744)
    {
        var layout = new Grid { Margin = new Thickness(28, 24, 28, 24) };
        foreach (var height in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto })
            layout.RowDefinitions.Add(new RowDefinition { Height = height });
        Content = layout;
        layout.Children.Add(Header($"What's new in Winky {Updater.Current}", "Your styles and settings are still here."));

        var page = new StackPanel();
        page.Children.Add(Photo());
        page.Children.Add(new TextBlock { Text = "Drag to compare. The same photo before and after upscaling 4× with Detailed.", Foreground = MutedBrush, FontSize = Small,
            Margin = new Thickness(2, 8, 0, 4), TextWrapping = TextWrapping.Wrap });
        foreach (var (icon, title, text) in Items)
            page.Children.Add(Row(icon, title, text));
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

    // The divider follows the pointer from anywhere on the photo; arrows move it from the keyboard.
    private FrameworkElement Photo()
    {
        static BitmapImage Read(string name) => new(new Uri($"pack://application:,,,/Winky;component/Assets/{name}"));
        var area = new Grid { Height = 231 * Zoom, Background = Brushes.Transparent, Cursor = Cursors.SizeWE };
        var after = new Image { Source = Read("news-after.jpg"), Stretch = Stretch.UniformToFill };
        var before = new Image { Source = Read("news-before.jpg"), Stretch = Stretch.UniformToFill, Clip = clip };
        foreach (var image in new[] { after, before })
        {
            image.HorizontalAlignment = HorizontalAlignment.Center;
            image.VerticalAlignment = VerticalAlignment.Center;
            RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
        }
        area.Children.Add(after);
        area.Children.Add(before);
        var divider = new Grid { Width = 36, HorizontalAlignment = HorizontalAlignment.Left, IsHitTestVisible = false, RenderTransform = shift };
        divider.Children.Add(new Border { Background = Brushes.White, Width = 2 });
        divider.Children.Add(new Border
        {
            Background = Brushes.White, CornerRadius = new CornerRadius(17), Width = 34, Height = 34, VerticalAlignment = VerticalAlignment.Center,
            Child = new Path { Data = Geometry.Parse("M 5,1 L 1,5 L 5,9 M 11,1 L 15,5 L 11,9"), Stroke = new SolidColorBrush(Color.FromRgb(25, 13, 38)), StrokeThickness = 1.8,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
        });
        area.Children.Add(divider);
        AutomationProperties.SetName(slider, "Before and after divider");
        area.Children.Add(slider);

        void Place()
        {
            double x = area.ActualWidth * slider.Value / 100;
            shift.X = x - 18;
            clip.Rect = new Rect(0, 0, Math.Max(0, x - (area.ActualWidth - before.ActualWidth) / 2), Math.Max(1, before.ActualHeight));
        }
        void Follow(MouseEventArgs e)
        {
            slider.BeginAnimation(RangeBase.ValueProperty, null);
            slider.Value = Math.Clamp(100 * e.GetPosition(area).X / Math.Max(1, area.ActualWidth), 0, 100);
        }
        slider.ValueChanged += (_, _) => Place();
        area.SizeChanged += (_, e) => { area.Clip = new RectangleGeometry(new Rect(e.NewSize), 12, 12); Place(); };
        before.SizeChanged += (_, _) => Place();
        area.MouseLeftButtonDown += (_, e) => { slider.Focus(); area.CaptureMouse(); Follow(e); e.Handled = true; };
        area.MouseMove += (_, e) => { if (area.IsMouseCaptured) Follow(e); };
        area.MouseLeftButtonUp += (_, _) => area.ReleaseMouseCapture();
        // One slow pass at the start shows that it moves.
        Loaded += (_, _) =>
        {
            Place();
            if (!SystemParameters.ClientAreaAnimation)
                return;
            var pass = new DoubleAnimationUsingKeyFrames { BeginTime = TimeSpan.FromMilliseconds(350), FillBehavior = FillBehavior.Stop };
            foreach (var (at, value) in new[] { (0, 50.0), (900, 82), (2000, 18), (2900, 50) })
                pass.KeyFrames.Add(new EasingDoubleKeyFrame(value, TimeSpan.FromMilliseconds(at), new CubicEase { EasingMode = EasingMode.EaseInOut }));
            slider.BeginAnimation(RangeBase.ValueProperty, pass);
        };
        return area;
    }
}
