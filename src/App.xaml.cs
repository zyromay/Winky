using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Forms = System.Windows.Forms;

namespace Winky;

public partial class App : Application
{
    internal static string[] LaunchArgs = Array.Empty<string>();
    private IntPtr trayHostHwnd;
    private bool ManagedByTray => trayHostHwnd != IntPtr.Zero;
    private HwndSource? messages;
    private Forms.NotifyIcon? tray;
    private System.Drawing.Icon? trayIcon;
    private Forms.ContextMenuStrip? menu;
    private Overlay? overlay;
    private Overlay.IdleState? overlayIdleState;
    private readonly System.Windows.Threading.DispatcherTimer overlayIdleTimer = new() { Interval = TimeSpan.FromSeconds(15) };
    private int? registeredId;
    private WheelTheme theme = WheelTheme.Load();
    private readonly LivePresence presence = new();
    private SettingsWindow? settings;
    private string? notifiedFile;
    private PhotoshopShortcut? photoshopShortcut;
    internal PhotoshopBridge? PhotoshopBridge { get; private set; }
    private System.Threading.Mutex? instance;
    private readonly System.Threading.CancellationTokenSource probeCancel = new();
    private Tutorial? tutorial;
    // Message a second Winky instance sends to the first one before closing (wParam: 0 open, 1 tour).
    private const int ActivateMessage = 0x8000 + 0x57;
    private const int YouTubeMessage = 0x8000 + 0x58;
    private string? pendingVideo;
    private const string MessageWindow = "Winky";

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        string[] args = LaunchArgs.Length > 0 ? LaunchArgs : e.Args;
        if (args is ["--probe-backend"])
        {
            RunBackendProbeAndExit();
            return;
        }
        ParseUiWorkerArgs(args);
        var video = YouTubeLink.Parse(args);
        if (args is ["--youtube", ..] && video is null)
        {
            Shutdown();
            return;
        }
        var options = StartupOptions.Parse(video is null ? args : Array.Empty<string>());
        if (!ManagedByTray)
        {
            // Single instance: with the Start menu shortcut and autostart, a second copy
            // couldn't register the shortcut and would add a second tray icon.
            instance = new System.Threading.Mutex(true, @"Local\Winky.Instance", out bool first);
            if (!first)
            {
                // The first instance may still be starting between mutex creation and HwndSource.
                IntPtr running = IntPtr.Zero;
                for (int attempt = 0; attempt < 40; attempt++)
                {
                    running = FindWindowEx(new IntPtr(-3), IntPtr.Zero, null, MessageWindow);
                    if (running != IntPtr.Zero) break;
                    System.Threading.Thread.Sleep(50);
                }
                if (running != IntPtr.Zero && video != null)
                    PostMessage(running, YouTubeMessage, YouTubeLink.Pack(video.AsSpan(0, 6)), YouTubeLink.Pack(video.AsSpan(6)));
                else if (running != IntPtr.Zero)
                    PostMessage(running, ActivateMessage, new IntPtr(options.Tutorial ? 1 : 0), IntPtr.Zero);
                instance.Dispose();
                instance = null;
                Shutdown();
                return;
            }
        }
        // Safety net: an unexpected error is logged and the app stays open in the tray.
        DispatcherUnhandledException += (_, args) =>
        {
            args.Handled = true;
            if (IsGraphicsLoss(args.Exception))
            {
                RestartAfterGraphicsLoss(args.Exception);
                return;
            }
            LogError(args.Exception);
            Notify("Something went wrong. Winky is still running.", null);
        };
        WpfImageCodec.Install();
        photoshopShortcut = new PhotoshopShortcut(Dispatcher, message => Notify(message, null));
        PhotoshopBridge = new PhotoshopBridge();
        Upscaler.PreferCpu = theme.UpscaleOnCpu;
        BackgroundRemover.PreferCpu = theme.EffectiveCutoutOnCpu;
        if (!ManagedByTray && !theme.UpscaleOnCpu)
            // Long after the start: whoever has just opened Winky is about to use it.
            _ = ProbeBackendOutOfProcessAsync(probeCancel.Token, TimeSpan.FromSeconds(90));
        messages = new HwndSource(new HwndSourceParameters(ManagedByTray ? TrayIpc.UiWindowTitle : MessageWindow) { ParentWindow = new IntPtr(-3) });
        messages.AddHook(OnMessage);
        // Only the full setup passes a shortcut (updates start with --updated): it is saved as from Settings, so existing
        // styles and the accepted terms are kept.
        if (options.Shortcut is { IsValid: true } chosen && chosen != theme.EffectiveShortcut)
        {
            // Persist the setup choice even if the old instance hasn't released it yet.
            theme = theme with { Shortcut = chosen };
            try
            {
                theme.Save();
                if (ManagedByTray)
                    TrayIpc.PostMessageW(trayHostHwnd, TrayIpc.MsgReloadTheme, IntPtr.Zero, IntPtr.Zero);
            }
            catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException)
            {
                LogError(error);
                MessageBox.Show("Winky could not save your shortcut. Please save it again in Settings.", "Winky");
            }
        }

        overlayIdleTimer.Tick += (_, _) =>
        {
            overlayIdleTimer.Stop();
            DisposeIdleOverlay();
        };
        presence.SetEnabled(theme.MayShare);

        if (ManagedByTray)
        {
            TrayIpc.PostMessageW(trayHostHwnd, TrayIpc.MsgUiReady, messages.Handle, new IntPtr(Environment.ProcessId));
            SyncTrayState();
            ScheduleIdleCheck(TimeSpan.FromSeconds(20));
            return;
        }

        if (registeredId is null && Register(1, theme.EffectiveShortcut)) registeredId = 1;

        menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open Winky", null, (_, _) => OpenOverlay());
        menu.Items.Add("Quick tour", null, (_, _) => StartTutorial());
        menu.Items.Add("What's new", null, (_, _) => ShowNews(false));
        var lastResult = menu.Items.Add("Last result", null, (_, _) =>
        {
            if (settings is not null)
                return;
            OpenOverlay();
            overlay?.ShowRecentResult();
        });
        menu.Opening += (_, _) => lastResult.Enabled = overlay?.HasRecentResult == true || overlayIdleState?.HasRecentResult == true;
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
            var action = balloonAction;
            string? file = notifiedFile;
            balloonAction = null;
            notifiedFile = null;
            if (action is not null)
                action();
            else if (file is not null)
                Overlay.RevealOutput(file);
        };
        tray.BalloonTipClosed += (_, _) =>
        {
            if (Environment.TickCount64 - balloonShownAt < 250)
                return;
            notifiedFile = null;
            balloonAction = null;
        };
        // Updates: first check a minute after startup (not to slow it down), then as UpdateSchedule says.
        updateTimer.Tick += (_, _) =>
        {
            updateTimer.Stop();
            CheckForUpdates(manual: false);
        };
        updateTimer.Start();
        Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged;
        if (registeredId is null)
            tray.ShowBalloonTip(4000, "Winky", "This shortcut is already in use. Open Winky from the system tray.", Forms.ToolTipIcon.Info);

        if (options.Updated)
        {
            Updater.CleanOldDownloads();
            if (!theme.TermsAccepted)
                Notify($"Winky is now version {Updater.Current}. Shortcut and settings are the same.", null, Forms.ToolTipIcon.Info);
        }
        if (video != null)
            OpenVideo(video);
        // Updated or installed again: what changed comes first. A new user has the terms and the tour instead.
        else if (theme.TermsAccepted && (options.Updated || options.Shortcut is not null))
            ShowNewsWhenFree(options.Tutorial);
        else if (options.Tutorial)
            StartTutorial();
        else if (!options.Background)
            OpenOverlay();
    }

    private void ParseUiWorkerArgs(string[] args)
    {
        string? lastFile = null, lastSource = null;
        bool lastTemp = false, lastUpscaled = false;
        foreach (string arg in args)
        {
            if (arg.StartsWith("--tray-hwnd=", StringComparison.OrdinalIgnoreCase)
                && long.TryParse(arg["--tray-hwnd=".Length..], System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out long h) && h != 0)
                trayHostHwnd = new IntPtr(h);
            else if (arg.StartsWith("--last-result=", StringComparison.OrdinalIgnoreCase))
                lastFile = arg["--last-result=".Length..];
            else if (arg.Equals("--last-temp", StringComparison.OrdinalIgnoreCase))
                lastTemp = true;
            else if (arg.StartsWith("--last-source=", StringComparison.OrdinalIgnoreCase))
                lastSource = arg["--last-source=".Length..];
            else if (arg.Equals("--last-upscaled", StringComparison.OrdinalIgnoreCase))
                lastUpscaled = true;
        }
        if (!string.IsNullOrEmpty(lastFile))
            overlayIdleState = new Overlay.IdleState(lastFile, lastTemp, lastSource, null, lastUpscaled);
    }

    private void ScheduleIdleCheck(TimeSpan delay)
    {
        overlayIdleTimer.Stop();
        overlayIdleTimer.Interval = delay;
        overlayIdleTimer.Start();
    }

    private void SyncTrayState()
    {
        if (!ManagedByTray || !TrayIpc.IsWindow(trayHostHwnd))
            return;
        var version = updateStage is UpdateStage.Available or UpdateStage.Downloading or UpdateStage.Ready
            ? readyUpdate?.Version ?? availableRelease?.Version ?? Updater.Current
            : Updater.Current;
        bool enabled = updateStage is not (UpdateStage.Checking or UpdateStage.Downloading);
        string text = updateStage switch
        {
            UpdateStage.Checking => "Checking for updates…",
            UpdateStage.Available => $"Download update {version}",
            UpdateStage.Downloading => $"Downloading update… {updateProgress:0%}",
            UpdateStage.Ready => $"Install update {version}",
            _ => "Check for updates",
        };
        var state = overlay?.CaptureIdleState() ?? overlayIdleState;
        string payload = string.Join("\n",
            enabled ? "1" : "0",
            text,
            state?.RecentFile ?? "",
            state?.RecentTemporary == true ? "1" : "0",
            state?.RecentSource ?? "",
            state?.RecentUpscaled == true ? "1" : "0");
        TrayIpc.SendCopyData(trayHostHwnd, TrayIpc.CopyUiState, payload);
    }

    private async void RunBackendProbeAndExit()
    {
        try
        {
            WpfImageCodec.Install();
            await UpscaleBackend.ProbeAsync(System.Threading.CancellationToken.None, TimeSpan.Zero);
        }
        catch (Exception error)
        {
            LogError(error);
        }
        finally
        {
            Shutdown();
        }
    }

    // Runs the one-time DirectML/D3D12 benchmark in a short-lived helper process so its native DLLs,
    // shader compiler caches and driver heaps are reclaimed by Windows instead of staying in the tray process.
    private static async System.Threading.Tasks.Task ProbeBackendOutOfProcessAsync(System.Threading.CancellationToken cancellationToken, TimeSpan delay)
    {
        if (!AiSession.Upscaling.UseGpu || UpscaleBackend.HasCachedDecision || UpscaleBackend.LoadCached())
            return;
        if (Environment.ProcessPath is not string program || !System.IO.File.Exists(program))
        {
            await UpscaleBackend.ProbeAsync(cancellationToken, delay);
            return;
        }
        try
        {
            if (delay > TimeSpan.Zero)
                await System.Threading.Tasks.Task.Delay(delay, cancellationToken);
            while (!AiSession.Idle)
                await System.Threading.Tasks.Task.Delay(1000, cancellationToken);
            if (!AiSession.Upscaling.UseGpu || UpscaleBackend.HasCachedDecision || UpscaleBackend.LoadCached())
                return;
            var info = new System.Diagnostics.ProcessStartInfo(program, "--probe-backend")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var child = System.Diagnostics.Process.Start(info);
            if (child is null)
                return;
            try { child.PriorityClass = System.Diagnostics.ProcessPriorityClass.BelowNormal; }
            catch (Exception) { }
            using var cancelKill = cancellationToken.Register(() =>
            {
                try { if (!child.HasExited) child.Kill(); }
                catch (Exception) { }
            });
            await child.WaitForExitAsync(cancellationToken);
            UpscaleBackend.LoadCached();
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            System.Diagnostics.Debug.WriteLine($"Out-of-process backend probe failed: {error.Message}");
        }
    }

    // The graphics driver restarted or ran out of memory and took WPF's drawing with it. WPF never recovers: every window
    // stays frozen or empty and each message raises the same error, so only a new Winky helps.
    private static bool IsGraphicsLoss(Exception error) =>
        error is COMException { HResult: unchecked((int)0x88980406) }; // UCEERR_RENDERTHREADFAILURE

    private readonly long startedAt = Environment.TickCount64;
    private System.Windows.Threading.DispatcherTimer? restart;

    private void RestartAfterGraphicsLoss(Exception error)
    {
        if (restart is not null)
            return;
        LogError(error);
        // A job doesn't need the windows: let it finish and save first.
        restart = new() { Interval = TimeSpan.FromSeconds(1) };
        restart.Tick += (_, _) =>
        {
            if (overlay?.Working == true)
                return;
            restart.Stop();
            bool open = overlay?.IsVisible == true;
            StopWork();
            tray?.Dispose();
            if (registeredId is int id && messages != null)
                UnregisterHotKey(messages.Handle, id);
            instance?.Dispose(); // or the new one would find this one and close
            if (ManagedByTray)
            {
                Environment.Exit(1);
                return;
            }
            // Lost again within a minute of starting: the graphics are not back, and trying forever would not help.
            if (Environment.TickCount64 - startedAt > 60_000 && Environment.ProcessPath is string program)
            {
                try
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(program, open ? "" : "--background") { UseShellExecute = false })?.Dispose();
                }
                catch (System.ComponentModel.Win32Exception failure) { LogError(failure); }
            }
            Environment.Exit(1); // a normal shutdown would wait for the drawing that is gone
        };
        restart.Start();
    }

    // Whatever is still running ends with Winky, and its half-written files go away.
    private void StopWork()
    {
        overlay?.Abandon();
        ExternalTools.StopAll();
        Unfinished.Discard();
    }

    internal string ShortcutText => theme.EffectiveShortcut.ToString();

    private static readonly object logLock = new();
    private const long MaxLogBytes = 512 * 1024;

    internal static void LogError(Exception error)
    {
        lock (logLock)
        {
            try
            {
                System.IO.Directory.CreateDirectory(AppPaths.LocalData);
                string path = System.IO.Path.Combine(AppPaths.LocalData, "errors.log");
                if (System.IO.File.Exists(path) && new System.IO.FileInfo(path).Length > MaxLogBytes)
                    System.IO.File.WriteAllText(path, "");
                System.IO.File.AppendAllText(path, $"{DateTime.Now:s} {error}{Environment.NewLine}");
            }
            catch (Exception) { }
        }
    }

    private WhatsNew? news;
    private bool pendingNewsWait;

    private void ShowNews(bool tour)
    {
        if (settings is not null || gate is not null)
        {
            (settings ?? (Window)gate!).Activate();
            return;
        }
        if (news is null)
        {
            overlay?.Hide();
            news = new WhatsNew(theme, tour ? "Start the quick tour" : "Open Winky", tour ? StartTutorial : OpenOverlay);
            news.Closed += (_, _) =>
            {
                news = null;
                if (ManagedByTray && !OverlayShown && settings is null && tutorial is null)
                    ScheduleIdleCheck(TimeSpan.FromSeconds(15));
            };
            news.ShowInFront();
        }
        else
            news.Activate();
    }

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int state);

    // On its own, never over a game, a video or a presentation in full screen, nor over a palette already in use.
    private void ShowNewsWhenFree(bool tour)
    {
        bool Free() => !OverlayShown && settings is null && gate is null
            && (SHQueryUserNotificationState(out int state) != 0 || state is not (2 or 3 or 4)); // busy, Direct3D full screen, presentation
        if (Free())
        {
            ShowNews(tour);
            return;
        }
        pendingNewsWait = true;
        var wait = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        wait.Tick += (_, _) =>
        {
            if (news is null && !Free())
                return;
            wait.Stop();
            pendingNewsWait = false;
            if (news is null)
                ShowNews(tour);
        };
        wait.Start();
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
        tutorial = new Tutorial(overlay, ShortcutText, () => theme.PointerImage, () => SaveSettings(theme with { PointerImage = true }));
        tutorial.Finished += () =>
        {
            tutorial = null;
            AnnounceUpdate();
            if (ManagedByTray && !OverlayShown)
                ScheduleIdleCheck(TimeSpan.FromSeconds(15));
        };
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
    private long balloonShownAt;

    private bool OverlayShown => overlay?.IsVisible == true;

    // One place for the update icon in the palette and the tray item.
    private void ShowUpdateState()
    {
        var version = updateStage is UpdateStage.Available or UpdateStage.Downloading or UpdateStage.Ready
            ? readyUpdate?.Version ?? availableRelease?.Version ?? Updater.Current
            : Updater.Current;
        overlay?.ShowUpdate(updateStage, version, updateProgress);
        SyncTrayState();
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

    private readonly UpdateSchedule updateSchedule = new();
    private bool checking, checkAsked;
    private Version? notifiedVersion;

    // After sleep the timer may be hours late: look again once the network is likely back.
    private void OnPowerModeChanged(object sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        if (e.Mode == Microsoft.Win32.PowerModes.Resume)
            Dispatcher.BeginInvoke(() => ScheduleCheck(TimeSpan.FromSeconds(30)));
    }

    private void ScheduleCheck(TimeSpan delay)
    {
        if (ManagedByTray)
            return;
        updateTimer.Stop();
        updateTimer.Interval = delay;
        updateTimer.Start();
    }

    // The bubble opens by itself once per version: right away with the palette open, otherwise at its next opening.
    private void AnnounceUpdate() => Dispatcher.BeginInvoke(() =>
    {
        if (tutorial is not null || !OverlayShown || updateStage is not (UpdateStage.Available or UpdateStage.Ready)
            || (readyUpdate?.Version ?? availableRelease?.Version) is not { } version || !UpdateNews.IsNew(version))
            return;
        UpdateNews.Told(version);
        overlay!.AnnounceUpdate();
    }, System.Windows.Threading.DispatcherPriority.Background);

    // An automatic check is silent: the icon changes only if it finds something. A click during one turns it into a visible one.
    private async void CheckForUpdates(bool manual)
    {
        if (updateStage is UpdateStage.Downloading or UpdateStage.Ready)
        {
            ScheduleCheck(UpdateSchedule.Regular);
            return;
        }
        if (manual)
        {
            checkAsked = true;
            updateStage = UpdateStage.Checking;
            ShowUpdateState();
        }
        if (checking)
            return;
        checking = true;
        bool reached = false;
        try
        {
            var check = await Updater.CheckAsync();
            reached = check.Reached;
            var downloaded = check.Newer is { } found ? await System.Threading.Tasks.Task.Run(() => Updater.Downloaded(found)) : null;
            if (updateStage is UpdateStage.Downloading or UpdateStage.Ready)
                return; // a download started meanwhile
            manual = checkAsked;
            if (check.Newer is { } release)
            {
                availableRelease = release;
                readyUpdate = downloaded;
                updateStage = readyUpdate is null ? UpdateStage.Available : UpdateStage.Ready;
                ShowUpdateState();
                AnnounceUpdate();
                if (!OverlayShown && (manual || notifiedVersion != release.Version && UpdateNews.IsNew(release.Version)))
                {
                    notifiedVersion = release.Version;
                    Notify(readyUpdate is null ? $"Winky {release.Version} is available. Click here to download it."
                                               : $"Winky {release.Version} is downloaded. Click here to install it.",
                        null, Forms.ToolTipIcon.Info, readyUpdate is null ? DownloadUpdate : InstallUpdate);
                }
                return;
            }
            if (check.Reached)
                availableRelease = null;
            // A quiet check that can't reach the server leaves the icon as it was.
            if (check.Reached)
                updateStage = UpdateStage.UpToDate;
            else if (manual)
                updateStage = UpdateStage.Failed;
            ShowUpdateState();
            if (manual && !OverlayShown)
                Notify(check.Reached ? $"Winky {Updater.Current} is up to date." : "Couldn't check for updates. Try again later.", null, Forms.ToolTipIcon.Info);
        }
        catch (Exception error)
        {
            LogError(error);
            if (updateStage == UpdateStage.Checking)
                updateStage = UpdateStage.Failed;
            ShowUpdateState();
        }
        finally
        {
            checking = checkAsked = false;
            ScheduleCheck(updateSchedule.Next(reached));
        }
    }

    private async void DownloadUpdate()
    {
        if (availableRelease is not { } release || updateStage is UpdateStage.Downloading or UpdateStage.Ready)
            return;
        updateStage = UpdateStage.Downloading;
        updateProgress = 0;
        ShowUpdateState();
        try
        {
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
                Notify($"Winky {release.Version} is downloaded. Click here to install it.", null, Forms.ToolTipIcon.Info, InstallUpdate);
        }
        catch (Exception error)
        {
            LogError(error);
            updateStage = UpdateStage.Available;
            ShowUpdateState();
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

    private void Notify(string message, string? file, Forms.ToolTipIcon icon, Action? onClick = null)
    {
        if (ManagedByTray)
        {
            if (file is not null)
                SyncTrayState();
            if (TrayIpc.IsWindow(trayHostHwnd))
            {
                int code = icon switch { Forms.ToolTipIcon.Warning => 2, Forms.ToolTipIcon.Error => 3, _ => 1 };
                string actionKind = onClick == DownloadUpdate ? "download" : onClick == InstallUpdate ? "install" : "";
                TrayIpc.SendCopyData(trayHostHwnd, TrayIpc.CopyNotify, $"{code}\n{actionKind}\n{file ?? ""}\n{message}");
            }
            return;
        }
        if (tray is null)
            return;
        balloonAction = onClick;
        notifiedFile = file;
        balloonShownAt = Environment.TickCount64;
        tray.ShowBalloonTip(5000, "Winky", message, icon);
    }

    internal bool ArmPhotoshopShortcut(string payload) => photoshopShortcut?.Arm(payload) == true;

    private void OpenVideo(string id)
    {
        pendingVideo = id;
        OpenOverlay();
        if (settings != null || gate != null || overlay is null) return;
        pendingVideo = null;
        overlay!.SetDownloadLink("https://www.youtube.com/watch?v=" + id);
    }

    private bool openingFromShortcut;

    private async void OpenFromShortcut(System.Drawing.Point? atCursor = null)
    {
        if (openingFromShortcut || !ReadyForInteraction()) return;
        openingFromShortcut = true;
        try
        {
            var image = theme.PointerImage && settings == null
                ? await (atCursor is { } pt ? PointerImage.CaptureAsync(pt, OverlayGlass.CaptureDesktop) : PointerImage.CaptureAsync())
                : null;
            if (OverlayShown) return;
            OpenOverlay();
            if (OverlayShown && theme.PointerImage)
                overlay!.ImportPointerTarget(image);
        }
        finally { openingFromShortcut = false; }
    }

    private PrivacyGate? gate;

    // Terms and privacy notice must be accepted before the palette, the shortcut or Settings open.
    // Decline quits Winky. The window states that statistics are on and where to turn them off; an earlier "off" is kept.
    private bool ReadyForInteraction()
    {
        if (gate != null) { gate.Activate(); return false; }
        if (theme.TermsAccepted && (theme.ChoiceRecorded || !presence.IsConfigured)) return true;
        gate = new PrivacyGate(theme, presence.IsConfigured);
        try
        {
            if (gate.ShowDialog() != true)
            {
                if (ManagedByTray && TrayIpc.IsWindow(trayHostHwnd))
                    TrayIpc.PostMessageW(trayHostHwnd, TrayIpc.MsgQuitAll, IntPtr.Zero, IntPtr.Zero);
                Shutdown();
                return false;
            }
            var updated = theme.AcceptTerms(presence.IsConfigured && gate.Share);
            try
            {
                updated.Save();
                theme = updated;
                if (ManagedByTray && TrayIpc.IsWindow(trayHostHwnd))
                    TrayIpc.PostMessageW(trayHostHwnd, TrayIpc.MsgReloadTheme, IntPtr.Zero, IntPtr.Zero);
            }
            catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException)
            {
                theme = theme.AcceptTerms(false);
                MessageBox.Show("Winky could not save your choice. Sharing is off for this session.", "Winky");
            }
            presence.SetEnabled(theme.MayShare);
        }
        finally { gate = null; }
        return true;
    }

    private void DisposeIdleOverlay()
    {
        if (overlay is not null && settings is null && tutorial is null && overlay.CanDisposeWhenIdle)
        {
            overlayIdleState = overlay.CaptureIdleState();
            overlay.Close();
            overlay = null;
            SyncTrayState();
        }
        if (!ManagedByTray)
            return;
        bool noWindows = overlay is null && settings is null && news is null && gate is null && tutorial is null && !pendingNewsWait;
        if (noWindows && !openingFromShortcut && AiSession.Idle
            && PhotoshopBridge?.PanelOpen != true && photoshopShortcut?.IsActive != true
            && !presence.HasPending
            && updateStage is not (UpdateStage.Checking or UpdateStage.Downloading))
        {
            SyncTrayState();
            Shutdown();
            return;
        }
        // Still waiting on the 45s AI model cache, an active Photoshop panel, or an event flush: check again shortly.
        if (overlay?.IsVisible != true && settings is null && news is null && gate is null && tutorial is null)
            ScheduleIdleCheck(TimeSpan.FromSeconds(10));
    }

    private void OpenOverlay()
    {
        if (!ReadyForInteraction()) return;
        if (settings != null)
        {
            settings.Activate();
            return;
        }
        overlayIdleTimer.Stop();
        if (overlay is null)
        {
            overlay = new Overlay();
            overlay.RestoreIdleState(overlayIdleState);
            overlayIdleState = null;
            overlay.SettingsRequested += OpenSettings;
            overlay.UpdateClicked += UpdateClicked;
            overlay.UpdateInstallRequested += InstallUpdate;
            overlay.IsVisibleChanged += (_, _) =>
            {
                if (overlay is null) return;
                if (overlay.IsVisible)
                    overlayIdleTimer.Stop();
                else
                {
                    SyncTrayState();
                    if (overlay.CanDisposeWhenIdle || ManagedByTray)
                        ScheduleIdleCheck(TimeSpan.FromSeconds(ManagedByTray ? 15 : 30));
                }
            };
            ShowUpdateState();
        }
        overlay.ApplyTheme(theme);
        overlay.OpenOnPointerMonitor();
        AnnounceUpdate();
    }

    private void OpenSettings() => OpenSettings(null);

    private void OpenSettings(string? page)
    {
        if (!ReadyForInteraction()) return;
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
        if (pendingVideo != null)
            OpenVideo(pendingVideo);
        else if (returnToOverlay)
            OpenOverlay();
        else if (overlay?.CanDisposeWhenIdle == true || ManagedByTray)
            ScheduleIdleCheck(TimeSpan.FromSeconds(ManagedByTray ? 15 : 30));
    }

    // While Settings record a new shortcut the current one is let go, otherwise Windows hands its keys to the
    // hotkey and Settings never see them (e.g. Shift + C can't be chosen again while it's the shortcut).
    private void PauseShortcut(bool paused)
    {
        if (ManagedByTray)
        {
            if (TrayIpc.IsWindow(trayHostHwnd))
                TrayIpc.PostMessageW(trayHostHwnd, TrayIpc.MsgPauseHotkey, paused ? new IntPtr(1) : IntPtr.Zero, IntPtr.Zero);
            return;
        }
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
        candidate = candidate.PreserveChoice(theme);
        if (ManagedByTray)
        {
            if (!candidate.EffectiveShortcut.SameBinding(theme.EffectiveShortcut) && TrayIpc.IsWindow(trayHostHwnd))
            {
                TrayIpc.SendMessageTimeoutSimple(trayHostHwnd, TrayIpc.MsgTryHotkey,
                    new IntPtr(candidate.EffectiveShortcut.Modifiers), new IntPtr(candidate.EffectiveShortcut.VirtualKey),
                    0x0002, 2000, out IntPtr ok);
                if (ok == IntPtr.Zero)
                    return "This shortcut is unavailable. Try a different key combination.";
            }
            try
            {
                candidate.Save();
            }
            catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException)
            {
                return "Could not save settings.";
            }
            theme = candidate;
            presence.SetEnabled(theme.MayShare);
            Upscaler.PreferCpu = candidate.UpscaleOnCpu;
            BackgroundRemover.PreferCpu = candidate.EffectiveCutoutOnCpu;
            if (TrayIpc.IsWindow(trayHostHwnd))
                TrayIpc.PostMessageW(trayHostHwnd, TrayIpc.MsgReloadTheme, IntPtr.Zero, IntPtr.Zero);
            return null;
        }

        int? newId = null;
        if (registeredId is null || !candidate.EffectiveShortcut.SameBinding(theme.EffectiveShortcut))
        {
            int id = registeredId == 1 ? 2 : 1;
            if (Register(id, candidate.EffectiveShortcut))
                newId = id;
            else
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
        presence.SetEnabled(theme.MayShare);
        Upscaler.PreferCpu = candidate.UpscaleOnCpu;
        BackgroundRemover.PreferCpu = candidate.EffectiveCutoutOnCpu;
        if (!candidate.UpscaleOnCpu)
            _ = ProbeBackendOutOfProcessAsync(probeCancel.Token, TimeSpan.FromSeconds(90));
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
        if (message == TrayIpc.MsgUiCommand)
        {
            handled = true;
            HandleTrayCommand((int)wParam.ToInt64(), lParam);
            return IntPtr.Zero;
        }
        if (message == TrayIpc.WmCopyData && TrayIpc.TryReadCopyData(lParam, out int copyKind, out string copyText))
        {
            handled = true;
            if (copyKind == TrayIpc.CopyUiCommandText)
                HandleTrayTextCommand(copyText);
            return new IntPtr(1);
        }
        if (message == YouTubeMessage)
        {
            handled = true;
            if (YouTubeLink.Unpack(wParam, lParam) is string id)
                OpenVideo(id);
            return IntPtr.Zero;
        }
        if (message == ActivateMessage)
        {
            handled = true;
            if (wParam == (IntPtr)1)
                StartTutorial();
            else
                OpenOverlay();
            return IntPtr.Zero;
        }
        if (message == 0x0312 && registeredId is int hotkeyId && wParam == (IntPtr)hotkeyId)
        {
            handled = true;
            if (overlay?.IsVisible == true)
                overlay.Hide();
            else
                OpenFromShortcut();
        }
        return IntPtr.Zero;
    }

    private void HandleTrayCommand(int cmd, IntPtr lParam)
    {
        switch (cmd)
        {
            case TrayIpc.CmdOpenOverlay:
                OpenOverlay();
                break;
            case TrayIpc.CmdShortcut:
                if (overlay?.IsVisible == true)
                    overlay.Hide();
                else
                {
                    var (x, y) = TrayIpc.UnpackPoint(lParam);
                    OpenFromShortcut(new System.Drawing.Point(x, y));
                }
                break;
            case TrayIpc.CmdTutorial:
                StartTutorial();
                break;
            case TrayIpc.CmdNews:
                ShowNews(false);
                break;
            case TrayIpc.CmdNewsWhenFree:
                ShowNewsWhenFree(false);
                break;
            case TrayIpc.CmdNewsTour:
                ShowNewsWhenFree(true);
                break;
            case TrayIpc.CmdLastResult:
                if (settings is not null) return;
                OpenOverlay();
                overlay?.ShowRecentResult();
                break;
            case TrayIpc.CmdSettings:
                OpenSettings();
                break;
            case TrayIpc.CmdSettingsCommunity:
                OpenSettings("community");
                break;
            case TrayIpc.CmdUpdateClicked:
                UpdateClicked();
                break;
            case TrayIpc.CmdPhotoshopWake:
                // Keep UI worker alive while the Photoshop panel stays open; DisposeIdleOverlay checks PanelOpen.
                ScheduleIdleCheck(TimeSpan.FromSeconds(15));
                break;
            case TrayIpc.CmdUpdateCheck:
                CheckForUpdates(manual: false);
                break;
            case TrayIpc.CmdShutdown:
                Shutdown();
                break;
        }
    }

    private void HandleTrayTextCommand(string text)
    {
        if (text.StartsWith("youtube:", StringComparison.Ordinal))
            OpenVideo(text["youtube:".Length..]);
        else if (text == "balloon:download")
        {
            if (availableRelease is not null) DownloadUpdate();
            else UpdateClicked();
        }
        else if (text == "balloon:install")
        {
            if (readyUpdate is not null) InstallUpdate();
            else UpdateClicked();
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        overlayIdleTimer.Stop();
        updateTimer.Stop();
        StopWork();
        probeCancel.Cancel();
        probeCancel.Dispose();
        Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        tutorial?.Stop();
        tutorial = null;
        presence.Dispose();
        if (registeredId is int id && messages != null) UnregisterHotKey(messages.Handle, id);
        photoshopShortcut?.Dispose();
        PhotoshopBridge?.Dispose();
        messages?.Dispose();
        tray?.Dispose();
        tray = null;
        updateItem = null;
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


