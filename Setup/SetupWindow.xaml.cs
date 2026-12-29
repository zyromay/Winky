using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using Winky;

namespace WinkySetup;

public partial class SetupWindow : Window
{
    private enum Page { Welcome, Shortcut, Options, Install, Done, Error }

    private static readonly (string Image, string Title, string Text)[] Tour =
    {
        ("tour-1.png", "Meet your palette", "Start the quick tour after installation to try the tools with a sample photo."),
        ("tour-2.png", "Open it anywhere", "Use the shortcut you chose to show or hide Winky beside your pointer."),
        ("tour-3.png", "Drop in a file", "Drag photos or videos onto the top row. Pick a tool or press 1 to 5."),
        ("tour-4.png", "Choose and save", "Check the size estimate before saving. Press Enter to save or Ctrl + C to copy."),
    };

    private Page page = Page.Welcome;
    private OpeningShortcut shortcut = OpeningShortcut.Default;
    private OpeningShortcut savedShortcut = OpeningShortcut.Default;
    private bool shortcutUsable = true;
    private bool installing;
    private bool canceling;
    private readonly CancellationTokenSource cancel = new();
    private readonly System.Windows.Threading.DispatcherTimer tourTimer = new() { Interval = TimeSpan.FromSeconds(6) };
    private readonly BitmapSource[] tourImages = new BitmapSource[Tour.Length];
    private int tourIndex;
    private List<string> toolFailures = new();
    private readonly string folder = Installer.InstallFolder;

    // Offscreen tests (page renders for the video): no install.
    internal bool PreviewOnly { get; set; }

    public SetupWindow()
    {
        InitializeComponent();
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        VersionText.Text = "Version " + Installer.Version;
        FolderRun.Text = folder;
        RunningNote.Visibility = Installer.IsWinkyRunning() ? Visibility.Visible : Visibility.Collapsed;
        // The Photoshop option only appears where Photoshop is installed; ticked unless the user turned it off before.
        PhotoshopOption.Visibility = Installer.PhotoshopInstalled ? Visibility.Visible : Visibility.Collapsed;
        PhotoshopOption.IsChecked = Installer.PhotoshopInstalled && Installer.PluginWanted;
        if (Installer.SavedShortcut() is { } saved && new OpeningShortcut(saved.Modifiers, saved.Key, saved.AltGr) is { IsValid: true } previous)
            shortcut = savedShortcut = previous;
        if (File.Exists(Path.Combine(folder, "ffmpeg.exe"))
            && File.Exists(Path.Combine(folder, "ffprobe.exe"))
            && File.Exists(Path.Combine(folder, "yt-dlp.exe")))
        {
            ToolsOption.IsChecked = false;
            ToolsNote.Text = "Already installed. Setup always updates yt-dlp; tick to download FFmpeg again too.";
        }
        tourTimer.Tick += (_, _) => ShowTour(tourIndex + 1);
        SourceInitialized += (_, _) => DarkTitleBar();
        Closing += (_, e) =>
        {
            if (!installing)
                return;
            e.Cancel = true;
            if (canceling)
                return;
            if (MessageBox.Show(this, "Stop installing Winky?", "Winky Setup", MessageBoxButton.YesNo) != MessageBoxResult.Yes)
                return;
            if (!installing)
                return; // finished while the prompt was open
            canceling = true;
            CancelButton.IsEnabled = false;
            InstallStatus.Text = "Canceling…";
            cancel.Cancel();
        };
        Closed += (_, _) =>
        {
            tourTimer.Stop();
            cancel.Dispose();
        };
        ShowPage(Page.Welcome);
        RenderShortcut();
    }

