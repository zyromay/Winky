using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace WinkySetup;

// "--update", started by Winky itself: no pages. Same folder, shortcut, autostart, icons and options;
// only the app files are replaced, then Winky starts again. A small window shows the progress.
internal sealed class QuietUpdate : Window
{
    private readonly TextBlock title = new() { FontSize = 15, FontWeight = FontWeights.SemiBold };
    private readonly TextBlock detail = new() { FontSize = 12.5, Opacity = 0.75, Margin = new Thickness(0, 3, 0, 0) };
    private readonly Border bar = new() { HorizontalAlignment = HorizontalAlignment.Left, CornerRadius = new CornerRadius(3), Width = 0 };
    private readonly Grid track = new() { Height = 6, Margin = new Thickness(0, 14, 0, 0) };
    private readonly Button close = new() { Content = "Close", Visibility = Visibility.Collapsed, HorizontalAlignment = HorizontalAlignment.Right,
                                            Margin = new Thickness(0, 12, 0, 0), Padding = new Thickness(14, 5, 14, 5) };
    private double fraction;
    private bool updating;

    internal bool PreviewOnly { get; set; }

    internal static bool CanUpdate => File.Exists(Path.Combine(Installer.InstalledFolder(), Installer.AppExe));

    internal QuietUpdate()
    {
        var cream = new SolidColorBrush(Color.FromRgb(0xFB, 0xF3, 0xE6));
        var violet = new SolidColorBrush(Color.FromRgb(0xC7, 0x7B, 0xFF));
        Title = "Winky update";
        Width = 380;
        SizeToContent = SizeToContent.Height;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Topmost = true;
        UseLayoutRounding = true;
        System.Windows.Documents.TextElement.SetForeground(this, cream);
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");

        bar.Background = violet;
        track.Children.Add(new Border { Background = new SolidColorBrush(Color.FromArgb(0x40, 0xFB, 0xF3, 0xE6)), CornerRadius = new CornerRadius(3) });
        track.Children.Add(bar);
        track.SizeChanged += (_, _) => bar.Width = track.ActualWidth * fraction;
        close.Background = violet;
        close.Foreground = new SolidColorBrush(Color.FromRgb(0x19, 0x0D, 0x26));
        close.FontWeight = FontWeights.SemiBold;
        close.BorderThickness = new Thickness(0);
        close.Click += (_, _) => Close();
        Closing += (_, e) => { if (updating) e.Cancel = true; };

        var head = new DockPanel();
        var icon = new Image { Width = 30, Height = 30, Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Top };
        try { icon.Source = new System.Windows.Media.Imaging.BitmapImage(new Uri("pack://application:,,,/Assets/icon.png")); }
        catch (Exception) { icon.Visibility = Visibility.Collapsed; }
        DockPanel.SetDock(icon, Dock.Left);
        head.Children.Add(icon);
        var text = new StackPanel();
        text.Children.Add(title);
        text.Children.Add(detail);
        head.Children.Add(text);

        var body = new StackPanel();
        body.Children.Add(head);
        body.Children.Add(track);
        body.Children.Add(close);
        Content = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0x19, 0x0D, 0x26)),
            // Opaque edge: a translucent brush on a transparent window lets the desktop show
            // between the edge and the fill, which reads as a second border at the corners.
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x53, 0x32, 0x6E)),
            BorderThickness = new Thickness(1),
            SnapsToDevicePixels = true,
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(18, 16, 18, 16),
            Child = body,
        };
        SetProgress($"Updating Winky to {Installer.Version}", "Closing Winky…", 0);
        Loaded += async (_, _) => { if (!PreviewOnly) await Run(); };
        MouseLeftButtonDown += (_, _) => { try { DragMove(); } catch (InvalidOperationException) { } };
    }

    internal void SetProgress(string heading, string line, double value)
    {
        title.Text = heading;
        detail.Text = line;
        fraction = Math.Max(0, Math.Min(1, value));
        bar.Width = track.ActualWidth * fraction;
    }

    private async Task Run()
    {
        string folder = Installer.InstalledFolder();
        string heading = $"Updating Winky to {Installer.Version}";
        updating = true;
        try
        {
            await Task.Run(() => Installer.CloseWinky());
            SetProgress(heading, "Replacing the app files…", 0.05);
            bool extracting = true;
            var extract = new Progress<double>(share => { if (extracting) SetProgress(heading, "Replacing the app files…", 0.05 + share * 0.8); });
            await Task.Run(() => Installer.Extract(folder, extract, CancellationToken.None));
            extracting = false;
            bool refreshing = true;
            var tool = new Progress<Installer.ToolProgress>(step => { if (refreshing) SetProgress(heading, step.Text, 0.85 + step.Fraction * 0.1); });
            await Installer.RefreshYtDlp(folder, tool, CancellationToken.None);
            refreshing = false;
            await Task.Run(() => Installer.RefreshVersion(folder));
            // The Photoshop plugin follows the app (installed or updated), unless the user turned it off in the setup.
            if (Installer.PhotoshopInstalled && Installer.PluginWanted)
            {
                SetProgress(heading, "Updating the Photoshop plugin…", 0.97);
                try { await Task.Run(() => Installer.InstallPhotoshopPlugin(folder)); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
                    or ArgumentException or System.Xml.XmlException)
                {
                    Installer.Log(error); // Winky itself is updated: a plugin problem doesn't stop it.
                }
            }
            SetProgress($"Winky {Installer.Version} is ready", "Starting Winky…", 1);
            Process.Start(new ProcessStartInfo(Path.Combine(folder, Installer.AppExe), "--updated") { WorkingDirectory = folder, UseShellExecute = false })?.Dispose();
            await Task.Delay(900);
            updating = false;
            Close();
        }
        catch (Exception error)
        {
            updating = false;
            Installer.Log(error);
            SetProgress("The update didn't finish", error.Message + " Run the setup again to repair Winky.", fraction);
            detail.TextWrapping = TextWrapping.Wrap;
            close.Visibility = Visibility.Visible;
        }
    }
}
