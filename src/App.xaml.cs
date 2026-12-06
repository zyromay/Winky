using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Forms = System.Windows.Forms;

namespace LucaUtils;

public partial class App : Application
{
    private HwndSource? messages;
    private Forms.NotifyIcon? tray;
    private System.Drawing.Icon? trayIcon;
    private Forms.ContextMenuStrip? menu;
    private Overlay? overlay;
    private int? registeredId;
    private WheelTheme theme = WheelTheme.Load();
    private SettingsWindow? settings;
    private string? notifiedFile;
    private PhotoshopShortcut? photoshopShortcut;
    private System.Threading.Mutex? instance;
    private Tutorial? tutorial;
    // Message a second Winky instance sends to the first one before closing (wParam: 0 open, 1 tour).
    private const int ActivateMessage = 0x8000 + 0x57;
    private const string MessageWindow = "LucaUtils";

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
            try
            {
                System.IO.Directory.CreateDirectory(AppPaths.LocalData);
                System.IO.File.AppendAllText(System.IO.Path.Combine(AppPaths.LocalData, "errors.log"), $"{DateTime.Now:s} {args.Exception}{Environment.NewLine}");
            }
            catch (Exception) { }
            args.Handled = true;
            Notify("Something went wrong. Winky is still running.", null);
        };
        WpfImageCodec.Install();
        photoshopShortcut = new PhotoshopShortcut(Dispatcher, message => Notify(message, null));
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
        menu.Items.Add("Settings", null, (_, _) => OpenSettings());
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
            if (notifiedFile is string file)
                Overlay.RevealOutput(file);
        };
        tray.BalloonTipClosed += (_, _) => notifiedFile = null;
        if (registeredId is null)
            tray.ShowBalloonTip(4000, "Winky", "This shortcut is already in use. Open Winky from the system tray.", Forms.ToolTipIcon.Info);

        if (options.Tutorial)
            StartTutorial();
        else if (!options.Background)
            OpenOverlay();
    }

    internal string ShortcutText => theme.EffectiveShortcut.ToString();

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

    // Tray notification when a conversion finishes with the overlay closed; clicking it opens the folder.
    internal void Notify(string message, string? file)
    {
        if (tray is null)
            return;
        notifiedFile = file;
        tray.ShowBalloonTip(5000, "Winky", message, file is null ? Forms.ToolTipIcon.Warning : Forms.ToolTipIcon.Info);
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
        }
        overlay.ApplyTheme(theme);
        overlay.OpenOnPointerMonitor();
    }

    private void OpenSettings()
    {
        if (settings != null)
        {
            settings.Activate();
            return;
        }

        bool returnToOverlay = overlay?.IsVisible == true;
        overlay?.Hide();
        settings = new SettingsWindow(theme, SaveSettings);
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
        if (registeredId is int id && messages != null) UnregisterHotKey(messages.Handle, id);
        photoshopShortcut?.Dispose();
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


