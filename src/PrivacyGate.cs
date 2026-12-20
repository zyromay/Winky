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

// Terms of use and privacy notice, accepted once before Winky can be used (and again when CurrentTerms rises).
// Accept unlocks only after the text has been scrolled to the end; Decline (or Esc, or closing) quits the app.
// The statistics switch is a separate choice: accepting the terms never depends on it.
// Same look as Settings: theme colors, no Windows title bar, the installer's soft buttons.
internal sealed class PrivacyGate : Window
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
          <Style x:Key="Switch" TargetType="ToggleButton">
            <Setter Property="Cursor" Value="Hand"/>
            <Setter Property="FocusVisualStyle" Value="{StaticResource FocusRing}"/>
            <Setter Property="Template">
              <Setter.Value>
                <ControlTemplate TargetType="ToggleButton">
                  <Border x:Name="Track" Width="44" Height="24" CornerRadius="12" Background="{DynamicResource Raised}"
                          BorderBrush="{DynamicResource Line}" BorderThickness="1">
                    <Ellipse x:Name="Knob" Width="16" Height="16" Margin="3,0" HorizontalAlignment="Left" Fill="{DynamicResource Muted}"/>
                  </Border>
                  <ControlTemplate.Triggers>
                    <Trigger Property="IsChecked" Value="True">
                      <Setter TargetName="Track" Property="Background" Value="{DynamicResource Action}"/>
                      <Setter TargetName="Track" Property="BorderBrush" Value="{DynamicResource Action}"/>
                      <Setter TargetName="Knob" Property="HorizontalAlignment" Value="Right"/>
                      <Setter TargetName="Knob" Property="Fill" Value="{DynamicResource ActionInk}"/>
                    </Trigger>
                  </ControlTemplate.Triggers>
                </ControlTemplate>
              </Setter.Value>
            </Setter>
          </Style>
        </ResourceDictionary>
        """;

    private const string Notice = "https://getwinky.me/privacy.html";
    internal const string Updated = "20 December 2026";

    // The statistics switch when the window closed with Accept.
    internal bool Share => share.IsChecked == true;

    private readonly ToggleButton share;
    private readonly Button accept;
    private readonly TextBlock hint;
    private readonly bool dark;
    private bool readToEnd;

    internal PrivacyGate(WheelTheme theme, bool showSharing)
    {
        if (!WheelTheme.TryColor(theme.Background, out var background)) WheelTheme.TryColor(WheelTheme.Default.Background, out background);
        if (!WheelTheme.TryColor(theme.Accent, out var accent)) WheelTheme.TryColor(WheelTheme.Default.Accent, out accent);
        var ink = WheelTheme.Ink(background);
        dark = ink == Colors.White;
        var canvas = Mix(background, dark ? Colors.Black : Colors.White, .14);
        var panel = Mix(canvas, ink, .055);
        var raised = Mix(canvas, ink, .085);
        var line = Mix(canvas, ink, .22);
        var action = TowardInk(accent, ink, 3, canvas);
        var mark = TowardInk(accent, ink, 4.5, canvas, panel);
        var muted = TowardInk(Mix(ink, canvas, .30), ink, 4.5, canvas, panel);

        Resources.MergedDictionaries.Add((ResourceDictionary)XamlReader.Parse(StylesXaml));
        Resources["Ink"] = Frozen(ink);
        Resources["Raised"] = Frozen(raised);
        Resources["Line"] = Frozen(line);
        Resources["Muted"] = Frozen(muted);
        Resources["Action"] = Frozen(action);
        Resources["ActionInk"] = Frozen(WheelTheme.Ink(action));
        Resources["AccentMark"] = Frozen(mark);

        Title = "Winky • Terms & Privacy";
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = true;
        UseLayoutRounding = true;
        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 0, GlassFrameThickness = new Thickness(-1), ResizeBorderThickness = new Thickness(0), UseAeroCaptionButtons = false
        });
        double scale = theme.LargeText ? 19 / 15.0 : 1;
        Width = Math.Min(620 * scale, SystemParameters.WorkArea.Width);
        Height = Math.Min(760 * scale, SystemParameters.WorkArea.Height - 24);
        Background = Frozen(canvas);
        Foreground = Frozen(ink);
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 14 * scale;
        double small = 12.5 * scale;

        var layout = new Grid { Margin = new Thickness(28, 24, 28, 24) };
        foreach (var height in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto, GridLength.Auto })
            layout.RowDefinitions.Add(new RowDefinition { Height = height });
        Content = layout;

        // Header: Gloss icon, title and the date of this text. Drag the window from here.
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 16), Background = Brushes.Transparent };
        head.MouseLeftButtonDown += (_, args) => { if (args.ButtonState == MouseButtonState.Pressed) DragMove(); };
        head.Children.Add(new Image { Source = GlossIcon.Create(accent, background), Width = 46 * scale, Height = 46 * scale,
            Margin = new Thickness(0, 0, 14, 0), VerticalAlignment = VerticalAlignment.Center });
        var titles = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        titles.Children.Add(new TextBlock { Text = "Terms & Privacy", FontSize = 21 * scale, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        titles.Children.Add(new TextBlock { Text = $"Please read before using Winky · Updated {Updated}", Foreground = Frozen(muted), FontSize = small,
            Margin = new Thickness(0, 2, 0, 0), TextWrapping = TextWrapping.Wrap });
        head.Children.Add(titles);
        layout.Children.Add(head);

        // The full text, in a Settings card that scrolls (mouse, PageDown, End, Space).
        var text = new StackPanel { Margin = new Thickness(20, 16, 20, 20) };
        var document = new ScrollViewer
        {
            Content = text, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = true,
            FocusVisualStyle = (Style)Resources["FocusRing"]
        };
        System.Windows.Automation.AutomationProperties.SetName(document, "Winky terms of use and privacy notice");
        var card = new Border
        {
            Background = Frozen(panel), BorderBrush = Frozen(line), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12), Child = document, ClipToBounds = true
        };
        Grid.SetRow(card, 1);
        layout.Children.Add(card);
        Fill(text, small, Frozen(mark), Frozen(muted));

        // Statistics: on by default, separate from Accept, off anytime in Settings.
        share = new ToggleButton { Style = (Style)Resources["Switch"], IsChecked = theme.SuggestedSharing, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(16, 0, 0, 0), LayoutTransform = new ScaleTransform(scale, scale) };
        System.Windows.Automation.AutomationProperties.SetName(share, "Share community statistics");
        var shareRow = new DockPanel { Margin = new Thickness(0, 14, 0, 0), Visibility = showSharing ? Visibility.Visible : Visibility.Collapsed };
        DockPanel.SetDock(share, Dock.Right);
        shareRow.Children.Add(share);
        var shareText = new StackPanel();
        shareText.Children.Add(new TextBlock { Text = "Share community statistics", FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        shareText.Children.Add(new TextBlock
        {
            Text = "A random session code, plus tool, media type and count after saves. Never your files or file names. Turn it off here or anytime in Settings → Community.",
            Foreground = Frozen(muted), FontSize = small, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0), LineHeight = small * 1.4
        });
        shareRow.Children.Add(shareText);
        Grid.SetRow(shareRow, 2);
        layout.Children.Add(shareRow);

        hint = new TextBlock { Text = "Scroll to the end to accept.", Foreground = Frozen(muted), FontSize = small, Margin = new Thickness(2, 14, 0, 0), TextWrapping = TextWrapping.Wrap };
        Grid.SetRow(hint, 3);
        layout.Children.Add(hint);

        // Decline quits; Accept is locked until the end of the text.
        var buttons = new UniformGrid { Rows = 1, Margin = new Thickness(-5, 12, -5, 0) };
        Grid.SetRow(buttons, 4);
        layout.Children.Add(buttons);
        var decline = new Button { Content = "Decline", IsCancel = true, Margin = new Thickness(5, 0, 5, 0), Style = (Style)Resources["Choice"], MinHeight = 44 * scale };
        System.Windows.Automation.AutomationProperties.SetName(decline, "Decline and quit Winky");
        decline.Click += (_, _) => DialogResult = false;
        accept = new Button { Content = "Accept", IsEnabled = false, Margin = new Thickness(5, 0, 5, 0), Style = (Style)Resources["Primary"], MinHeight = 44 * scale };
        System.Windows.Automation.AutomationProperties.SetName(accept, "Accept the terms and privacy notice");
        accept.Click += (_, _) => { if (readToEnd) DialogResult = true; };
        buttons.Children.Add(decline);
        buttons.Children.Add(accept);

        document.ScrollChanged += (_, _) => CheckEnd(document);
        document.Loaded += (_, _) => { CheckEnd(document); document.Focus(); };
        SpeechFeedback.Attach(this, () => theme.Speak);
    }

    private void CheckEnd(ScrollViewer document)
    {
        if (readToEnd || document.ActualHeight <= 0 || document.VerticalOffset < document.ScrollableHeight - 2) return;
        readToEnd = true;
        accept.IsEnabled = true;
        hint.Text = "Thanks for reading. Accept to start using Winky, or Decline to quit.";
    }

    // The text itself. Keep it in step with getwinky.me/privacy.html and raise WheelTheme.CurrentTerms when it changes.
    private void Fill(StackPanel text, double small, Brush mark, Brush muted)
    {
        bool first = true;
        void Heading(string value)
        {
            text.Children.Add(new TextBlock { Text = value, FontSize = FontSize * 1.18, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, first ? 0 : 18, 0, 6) });
            first = false;
        }
        void Section(string value) =>
            text.Children.Add(new TextBlock { Text = value.ToUpperInvariant(), FontSize = small * .92, FontWeight = FontWeights.SemiBold, Foreground = mark,
                Margin = new Thickness(0, 12, 0, 3), TextWrapping = TextWrapping.Wrap });
        void Para(string value) =>
            text.Children.Add(new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap, LineHeight = FontSize * 1.45, Margin = new Thickness(0, 0, 0, 6) });
        void Point(string title, string value)
        {
            var block = new TextBlock { TextWrapping = TextWrapping.Wrap, LineHeight = FontSize * 1.45, Margin = new Thickness(12, 0, 0, 6) };
            block.Inlines.Add(new Run("•  ") { Foreground = mark });
            block.Inlines.Add(new Run(title + " ") { FontWeight = FontWeights.SemiBold });
            block.Inlines.Add(new Run(value));
            text.Children.Add(block);
        }

        Para("Winky edits your photos and videos on your PC. Your files are never uploaded to us. To use Winky, please read these terms and the privacy notice and accept them. If you decline, Winky closes.");

        Heading("Terms of use");
        Section("License");
        Para("Winky is free software released under the MIT License. The WinkyUpscaler models are licensed under Apache 2.0. Other components keep their own licenses, listed in THIRD-PARTY-NOTICES.md next to the app and in Settings → About.");
        Section("No warranty");
        Para("Winky is provided “as is”, without warranty of any kind. Results from compression, conversion, background removal and upscaling can differ from the original. Keep a copy of files that matter to you. To the extent permitted by law, the author is not liable for any loss or damage arising from the use of Winky.");
        Section("Your content");
        Para("You are responsible for the files you open and for what you download with Save from a link. Only process and download content you own or have permission to use, and follow the terms of the website you download from.");
        Section("Third-party tools");
        Para("Video features and Save from a link use FFmpeg (GPL 3) and yt-dlp, downloaded by the setup from their official releases and verified. They run on your PC under their own licenses.");
        Section("Updates");
        Para("Winky checks GitHub for new versions about once a day. Nothing is downloaded or installed until you choose to. When these terms change, Winky shows them again.");

        Heading("Privacy notice");
        Section("Who is responsible");
        Para("Data controller: Luca Castelli, Italy. Contact: privacy@getwinky.me.");
        Section("Your files");
        Para("Compression, conversion, background removal and upscaling run on your device. The files you choose are never sent to Winky or to anyone else.");
        Section("Community statistics (on by default)");
        Para("Winky shows public totals of people using it and of files processed. Unless you turn sharing off:");
        Point("Running copies.", "Every 30 seconds, also from the tray, Winky sends a random code created at each start. The server only keeps it in memory, and it expires after 90 seconds without an update.");
        Point("Files processed.", "After each save Winky sends the tool, the media type (photo, video or audio) and the number of files. Never the session code, file names, file content, your account or device identifiers.");
        Point("Your IP address.", "Our community service on Oracle Cloud receives it to answer and to block abuse. The rate limiter forgets addresses every minute; IPs are not stored with the counts.");
        Point("What is public.", "Only totals: people online now and files processed in the last hour, day, 30 days and all time. Recent counts are grouped in five-minute totals for 30 days; overall totals are kept indefinitely. Individual contributions cannot be singled out.");
        Point("Legal basis.", "Our legitimate interest in showing and understanding how Winky is used (Art. 6(1)(f) GDPR). You can object at any time: turn off Share community statistics in this window, or in Settings → Community and select Apply. Turning it off stops future reports and clears counts still waiting to be sent.");
        Section("Network features");
        Para("Some features contact other services even with statistics off: GitHub for update checks, Google for YouTube thumbnails, and the source website and its download servers when you use Save from a link. They receive your IP address and the request, under their own privacy policies.");
        Section("Data on your PC");
        Para("Settings, your choices on this page (with date and version), styles and an error log stay in your Windows user folder until you remove them. Smart import (Beta) is off by default; when on, it reads only what is selected or visible when you press the shortcut. Temporary files are cleaned up automatically.");
        Section("Your rights");
        Para("You can ask for access, correction, deletion, restriction or portability of your data and object to processing, by writing to privacy@getwinky.me. You can also complain to your data protection authority; in Italy, the Garante per la protezione dei dati personali.");
        Section("Full notice");
        var more = new TextBlock { TextWrapping = TextWrapping.Wrap, LineHeight = FontSize * 1.45, Margin = new Thickness(0, 0, 0, 6) };
        more.Inlines.Add(new Run("The website, its cookies and this app are covered in full at "));
        var link = new Hyperlink(new Run("getwinky.me/privacy ↗")) { Foreground = mark, NavigateUri = new Uri(Notice) };
        link.RequestNavigate += (_, args) =>
        {
            try { Process.Start(new ProcessStartInfo(Notice) { UseShellExecute = true }); }
            catch (System.ComponentModel.Win32Exception) { MessageBox.Show(Notice, Title); }
            args.Handled = true;
        };
        more.Inlines.Add(link);
        more.Inlines.Add(new Run("."));
        text.Children.Add(more);
        text.Children.Add(new TextBlock { Text = "End of the terms and privacy notice.", Foreground = muted, FontSize = small, Margin = new Thickness(0, 14, 0, 0) });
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
        int round = 2, darkFrame = dark ? 1 : 0;
        DwmSetWindowAttribute(window, 33, ref round, sizeof(int));     // rounded corners on Windows 11
        DwmSetWindowAttribute(window, 20, ref darkFrame, sizeof(int)); // frame in the theme's light or dark
    }
}
