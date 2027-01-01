using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Shell;

namespace Winky;

// Base of the small message windows (terms, what's new). Same look as Settings: theme colors, no Windows title bar,
// the installer's soft buttons ("Choice" and "Primary" in Resources).
internal abstract class SoftWindow : Window
{
    private const string StylesXaml = """
        <ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                            xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
          <Style x:Key="FocusRing">
            <Setter Property="Control.Template">
              <Setter.Value>
                <ControlTemplate><Border Margin="-3" CornerRadius="13" BorderThickness="2" BorderBrush="{DynamicResource AccentMark}"/></ControlTemplate>
              </Setter.Value>
            </Setter>
          </Style>
          <Style TargetType="ScrollBar">
            <Setter Property="Width" Value="10"/>
            <Setter Property="MinWidth" Value="10"/>
            <Setter Property="Template">
              <Setter.Value>
                <ControlTemplate TargetType="ScrollBar">
                  <Track x:Name="PART_Track" IsDirectionReversed="True" Margin="2,6">
                    <Track.Thumb>
                      <Thumb><Thumb.Template><ControlTemplate TargetType="Thumb"><Border CornerRadius="3" Background="{DynamicResource Muted}"/></ControlTemplate></Thumb.Template></Thumb>
                    </Track.Thumb>
                  </Track>
                </ControlTemplate>
              </Setter.Value>
            </Setter>
          </Style>
          <Style x:Key="Choice" TargetType="Button">
            <Setter Property="Foreground" Value="{DynamicResource Ink}"/>
            <Setter Property="Background" Value="{DynamicResource Raised}"/>
            <Setter Property="Padding" Value="16,11"/>
            <Setter Property="Cursor" Value="Hand"/>
            <Setter Property="FontWeight" Value="SemiBold"/>
            <Setter Property="FocusVisualStyle" Value="{StaticResource FocusRing}"/>
            <Setter Property="Template">
              <Setter.Value>
                <ControlTemplate TargetType="Button">
                  <Grid x:Name="Root">
                    <Border Background="{TemplateBinding Background}" CornerRadius="10"/>
                    <Border x:Name="Wash" Background="{DynamicResource Ink}" CornerRadius="10" Opacity="0"/>
                    <Border Padding="{TemplateBinding Padding}">
                      <ContentPresenter HorizontalAlignment="Center" VerticalAlignment="Center"/>
                    </Border>
                  </Grid>
                  <ControlTemplate.Triggers>
                    <Trigger Property="IsMouseOver" Value="True"><Setter TargetName="Wash" Property="Opacity" Value=".07"/></Trigger>
                    <Trigger Property="IsPressed" Value="True"><Setter TargetName="Wash" Property="Opacity" Value=".13"/></Trigger>
                    <Trigger Property="IsEnabled" Value="False">
                      <Setter TargetName="Root" Property="Opacity" Value=".38"/>
                      <Setter Property="Cursor" Value="Arrow"/>
                    </Trigger>
                  </ControlTemplate.Triggers>
                </ControlTemplate>
              </Setter.Value>
            </Setter>
          </Style>
          <Style x:Key="Primary" TargetType="Button" BasedOn="{StaticResource Choice}">
            <Setter Property="Background" Value="{DynamicResource Action}"/>
            <Setter Property="Foreground" Value="{DynamicResource ActionInk}"/>
          </Style>
          <Style x:Key="Pill" TargetType="Button">
            <Setter Property="Cursor" Value="Hand"/>
            <Setter Property="FocusVisualStyle" Value="{StaticResource FocusRing}"/>
            <Setter Property="RenderTransformOrigin" Value=".5,.5"/>
            <Setter Property="Template">
              <Setter.Value>
                <ControlTemplate TargetType="Button">
                  <Grid>
                    <Border Background="{TemplateBinding Background}" CornerRadius="{DynamicResource PillRadius}"/>
                    <Border x:Name="Wash" Background="{TemplateBinding Foreground}" CornerRadius="{DynamicResource PillRadius}" Opacity="0"/>
                    <ContentPresenter Margin="{TemplateBinding Padding}" HorizontalAlignment="Center" VerticalAlignment="Center"/>
                  </Grid>
                  <ControlTemplate.Triggers>
                    <Trigger Property="IsMouseOver" Value="True"><Setter TargetName="Wash" Property="Opacity" Value=".14"/></Trigger>
                    <Trigger Property="IsPressed" Value="True">
                      <Setter TargetName="Wash" Property="Opacity" Value=".22"/>
                      <Setter Property="RenderTransform"><Setter.Value><ScaleTransform ScaleX=".965" ScaleY=".965"/></Setter.Value></Setter>
                    </Trigger>
                  </ControlTemplate.Triggers>
                </ControlTemplate>
              </Setter.Value>
            </Setter>
          </Style>
        </ResourceDictionary>
        """;

    protected bool Dark { get; }
    protected GlossIcon.Palette Shades { get; } // the colors of the icon in this theme
    private readonly ImageSource gloss;
    protected double Zoom { get; }
    protected double Small { get; }
    protected Brush InkBrush { get; }
    protected Brush MutedBrush { get; }
    protected Brush MarkBrush { get; }
    protected Brush PanelBrush { get; }
    protected Brush LineBrush { get; }

