using System;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Shell;

namespace Winky;

// Asked once before any community statistics are sent. Same look as Settings (theme colors, no Windows
// title bar, the installer's soft buttons); both answers are the same size and Esc means "No thanks".
internal sealed class UsageChoice : Window
{
    // The Settings buttons, focus ring included, so the dialog feels like the rest of the app.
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
                  <Grid>
                    <Border Background="{TemplateBinding Background}" CornerRadius="10"/>
                    <Border x:Name="Wash" Background="{DynamicResource Ink}" CornerRadius="10" Opacity="0"/>
                    <Border Padding="{TemplateBinding Padding}">
                      <ContentPresenter HorizontalAlignment="Center" VerticalAlignment="Center"/>
                    </Border>
                  </Grid>
                  <ControlTemplate.Triggers>
                    <Trigger Property="IsMouseOver" Value="True"><Setter TargetName="Wash" Property="Opacity" Value=".07"/></Trigger>
                    <Trigger Property="IsPressed" Value="True"><Setter TargetName="Wash" Property="Opacity" Value=".13"/></Trigger>
                  </ControlTemplate.Triggers>
                </ControlTemplate>
              </Setter.Value>
            </Setter>
          </Style>
          <Style x:Key="Primary" TargetType="Button" BasedOn="{StaticResource Choice}">
            <Setter Property="Background" Value="{DynamicResource Action}"/>
            <Setter Property="Foreground" Value="{DynamicResource ActionInk}"/>
          </Style>
        </ResourceDictionary>
        """;

    private const string Notice = "https://getwinky.me/privacy.html";

    internal UsageChoice(WheelTheme theme)
    {
        if (!WheelTheme.TryColor(theme.Background, out var background)) WheelTheme.TryColor(WheelTheme.Default.Background, out background);
        if (!WheelTheme.TryColor(theme.Accent, out var accent)) WheelTheme.TryColor(WheelTheme.Default.Accent, out accent);
        var ink = WheelTheme.Ink(background);
        dark = ink == Colors.White;
        var canvas = Mix(background, dark ? Colors.Black : Colors.White, .14);
        var panel = Mix(canvas, ink, .055);
        var raised = Mix(canvas, ink, .085);
        var action = TowardInk(accent, ink, 3, canvas);
        var mark = TowardInk(accent, ink, 4.5, canvas, panel);
        var muted = TowardInk(Mix(ink, canvas, .30), ink, 4.5, canvas, panel);

        Resources.MergedDictionaries.Add((ResourceDictionary)XamlReader.Parse(StylesXaml));
        Resources["Ink"] = Frozen(ink);
        Resources["Raised"] = Frozen(raised);
        Resources["Action"] = Frozen(action);
        Resources["ActionInk"] = Frozen(WheelTheme.Ink(action));
        Resources["AccentMark"] = Frozen(mark);

        Title = "Winky • Privacy";
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = true;
        UseLayoutRounding = true;
        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 0, GlassFrameThickness = new Thickness(-1), ResizeBorderThickness = new Thickness(0), UseAeroCaptionButtons = false
        });
        double scale = theme.LargeText ? 19 / 15.0 : 1;
        Width = Math.Min(540 * scale, SystemParameters.WorkArea.Width);
        MaxHeight = SystemParameters.WorkArea.Height;
        SizeToContent = SizeToContent.Height;
        Background = Frozen(canvas);
        Foreground = Frozen(ink);
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 14 * scale;
        // Drag from anywhere that is not a button or the link, like the Settings header.
        MouseLeftButtonDown += (_, args) => { if (args.OriginalSource is not FrameworkContentElement && args.ButtonState == MouseButtonState.Pressed) DragMove(); };

        var page = new StackPanel { Margin = new Thickness(28, 26, 28, 26) };
        Content = new ScrollViewer { Content = page, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false };

        // Header: the Gloss icon in the theme's colors, title and a short promise.
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 16) };
        head.Children.Add(new Image { Source = GlossIcon.Create(accent, background), Width = 46 * scale, Height = 46 * scale,
            Margin = new Thickness(0, 0, 14, 0), VerticalAlignment = VerticalAlignment.Center });
        var titles = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        titles.Children.Add(new TextBlock { Text = "Share community statistics?", FontSize = 21 * scale, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        titles.Children.Add(new TextBlock { Text = "Optional · Every tool works either way", Foreground = Frozen(muted), FontSize = 12.5 * scale, Margin = new Thickness(0, 2, 0, 0) });
        head.Children.Add(titles);
        page.Children.Add(head);

        page.Children.Add(new TextBlock
        {
            Text = "Help Luca Castelli show how many copies of Winky are running and how many files people save. Only totals are public.",
            TextWrapping = TextWrapping.Wrap, LineHeight = FontSize * 1.45, Margin = new Thickness(0, 0, 0, 14)
        });

        // What sharing means, as rows in a Settings card.
        var card = new StackPanel();
        page.Children.Add(new Border
        {
            Background = Frozen(panel), BorderBrush = Frozen(Mix(canvas, ink, .22)), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12), Padding = new Thickness(16, 6, 16, 6), Child = card
        });
        void Row(string glyph, string title, string help)
        {
            if (card.Children.Count > 0)
                card.Children.Add(new Border { Height = 1, Background = Frozen(Mix(panel, ink, .1)), Margin = new Thickness(30, 0, 0, 0) });
            var row = new DockPanel { Margin = new Thickness(0, 10, 0, 10) };
            row.Children.Add(new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 16 * scale, Foreground = Frozen(mark), Width = 30 * scale, Margin = new Thickness(0, 2, 0, 0), VerticalAlignment = VerticalAlignment.Top });
            var text = new StackPanel();
            text.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
            text.Children.Add(new TextBlock { Text = help, Foreground = Frozen(muted), FontSize = 12.5 * scale, TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 2, 0, 0), LineHeight = 12.5 * scale * 1.4 });
            row.Children.Add(text);
            card.Children.Add(row);
        }
        Row("\uE895", "A live count of copies",
            "A random session code every 30 seconds, also in the tray. It expires after 90 seconds without an update.");
        Row("\uE74E", "Tool, media type and count after saves",
            "Never file names or content. The server sees your IP for delivery and abuse prevention.");
        Row("\uE81C", "Totals only",
            "Recent counts are grouped in five-minute totals for 30 days. Overall totals are kept indefinitely.");

        var link = new Hyperlink(new Run("Privacy notice ↗")) { Foreground = Frozen(mark), NavigateUri = new Uri(Notice) };
        link.RequestNavigate += (_, args) =>
        {
            try { Process.Start(new ProcessStartInfo(Notice) { UseShellExecute = true }); }
            catch (System.ComponentModel.Win32Exception) { MessageBox.Show(Notice, Title); }
            args.Handled = true;
        };
        var foot = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = Frozen(muted), FontSize = 12.5 * scale, Margin = new Thickness(2, 12, 0, 0) };
        foot.Inlines.Add(new Run("Withdraw anytime in Settings → Community → Apply.  "));
        foot.Inlines.Add(link);
        page.Children.Add(foot);

        // Same size for both answers; Allow uses the accent like Apply in Settings.
        var buttons = new UniformGrid { Rows = 1, Margin = new Thickness(-5, 20, -5, 0) };
        page.Children.Add(buttons);
        foreach (bool allow in new[] { false, true })
        {
            var button = new Button { Content = allow ? "Allow sharing" : "No thanks", IsCancel = !allow, Margin = new Thickness(5, 0, 5, 0),
                Style = (Style)Resources[allow ? "Primary" : "Choice"], MinHeight = 44 * scale };
            SetName(button, allow ? "Allow sharing community statistics" : "Do not share community statistics");
            button.Click += (_, _) => DialogResult = allow;
            buttons.Children.Add(button);
        }
        SpeechFeedback.Attach(this, () => theme.Speak);
    }

    private readonly bool dark;

    private static void SetName(Button button, string name) =>
        System.Windows.Automation.AutomationProperties.SetName(button, name);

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
        int round = 2, darkFrame = dark ? 1 : 0;
        DwmSetWindowAttribute(window, 33, ref round, sizeof(int));     // rounded corners on Windows 11
        DwmSetWindowAttribute(window, 20, ref darkFrame, sizeof(int)); // frame in the theme's light or dark
    }
}