    private void ShowPage(Page next)
    {
        page = next;
        PageScroll.ScrollToTop();
        WelcomePage.Visibility = Visible(next == Page.Welcome);
        ShortcutPage.Visibility = Visible(next == Page.Shortcut);
        OptionsPage.Visibility = Visible(next == Page.Options);
        InstallPage.Visibility = Visible(next == Page.Install);
        DonePage.Visibility = Visible(next == Page.Done);
        ErrorPage.Visibility = Visible(next == Page.Error);
        int stepIndex = next == Page.Error ? 3 : (int)next;
        for (int i = 0; i < Steps.Children.Count; i++)
        {
            var row = (Border)Steps.Children[i];
            var step = (TextBlock)row.Child;
            row.Background = i == stepIndex ? (Brush)FindResource("Card") : Brushes.Transparent;
            step.Foreground = i == stepIndex ? (Brush)FindResource("Violet") : (Brush)FindResource("Muted");
            step.FontWeight = i == stepIndex ? FontWeights.SemiBold : FontWeights.Normal;
            step.Opacity = i <= stepIndex ? 1 : .78;
        }
        BackButton.Visibility = Visible(next is Page.Shortcut or Page.Options);
        CancelButton.Visibility = Visible(next is not (Page.Done or Page.Error));
        NextButton.Content = next switch
        {
            Page.Options => "Install",
            Page.Install => "Installing…",
            Page.Done or Page.Error => "Finish",
            _ => "Next"
        };
        NextButton.IsEnabled = next != Page.Install && (next != Page.Shortcut || shortcutUsable);
        if (next == Page.Shortcut)
            Dispatcher.BeginInvoke(new Action(() => NextButton.Focus()), System.Windows.Threading.DispatcherPriority.Input);
        if (next == Page.Install)
        {
            ShowTour(0);
            tourTimer.Start();
        }
        else
            tourTimer.Stop();
        if (next == Page.Done)
            RenderKeys(DoneKeys, shortcut);
        var current = next switch
        {
            Page.Welcome => (FrameworkElement)WelcomePage, Page.Shortcut => ShortcutPage, Page.Options => OptionsPage,
            Page.Install => InstallPage, Page.Done => DonePage, _ => ErrorPage
        };
        if (SystemParameters.ClientAreaAnimation)
        {
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            current.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
            var shift = new TranslateTransform();
            current.RenderTransform = shift;
            shift.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(14, 0, TimeSpan.FromMilliseconds(240)) { EasingFunction = ease });
        }
    }

    private static Visibility Visible(bool value) => value ? Visibility.Visible : Visibility.Collapsed;

    internal void GoTo(int index) => ShowPage((Page)index);

    private async void NextClick(object sender, RoutedEventArgs e)
    {
        switch (page)
        {
            case Page.Welcome: ShowPage(Page.Shortcut); break;
            case Page.Shortcut: ShowPage(Page.Options); break;
            case Page.Options: await Install(); break;
            case Page.Done: Finish(); break;
            case Page.Error: Close(); break;
        }
    }

    private void BackClick(object sender, RoutedEventArgs e) => ShowPage(page == Page.Options ? Page.Shortcut : Page.Welcome);

    private void CancelClick(object sender, RoutedEventArgs e) => Close();

    // ---- Shortcut ----

    private void FocusShortcut(object sender, MouseButtonEventArgs e) => ShortcutBox.Focus();

    private void ShortcutFocusChanged(object sender, KeyboardFocusChangedEventArgs e)
    {
        ShortcutBox.BorderBrush = (Brush)FindResource(ShortcutBox.IsKeyboardFocused ? "Violet" : "Line");
        CaptureHint.Text = ShortcutBox.IsKeyboardFocused ? "Press your shortcut now" : "Click here, then press your shortcut";
    }

    private void CaptureShortcut(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.Tab or Key.Enter && Keyboard.Modifiers == ModifierKeys.None)
            return; // Tab and Enter stay for moving around and confirming
        e.Handled = true;
        if (e.IsRepeat || ShortcutProbe.IsModifierKey(key))
            return;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Windows))
        {
            SetStatus("The Windows key can't be used. Try Ctrl, Shift or Alt.", "Bad");
            return;
        }
        uint modifiers = ShortcutProbe.ModifiersFrom(Keyboard.Modifiers);
        var candidate = OpeningShortcut.Capture(key, Keyboard.Modifiers, Keyboard.IsKeyDown(Key.RightAlt));
        if (!candidate.IsValid)
        {
            SetStatus(modifiers == 0 ? "Add Ctrl, Shift or Alt to the key." : "This key can't be used. Try a letter, number, Space or a function key.", "Bad");
            return;
        }
        shortcut = candidate;
        RenderShortcut();
        // One combination per capture. Further typing must not replace the choice.
        // With a warning on screen the box keeps the focus, so another try needs no extra click.
        if (shortcutUsable && shortcut.TypingWarning is null)
            NextButton.Focus();
    }

    private void DefaultShortcut(object sender, RoutedEventArgs e)
    {
        shortcut = OpeningShortcut.Default;
        RenderShortcut();
    }

    private void RenderShortcut()
    {
        RenderKeys(KeyCaps, shortcut);
        // The shortcut already used by a running Winky shows as taken: that's fine here.
        bool ownedByWinky = shortcut.SameBinding(savedShortcut) && Installer.IsWinkyRunning();
        shortcutUsable = ownedByWinky || ShortcutProbe.IsFree(shortcut.Modifiers, shortcut.VirtualKey);
        if (shortcutUsable && shortcut.TypingWarning is { } warning)
            SetStatus(warning, "Bad");
        else if (ownedByWinky)
            SetStatus("✓  Available · Winky is using it right now", "Good");
        else if (shortcutUsable)
            SetStatus("✓  Available", "Good");
        else
            SetStatus("Another app is already using this shortcut. Try a different one.", "Bad");
        if (page == Page.Shortcut)
            NextButton.IsEnabled = shortcutUsable;
    }

    private void SetStatus(string text, string brush)
    {
        ShortcutStatus.Text = text;
        ShortcutStatus.Foreground = (Brush)FindResource(brush);
    }

    private void RenderKeys(Panel target, OpeningShortcut value)
    {
        target.Children.Clear();
        foreach (string label in value.Labels())
        {
            target.Children.Add(new Border
            {
                Style = (Style)FindResource("Key"),
                MinWidth = label.Length > 2 ? 0 : 48,
                Child = new TextBlock
                {
                    Text = label, Foreground = (Brush)FindResource("Night"), FontFamily = new FontFamily("Consolas, Segoe UI"),
                    FontSize = 18, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center
                }
            });
        }
    }

    // ---- Install ----

    private async Task Install()
    {
        installing = true;
        ShowPage(Page.Install);
        bool tools = ToolsOption.IsChecked == true, startup = StartupOption.IsChecked == true, desktop = DesktopOption.IsChecked == true;
        bool photoshop = PhotoshopOption.IsChecked == true && PhotoshopOption.Visibility == Visibility.Visible;
        try
        {
            SetProgress("Closing Winky", 0);
            await Task.Run(() => Installer.CloseWinky());
            double extractShare = tools ? .3 : .85;
            bool extracting = true;
            var extract = new Progress<double>(part => { if (extracting) SetProgress("Copying Winky", part * extractShare); });
            await Task.Run(() => Installer.Extract(folder, extract, cancel.Token));
            extracting = false;
            cancel.Token.ThrowIfCancellationRequested();
            SetProgress("Adding Winky to the Start menu", extractShare);
            await Task.Run(() => Installer.Register(folder, startup, desktop));
            double toolsEnd = photoshop ? .96 : 1.0;
            bool downloading = true;
            var download = new Progress<Installer.ToolProgress>(step =>
            {
                if (downloading)
                    SetProgress(step.Text, extractShare + step.Fraction * (toolsEnd - extractShare));
            });
            if (tools)
                toolFailures = await Installer.InstallVideoTools(folder, download, cancel.Token);
            else
                await Installer.RefreshYtDlp(folder, download, cancel.Token);
            downloading = false;
            cancel.Token.ThrowIfCancellationRequested();
            bool pluginFailed = false;
            if (PhotoshopOption.Visibility == Visibility.Visible)
                Installer.PluginWanted = photoshop;
            if (photoshop)
            {
                SetProgress("Adding the Photoshop plugin", .97);
                try
                {
                    await Task.Run(() => Installer.InstallPhotoshopPlugin(folder));
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
                    or ArgumentException or System.Xml.XmlException)
                {
                    Installer.Log(error);
                    pluginFailed = true;
                }
            }
            SetProgress("Done", 1);
            installing = false;
            var notes = new List<string>();
            if (toolFailures.Count > 0)
                notes.Add($"{string.Join(" and ", toolFailures)} couldn't be downloaded. Winky works without them, " +
                    "but video, WebP/AVIF and Download from link need them. Run setup again to retry.");
            if (pluginFailed)
                notes.Add($"The Photoshop plugin couldn't be added. Double-click Winky-Photoshop.ccx in {folder} to install it.");
            else if (photoshop)
                notes.Add(Installer.PhotoshopRunning
                    ? "Photoshop plugin added. Restart Photoshop, then open Plugins → Winky."
                    : "Photoshop plugin added: in Photoshop, open Plugins → Winky.");
            if (notes.Count > 0)
            {
                ToolsWarning.Text = string.Join("\n\n", notes);
                // A tip about Photoshop is not a failure: red only when something is missing.
                ToolsWarning.Foreground = (Brush)FindResource(toolFailures.Count > 0 || pluginFailed ? "Bad" : "Cream");
                ToolsWarning.Visibility = Visibility.Visible;
            }
            await Task.Delay(500);
            ShowPage(Page.Done);
        }
        catch (Exception error)
        {
            installing = false;
            Installer.Log(error);
            ErrorText.Text = error is OperationCanceledException ? "Installation was canceled." : error.Message;
            ShowPage(Page.Error);
        }
    }

    internal void SetProgress(string text, double fraction)
    {
        fraction = Math.Max(0, Math.Min(1, fraction));
        InstallStatus.Text = text;
        PercentText.Text = $"{fraction * 100:0}%";
        if (SystemParameters.ClientAreaAnimation && IsVisible && !PreviewOnly)
            ProgressScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(fraction, TimeSpan.FromMilliseconds(180)));
        else
        {
            ProgressScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            ProgressScale.ScaleX = fraction;
        }
    }

    private void ShowTour(int index)
    {
        tourIndex = (index % Tour.Length + Tour.Length) % Tour.Length;
        var (image, title, text) = Tour[tourIndex];
        if (tourImages[tourIndex] is null)
        {
            var bitmap = new BitmapImage(new Uri($"pack://application:,,,/Winky-Setup;component/Assets/{image}"));
            bitmap.Freeze();
            tourImages[tourIndex] = bitmap;
        }
        TourImage.ImageSource = tourImages[tourIndex];
        TourTitle.Text = $"{tourIndex + 1}/{Tour.Length}  ·  {title}";
        TourText.Text = text;
        if (SystemParameters.ClientAreaAnimation)
            TourImage.BeginAnimation(Brush.OpacityProperty, new DoubleAnimation(.2, 1, TimeSpan.FromMilliseconds(260)));
    }

    private void TourBack(object sender, RoutedEventArgs e) { tourTimer.Stop(); tourTimer.Start(); ShowTour(tourIndex - 1); }
    private void TourNext(object sender, RoutedEventArgs e) { tourTimer.Stop(); tourTimer.Start(); ShowTour(tourIndex + 1); }

    private void Finish()
    {
        if (!PreviewOnly)
        {
            try
            {
                string args = $"--shortcut={shortcut.Modifiers},{shortcut.VirtualKey}" + (shortcut.AltGr ? ",altgr" : "") + (TourOption.IsChecked == true ? " --tutorial" : "");
                Process.Start(new ProcessStartInfo(Path.Combine(folder, Installer.AppExe), args) { WorkingDirectory = folder, UseShellExecute = false })?.Dispose();
            }
            catch (Exception error) when (error is System.ComponentModel.Win32Exception or FileNotFoundException)
            {
                Installer.Log(error);
            }
        }
        Close();
    }

    private void Minimize(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void DarkTitleBar()
    {
        var handle = new WindowInteropHelper(this).Handle;
        int on = 1;
        DwmSetWindowAttribute(handle, 20, ref on, sizeof(int));
        int corner = 2;
        DwmSetWindowAttribute(handle, 33, ref corner, sizeof(int));
        // Windows 11 Desktop Acrylic. Older systems and high contrast keep the opaque Night surface.
        int acrylic = 3;
        if (!PreviewOnly && !SystemParameters.HighContrast &&
            DwmSetWindowAttribute(handle, 38, ref acrylic, sizeof(int)) == 0)
        {
            HwndSource.FromHwnd(handle).CompositionTarget.BackgroundColor = Colors.Transparent;
            BaseTint.Background = new SolidColorBrush(Color.FromArgb(153, 24, 12, 41));
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
}