    protected SoftWindow(WheelTheme theme, string title, double width, double height)
    {
        if (!WheelTheme.TryColor(theme.Background, out var background)) WheelTheme.TryColor(WheelTheme.Default.Background, out background);
        if (!WheelTheme.TryColor(theme.Accent, out var accent)) WheelTheme.TryColor(WheelTheme.Default.Accent, out accent);
        var ink = WheelTheme.Ink(background);
        Dark = ink == Colors.White;
        gloss = GlossIcon.Create(accent, background);
        Shades = GlossIcon.Colors(accent, background);
        var canvas = Mix(background, Dark ? Colors.Black : Colors.White, .14);
        var panel = Mix(canvas, ink, .055);
        var action = TowardInk(accent, ink, 3, canvas);
        InkBrush = Frozen(ink);
        PanelBrush = Frozen(panel);
        LineBrush = Frozen(Mix(canvas, ink, .22));
        MarkBrush = Frozen(TowardInk(accent, ink, 4.5, canvas, panel));
        MutedBrush = Frozen(TowardInk(Mix(ink, canvas, .30), ink, 4.5, canvas, panel));

        Resources.MergedDictionaries.Add((ResourceDictionary)XamlReader.Parse(StylesXaml));
        Resources["Ink"] = InkBrush;
        Resources["Raised"] = Frozen(Mix(canvas, ink, .085));
        Resources["Line"] = LineBrush;
        Resources["Muted"] = MutedBrush;
        Resources["Action"] = Frozen(action);
        Resources["ActionInk"] = Frozen(WheelTheme.Ink(action));
        Resources["AccentMark"] = MarkBrush;

        Title = title;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = true;
        UseLayoutRounding = true;
        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 0, GlassFrameThickness = new Thickness(-1), ResizeBorderThickness = new Thickness(0), UseAeroCaptionButtons = false
        });
        Zoom = theme.LargeText ? 19 / 15.0 : 1;
        Resources["PillRadius"] = new CornerRadius(21 * Zoom);
        Width = Math.Min(width * Zoom, SystemParameters.WorkArea.Width);
        Height = Math.Min(height * Zoom, SystemParameters.WorkArea.Height - 24);
        Background = Frozen(canvas);
        Foreground = InkBrush;
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 14 * Zoom;
        Small = 12.5 * Zoom;
        SpeechFeedback.Attach(this, () => theme.Speak);
    }

    // Gloss icon, title and a line below. Drag the window from here.
    protected FrameworkElement Header(string title, string detail)
    {
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 16), Background = Brushes.Transparent };
        head.MouseLeftButtonDown += (_, args) =>
        {
            if (args.ButtonState == MouseButtonState.Pressed)
                try { DragMove(); } catch (InvalidOperationException) { }
        };
        head.Children.Add(new Image { Source = gloss, Width = 46 * Zoom, Height = 46 * Zoom, Margin = new Thickness(0, 0, 14, 0), VerticalAlignment = VerticalAlignment.Center });
        var titles = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        titles.Children.Add(new TextBlock { Text = title, FontSize = 21 * Zoom, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        titles.Children.Add(new TextBlock { Text = detail, Foreground = MutedBrush, FontSize = Small, Margin = new Thickness(0, 2, 0, 0), TextWrapping = TextWrapping.Wrap });
        head.Children.Add(titles);
        return head;
    }

    private static SolidColorBrush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static Color Mix(Color from, Color to, double amount) => Color.FromRgb(
        (byte)Math.Round(from.R + (to.R - from.R) * amount),
        (byte)Math.Round(from.G + (to.G - from.G) * amount),
        (byte)Math.Round(from.B + (to.B - from.B) * amount));

    // Moves a color toward the text color until it reaches the contrast ratio on every surface.
    private static Color TowardInk(Color color, Color ink, double minimum, params Color[] surfaces)
    {
        double[] levels = surfaces.Select(WheelTheme.Luminance).ToArray();
        for (int step = 0; step < 10; step++)
        {
            var candidate = Mix(color, ink, step / 10.0);
            double luminance = WheelTheme.Luminance(candidate);
            if (levels.All(level => (Math.Max(luminance, level) + .05) / (Math.Min(luminance, level) + .05) >= minimum))
                return candidate;
        }
        return ink;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr window, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr window, int index, IntPtr value);

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        // As in Settings: no system menu, so Windows draws no caption buttons behind the content.
        var window = new WindowInteropHelper(this).Handle;
        const int GwlStyle = -16;
        const long WsSysMenu = 0x80000;
        SetWindowLongPtr(window, GwlStyle, new IntPtr(GetWindowLongPtr(window, GwlStyle).ToInt64() & ~WsSysMenu));
        int round = 2, darkFrame = Dark ? 1 : 0;
        DwmSetWindowAttribute(window, 33, ref round, sizeof(int));     // rounded corners on Windows 11
        DwmSetWindowAttribute(window, 20, ref darkFrame, sizeof(int)); // frame in the theme's light or dark
    }
}
