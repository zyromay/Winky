using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Forms = System.Windows.Forms;

namespace Winky;

public partial class App : Application
{
    private HwndSource? messages;
    private Forms.NotifyIcon? tray;
    private System.Drawing.Icon? trayIcon;
    private Forms.ContextMenuStrip? menu;
    private Overlay? overlay;
    private int? registeredId;
    private WheelTheme theme = WheelTheme.Load();
    private readonly LivePresence presence = new();
    private SettingsWindow? settings;
    private string? notifiedFile;
    private PhotoshopShortcut? photoshopShortcut;
    internal PhotoshopBridge? PhotoshopBridge { get; private set; }
    private System.Threading.Mutex? instance;
    private Tutorial? tutorial;
    // Message a second Winky instance sends to the first one before closing (wParam: 0 open, 1 tour).
    private const int ActivateMessage = 0x8000 + 0x57;
    private const string MessageWindow = "Winky";

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var options = StartupOptions.Parse(e.Args);
        // Single instance: with the Start menu shortcut and autostart, a second copy
        // couldn't register the shortcut and would add a second tray icon.
        instance = new System.Threading.Mutex(true, @"Local\Winky.Instance", out bool first);
        if (!first)
        {
            IntPtr running = FindWindowEx(new IntPtr(-3), IntPtr.Zero, null, MessageWindow);
            if (running != IntPtr.Zero)
                PostMessage(running, ActivateMessage, new IntPtr(options.Tutorial ? 1 : 0), IntPtr.Zero);
            instance.Dispose();
            instance = null;
            Shutdown();
            return;
        }
        // Safety net: an unexpected error is logged and the app stays open in the tray.
        DispatcherUnhandledException += (_, args) =>
        {
            LogError(args.Exception);
            args.Handled = true;
            Notify("Something went wrong. Winky is still running.", null);
        };
        WpfImageCodec.Install();
        photoshopShortcut = new PhotoshopShortcut(Dispatcher, message => Notify(message, null));
        PhotoshopBridge = new PhotoshopBridge();
        Upscaler.PreferCpu = theme.UpscaleOnCpu;
        messages = new HwndSource(new HwndSourceParameters(MessageWindow) { ParentWindow = new IntPtr(-3) });
        messages.AddHook(OnMessage);
        // The setup passes the chosen shortcut: it is saved as from Settings, so existing styles are kept.
        if (options.Shortcut is { IsValid: true } chosen && chosen != theme.EffectiveShortcut)
            SaveSettings(theme with { Shortcut = chosen });
        if (registeredId is null && Register(1, theme.EffectiveShortcut)) registeredId = 1;

        menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open Winky", null, (_, _) => OpenOverlay());
        menu.Items.Add("Quick tour", null, (_, _) => StartTutorial());
        var lastResult = menu.Items.Add("Last result", null, (_, _) =>
        {
            if (settings is not null)
                return;
            OpenOverlay();
            overlay?.ShowRecentResult();
        });
        menu.Opening += (_, _) => lastResult.Enabled = overlay?.HasRecentResult == true;
        menu.Items.Add("Winky community", null, (_, _) => OpenSettings("community"));
        menu.Items.Add("Settings", null, (_, _) => OpenSettings());
        updateItem = menu.Items.Add("Check for updates", null, (_, _) => UpdateClicked());
        menu.Items.Add("Quit", null, (_, _) => Shutdown());
        trayIcon = ThemeTrayIcon();
        tray = new Forms.NotifyIcon
        {
            Icon = trayIcon,
            Text = "Winky",
            ContextMenuStrip = menu,
            Visible = true
        };
        tray.DoubleClick += (_, _) => OpenOverlay();
        tray.BalloonTipClicked += (_, _) =>
        {
            if (balloonAction is { } action)
                action();
            else if (notifiedFile is string file)
                Overlay.RevealOutput(file);
        };
        tray.BalloonTipClosed += (_, _) =>
        {
            notifiedFile = null;
            balloonAction = null;
        };
        // Updates: first check a minute after startup (not to slow it down), then once a day.
        updateTimer.Tick += (_, _) =>
        {
            updateTimer.Interval = TimeSpan.FromHours(24);
            CheckForUpdates(manual: false);
        };
        updateTimer.Start();
        presence.SetEnabled(theme.ShareUsage);
        if (registeredId is null)
            tray.ShowBalloonTip(4000, "Winky", "This shortcut is already in use. Open Winky from the system tray.", Forms.ToolTipIcon.Info);

        if (options.Updated)
            Notify($"Winky is now version {Updater.Current}. Shortcut and settings are the same.", null, Forms.ToolTipIcon.Info);
        if (options.Tutorial)
            StartTutorial();
        else if (!options.Background)
            OpenOverlay();
    }

    internal string ShortcutText => theme.EffectiveShortcut.ToString();

    internal static void LogError(Exception error)
    {
        try
        {
            System.IO.Directory.CreateDirectory(AppPaths.LocalData);
            System.IO.File.AppendAllText(System.IO.Path.Combine(AppPaths.LocalData, "errors.log"), $"{DateTime.Now:s} {error}{Environment.NewLine}");
        }
        catch (Exception) { }
    }

    internal void StartTutorial()
    {
        if (settings != null)
        {
            settings.Activate();
            return;
        }
        OpenOverlay();
        if (overlay is null)
            return;
        tutorial?.Stop();
        tutorial = new Tutorial(overlay, ShortcutText);
        tutorial.Finished += () => tutorial = null;
        tutorial.Start();
    }

    // ---- Updates ----

    private readonly System.Windows.Threading.DispatcherTimer updateTimer = new() { Interval = TimeSpan.FromMinutes(1) };
    private Forms.ToolStripItem? updateItem;
    private Updater.Release? availableRelease;
    private Updater.Update? readyUpdate;
    private UpdateStage updateStage = UpdateStage.None;
    private double updateProgress;
    private Action? balloonAction;

    private bool OverlayShown => overlay?.IsVisible == true;

    // One place for the update icon in the palette and the tray item.
    private void ShowUpdateState()
    {
        var version = readyUpdate?.Version ?? availableRelease?.Version ?? Updater.Current;
        overlay?.ShowUpdate(updateStage, version, updateProgress);
        if (updateItem is null)
            return;
        updateItem.Enabled = updateStage is not (UpdateStage.Checking or UpdateStage.Downloading);
        updateItem.Text = updateStage switch
        {
            UpdateStage.Checking => "Checking for updates…",
            UpdateStage.Available => $"Download update {version}",
            UpdateStage.Downloading => $"Downloading update… {updateProgress:0%}",
            UpdateStage.Ready => $"Install update {version}",
            _ => "Check for updates",
        };
    }

    // The update icon (or the tray item): check when there's nothing new, download when there is, install once downloaded.
    private void UpdateClicked()
    {
        switch (updateStage)
        {
            case UpdateStage.Available: DownloadUpdate(); break;
            case UpdateStage.Ready: InstallUpdate(); break;
            case UpdateStage.Checking or UpdateStage.Downloading: ShowUpdateState(); break;
            default: CheckForUpdates(manual: true); break;
        }
    }

    private async void CheckForUpdates(bool manual)
    {
        if (updateStage is UpdateStage.Checking or UpdateStage.Downloading or UpdateStage.Ready)
            return;
        var before = updateStage;
        updateStage = UpdateStage.Checking;
        ShowUpdateState();
        var check = await Updater.CheckAsync();
        if (check.Newer is { } release)
        {
            availableRelease = release;
            readyUpdate = await System.Threading.Tasks.Task.Run(() => Updater.Downloaded(release));
            updateStage = readyUpdate is null ? UpdateStage.Available : UpdateStage.Ready;
            ShowUpdateState();
            if (!OverlayShown)
            {
                Notify(readyUpdate is null ? $"Winky {release.Version} is available. Click here to download it."
                                           : $"Winky {release.Version} is downloaded. Click here to install it.", null, Forms.ToolTipIcon.Info);
                balloonAction = readyUpdate is null ? DownloadUpdate : InstallUpdate;
            }
            return;
        }
        // A quiet daily check that can't reach the server leaves the icon as it was.
        updateStage = check.Reached ? UpdateStage.UpToDate : manual ? UpdateStage.Failed : before;
        ShowUpdateState();
        if (manual && !OverlayShown)
            Notify(check.Reached ? $"Winky {Updater.Current} is up to date." : "Couldn't check for updates. Try again later.", null, Forms.ToolTipIcon.Info);
    }

    private async void DownloadUpdate()
    {
        if (availableRelease is not { } release || updateStage is UpdateStage.Downloading or UpdateStage.Ready)
            return;
        updateStage = UpdateStage.Downloading;
        updateProgress = 0;
        ShowUpdateState();
        var progress = new Progress<double>(share =>
        {
            updateProgress = share;
            ShowUpdateState();
        });
        readyUpdate = await Updater.DownloadAsync(release, progress);
        if (readyUpdate is null)
        {
            updateStage = UpdateStage.Available;
            ShowUpdateState();
            overlay?.ShowUpdateNote("The download didn't finish", "Check your connection and try again.");
            if (!OverlayShown)
                Notify("The update download didn't finish. Try again from the update icon.", null, Forms.ToolTipIcon.Warning);
            return;
        }
        updateStage = UpdateStage.Ready;
        ShowUpdateState();
        if (!OverlayShown)
        {
            Notify($"Winky {release.Version} is downloaded. Click here to install it.", null, Forms.ToolTipIcon.Info);
            balloonAction = InstallUpdate;
        }
    }

    // The downloaded setup does the rest: it closes Winky, keeps settings and shortcut, and starts the new version.
    private void InstallUpdate()
    {
        if (readyUpdate is not { } update || !System.IO.File.Exists(update.Setup))
        {
            readyUpdate = null;
            updateStage = availableRelease is null ? UpdateStage.None : UpdateStage.Available;
            ShowUpdateState();
            return;
        }
        try
        {
            // --update: no pages, the setup keeps folder, shortcut and options, then starts Winky again.
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(update.Setup, "--update") { UseShellExecute = true })?.Dispose();
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // Canceled at the Windows prompt: the update stays in the menu.
        }
    }

    // Tray notification when a conversion finishes with the overlay closed; clicking it opens the folder.
    internal void Notify(string message, string? file) =>
        Notify(message, file, file is null ? Forms.ToolTipIcon.Warning : Forms.ToolTipIcon.Info);

    private void Notify(string message, string? file, Forms.ToolTipIcon icon)
    {
        if (tray is null)
            return;
        balloonAction = null;
        notifiedFile = file;
        tray.ShowBalloonTip(5000, "Winky", message, icon);
    }

    internal bool ArmPhotoshopShortcut(string payload) => photoshopShortcut?.Arm(payload) == true;

    private void OpenOverlay()
    {
        if (settings != null)
        {
            settings.Activate();
            return;
        }
        if (overlay is null)
        {
            overlay = new Overlay();
            overlay.SettingsRequested += OpenSettings;
            overlay.UpdateClicked += UpdateClicked;
            overlay.UpdateInstallRequested += InstallUpdate;
            ShowUpdateState();
        }
        overlay.ApplyTheme(theme);
        overlay.OpenOnPointerMonitor();
    }

    private void OpenSettings() => OpenSettings(null);

    private void OpenSettings(string? page)
    {
        if (settings != null)
        {
            if (page is not null)
                settings.ShowPage(page);
            settings.Activate();
            return;
        }

        bool returnToOverlay = overlay?.IsVisible == true;
        overlay?.Hide();
        settings = new SettingsWindow(theme, SaveSettings, presence) { PauseShortcut = PauseShortcut };
        if (page is not null)
            settings.ShowPage(page);
        try
        {
            if (settings.ShowDialog() == true)
            {
                overlay?.ApplyTheme(theme);
            }
        }
        finally
        {
            settings = null;
        }
        if (returnToOverlay)
            OpenOverlay();
    }

    // While Settings record a new shortcut the current one is let go, otherwise Windows hands its keys to the
    // hotkey and Settings never see them (e.g. Shift + C can't be chosen again while it's the shortcut).
    private void PauseShortcut(bool paused)
    {
        if (registeredId is not int id || messages is null)
            return;
        if (paused)
            UnregisterHotKey(messages.Handle, id);
        else if (!Register(id, theme.EffectiveShortcut))
            registeredId = null; // taken meanwhile: the next save registers again
    }

    private bool Register(int id, OpeningShortcut shortcut) =>
        RegisterHotKey(messages!.Handle, id, shortcut.Modifiers | 0x4000, shortcut.VirtualKey);

    private string? SaveSettings(WheelTheme candidate)
    {
        int? newId = null;
        if (registeredId is null || candidate.EffectiveShortcut != theme.EffectiveShortcut)
        {
            int id = registeredId == 1 ? 2 : 1;
            if (Register(id, candidate.EffectiveShortcut))
                newId = id;
            else if (candidate.EffectiveShortcut != theme.EffectiveShortcut)
                return "This shortcut is unavailable. Try a different key combination.";
        }

        try
        {
            candidate.Save();
        }
        catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException)
        {
            if (newId is int pending) UnregisterHotKey(messages!.Handle, pending);
            return "Could not save settings.";
        }

        if (newId is int replacement)
        {
            if (registeredId is int previous) UnregisterHotKey(messages!.Handle, previous);
            registeredId = replacement;
        }
        theme = candidate;
        presence.SetEnabled(theme.ShareUsage);
        Upscaler.PreferCpu = candidate.UpscaleOnCpu;
        RefreshTrayIcon();
        return null;
    }

    // The tray icon follows the theme: same gradient as the icon in the palette.
    private System.Drawing.Icon ThemeTrayIcon()
    {
        WheelTheme.TryColor(theme.Background, out var background);
        WheelTheme.TryColor(theme.Accent, out var accent);
        int size = Math.Max(16, Forms.SystemInformation.SmallIconSize.Width);
        try
        {
            return GlossIcon.TrayIcon(GlossIcon.Create(accent, background), size);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine(error);
            using var iconStream = GetResourceStream(new Uri("Assets/Brand/Winky-Gloss.ico", UriKind.Relative)).Stream;
            using var icon = new System.Drawing.Icon(iconStream, Forms.SystemInformation.SmallIconSize);
            return (System.Drawing.Icon)icon.Clone();
        }
    }

    private void RefreshTrayIcon()
    {
        if (tray is null)
            return;
        var previous = trayIcon;
        trayIcon = ThemeTrayIcon();
        tray.Icon = trayIcon;
        previous?.Dispose();
    }

    private IntPtr OnMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == ActivateMessage)
        {
            handled = true;
            if (wParam.ToInt32() == 1)
                StartTutorial();
            else
                OpenOverlay();
            return IntPtr.Zero;
        }
        if (message == 0x0312 && wParam.ToInt32() == registeredId)
        {
            handled = true;
            if (overlay?.IsVisible == true)
                overlay.Hide();
            else
                OpenOverlay();
        }
        return IntPtr.Zero;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        presence.Dispose();
        if (registeredId is int id && messages != null) UnregisterHotKey(messages.Handle, id);
        photoshopShortcut?.Dispose();
        PhotoshopBridge?.Dispose();
        messages?.Dispose();
        tray?.Dispose();
        trayIcon?.Dispose();
        menu?.Dispose();
        instance?.Dispose();
        base.OnExit(e);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string? className, string? title);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr window, int id);
}


