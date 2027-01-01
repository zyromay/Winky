using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace Winky;

// Lightweight pure-Win32 tray host that owns the single-instance mutex, system tray icon, global hotkey,
// live online presence heartbeat, background update check, and Photoshop panel watcher.
// Never touches WPF, WinForms, GDI+, Direct3D, or System.Net.Http — keeping idle memory around 6-9 MB and 0 MB VRAM.
internal static class TrayHost
{
    private const int WmDestroy = 0x0002;
    private const int WmTimer = 0x0113;
    private const int WmPowerBroadcast = 0x0218;
    private const int PbtApmResumeAutomatic = 0x0012;
    private const int WmHotKey = 0x0312;
    private const int WmTrayIcon = 0x8000 + 0x70;
    private const int WmLButtonDblClk = 0x0203;
    private const int WmRButtonUp = 0x0205;
    private const int WmContextMenu = 0x007B;
    private const int NinBalloonUserClick = 0x0405;

    private const uint TimerHeartbeatId = 1;
    private const uint TimerStartupProbeId = 2;
    private const uint TimerUpdateCheckId = 3;

    private const uint MenuOpen = 1001;
    private const uint MenuTour = 1002;
    private const uint MenuNews = 1003;
    private const uint MenuLastResult = 1004;
    private const uint MenuCommunity = 1005;
    private const uint MenuSettings = 1006;
    private const uint MenuUpdate = 1007;
    private const uint MenuQuit = 1008;

    private static readonly string ThemeFile = AppPaths.LocalFile("theme.json");
    private static readonly string PresenceFile = AppPaths.LocalFile("presence.txt");
    private static readonly string BackendCacheFile = AppPaths.LocalFile("upscale-backend.json");
    private static readonly string PhotoshopFolder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), AppPaths.Name, "PhotoshopShortcut");

    private static IntPtr hwnd;
    private static IntPtr trayIconHandle;
    private static uint taskbarCreatedMsg;
    private static bool trayAdded;
    private static int registeredId;
    private static uint registeredMod;
    private static uint registeredVk;
    private static bool hotkeyPaused;

    private static ThemeSnapshot theme = ThemeSnapshot.Default;
    private static IntPtr uiHwnd;
    private static Process? uiProcess;
    private static int uiAliveFlag;
    private static long uiLaunchingUntil;
    private static readonly Queue<(int Cmd, IntPtr LParam, string? Text)> pendingUi = new();

    private static string updateMenuText = "Check for updates";
    private static bool updateMenuEnabled = true;
    private static string? lastResultFile;
    private static bool lastResultTemp;
    private static string? lastResultSource;
    private static bool lastResultUpscaled;

    private static string? balloonFile;
    private static string? balloonAction;
    private static long balloonShownAt;

    private static CancellationTokenSource? backgroundCts;
    private static Thread? presenceThread;
    private static Uri? serviceUri;
    private static int updateFailures;
    private static int updateChecking;
    private static bool shuttingDown;

    // Keep WndProc delegate rooted so GC never collects the native callback.
    private static WndProcDelegate? wndProcDelegate;

    private sealed record ThemeSnapshot(
        uint BackgroundRgb, uint AccentRgb, uint ShortcutMod, uint ShortcutVk,
        bool TermsAccepted, bool MayShare, bool UpscaleOnCpu)
    {
        internal static readonly ThemeSnapshot Default = new(0x190D26, 0xC77BFF, 6, 0x20, false, false, false);
    }

    internal static int Run(string[] args)
    {
        string? video = YouTubeLink.Parse(args);
        if (args is ["--youtube", ..] && video is null)
            return 0;

        ParseStartupArgs(args, out bool background, out bool tutorial, out bool updated,
            out bool hasShortcutArg, out uint argMod, out uint argVk, out string? rawShortcutArg);

        using var instance = new Mutex(true, TrayIpc.InstanceMutexName, out bool first);
        if (!first)
        {
            ForwardToRunningInstance(video, tutorial);
            return 0;
        }

        // Clean old setup downloads on --updated (pure file deletion, no WPF needed).
        if (updated)
            CleanOldSetupDownloads();

        serviceUri = ReadServiceUrl();
        theme = LoadThemeSnapshot();
        if (hasShortcutArg)
            theme = theme with { ShortcutMod = argMod, ShortcutVk = argVk };

        // Make sure tray icon renders crisp on High-DPI taskbars.
        try { SetProcessDpiAwarenessContext(new IntPtr(-4)); } catch { }

        taskbarCreatedMsg = RegisterWindowMessageW("TaskbarCreated");
        hwnd = CreateMessageWindow();
        if (hwnd == IntPtr.Zero)
            return 1;

        trayIconHandle = CreateGlossTrayIcon(theme.AccentRgb, theme.BackgroundRgb, Math.Max(16, GetSystemMetrics(49)));
        AddTrayIcon();

        RegisterCurrentHotkey(showBalloonOnFailure: true);

        backgroundCts = new CancellationTokenSource();
        presenceThread = new Thread(() => PresenceLoop(backgroundCts.Token))
        {
            IsBackground = true,
            Name = "Winky presence"
        };
        presenceThread.Start();

        // 2-second lightweight timer for UI liveness + Photoshop panel watcher.
        SetTimer(hwnd, TimerHeartbeatId, 2000, IntPtr.Zero);
        // 60-second initial update check (matches App.xaml.cs).
        SetTimer(hwnd, TimerUpdateCheckId, 60_000, IntPtr.Zero);
        // 90-second first-launch GPU probe if needed.
        if (!theme.UpscaleOnCpu && !File.Exists(BackendCacheFile))
            SetTimer(hwnd, TimerStartupProbeId, 90_000, IntPtr.Zero);

        // Decide whether to wake the UI immediately on startup (same rules as App.xaml.cs).
        if (video is not null)
            WakeUiWithText($"youtube:{video}", rawShortcutArg);
        else if (theme.TermsAccepted && (updated || hasShortcutArg))
            WakeUi(tutorial ? TrayIpc.CmdNewsTour : TrayIpc.CmdNewsWhenFree, IntPtr.Zero, rawShortcutArg);
        else if (tutorial)
            WakeUi(TrayIpc.CmdTutorial, IntPtr.Zero, rawShortcutArg);
        else if (!background)
            WakeUi(TrayIpc.CmdOpenOverlay, IntPtr.Zero, rawShortcutArg);
        else if (updated && !theme.TermsAccepted)
        {
            string ver = CurrentVersionString();
            ShowBalloon($"Winky is now version {ver}. Shortcut and settings are the same.", null, null, 1);
        }

        while (GetMessageW(out MSG msg, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }

        Cleanup();
        return 0;
    }

    private static void ForwardToRunningInstance(string? video, bool tutorial)
    {
        IntPtr running = IntPtr.Zero;
        for (int attempt = 0; attempt < 40; attempt++)
        {
            running = TrayIpc.FindWindowExW(new IntPtr(-3), IntPtr.Zero, null, TrayIpc.MessageWindowTitle);
            if (running != IntPtr.Zero)
                break;
            Thread.Sleep(50);
        }
        if (running == IntPtr.Zero)
            return;
        if (video is not null)
            TrayIpc.PostMessageW(running, TrayIpc.YouTubeMessage, YouTubeLink.Pack(video.AsSpan(0, 6)), YouTubeLink.Pack(video.AsSpan(6)));
        else
            TrayIpc.PostMessageW(running, TrayIpc.ActivateMessage, new IntPtr(tutorial ? 1 : 0), IntPtr.Zero);
    }

    private static void ParseStartupArgs(string[] args, out bool background, out bool tutorial, out bool updated,
        out bool hasShortcut, out uint mod, out uint vk, out string? rawShortcut)
    {
        background = tutorial = updated = hasShortcut = false;
        mod = 6;
        vk = 0x20;
        rawShortcut = null;
        foreach (string arg in args)
        {
            if (arg.Equals("--background", StringComparison.OrdinalIgnoreCase))
                background = true;
            else if (arg.Equals("--updated", StringComparison.OrdinalIgnoreCase))
                updated = background = true;
            else if (arg.Equals("--tutorial", StringComparison.OrdinalIgnoreCase))
                tutorial = true;
            else if (arg.StartsWith("--shortcut=", StringComparison.OrdinalIgnoreCase))
            {
                string[] parts = arg["--shortcut=".Length..].Split(',');
                if ((parts.Length == 2 || (parts.Length == 3 && parts[2] == "altgr"))
                    && uint.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out uint m)
                    && uint.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out uint k)
                    && (m & 7) != 0 && (m & ~7u) == 0 && k <= 255)
                {
                    hasShortcut = true;
                    mod = m;
                    vk = k;
                    rawShortcut = arg;
                }
            }
        }
    }

    private static void Cleanup()
    {
        shuttingDown = true;
        try { backgroundCts?.Cancel(); } catch { }
        try { backgroundCts?.Dispose(); } catch { }
        if (hwnd != IntPtr.Zero)
        {
            KillTimer(hwnd, TimerHeartbeatId);
            KillTimer(hwnd, TimerStartupProbeId);
            KillTimer(hwnd, TimerUpdateCheckId);
            if (registeredId != 0)
            {
                UnregisterHotKey(hwnd, registeredId);
                registeredId = 0;
            }
            RemoveTrayIcon();
        }
        ShutdownUiProcess(waitMs: 1500);
        if (trayIconHandle != IntPtr.Zero)
        {
            DestroyIcon(trayIconHandle);
            trayIconHandle = IntPtr.Zero;
        }
    }

    private static IntPtr CreateMessageWindow()
    {
        wndProcDelegate = WndProc;
        string className = "WinkyTrayHostClass";
        var wc = new WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
            lpfnWndProc = wndProcDelegate,
            hInstance = GetModuleHandleW(null),
            lpszClassName = className
        };
        RegisterClassExW(ref wc);
        return CreateWindowExW(0, className, TrayIpc.MessageWindowTitle, 0, 0, 0, 0, 0,
            new IntPtr(-3), IntPtr.Zero, wc.hInstance, IntPtr.Zero);
    }

    private static IntPtr WndProc(IntPtr h, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (taskbarCreatedMsg != 0 && msg == taskbarCreatedMsg)
        {
            trayAdded = false;
            AddTrayIcon();
            return IntPtr.Zero;
        }

        switch ((int)msg)
        {
            case WmHotKey:
                if (registeredId != 0 && wParam.ToInt64() == registeredId)
                {
                    GetCursorPos(out POINT pt);
                    WakeUi(TrayIpc.CmdShortcut, TrayIpc.PackPoint(pt.X, pt.Y));
                }
                return IntPtr.Zero;

            case TrayIpc.ActivateMessage:
                WakeUi(wParam == (IntPtr)1 ? TrayIpc.CmdTutorial : TrayIpc.CmdOpenOverlay, IntPtr.Zero);
                return IntPtr.Zero;

            case TrayIpc.YouTubeMessage:
                if (YouTubeLink.Unpack(wParam, lParam) is string id)
                    WakeUiWithText($"youtube:{id}");
                return IntPtr.Zero;

            case TrayIpc.MsgUiCommand:
                WakeUi((int)wParam.ToInt64(), lParam);
                return IntPtr.Zero;

            case TrayIpc.MsgUiReady:
                uiHwnd = wParam;
                Volatile.Write(ref uiAliveFlag, 1);
                uiLaunchingUntil = 0;
                FlushPendingUi();
                return IntPtr.Zero;

            case TrayIpc.MsgPauseHotkey:
                PauseHotkey(wParam != IntPtr.Zero);
                return IntPtr.Zero;

            case TrayIpc.MsgTryHotkey:
                return TryHotkey((uint)wParam.ToInt64(), (uint)lParam.ToInt64()) ? new IntPtr(1) : IntPtr.Zero;

            case TrayIpc.MsgReloadTheme:
                ReloadTheme();
                return IntPtr.Zero;

            case TrayIpc.MsgQuitAll:
                QuitAll();
                return IntPtr.Zero;

            case TrayIpc.WmCopyData:
                if (TrayIpc.TryReadCopyData(lParam, out int kind, out string data))
                    HandleCopyData(kind, data);
                return new IntPtr(1);

            case WmTrayIcon:
                HandleTrayCallback((int)(lParam.ToInt64() & 0xFFFF));
                return IntPtr.Zero;

            case WmTimer:
                HandleTimer((uint)wParam.ToInt64());
                return IntPtr.Zero;

            case WmPowerBroadcast:
                if (wParam.ToInt64() == PbtApmResumeAutomatic)
                    SetTimer(hwnd, TimerUpdateCheckId, 30_000, IntPtr.Zero);
                return new IntPtr(1);

            case WmDestroy:
                PostQuitMessage(0);
                return IntPtr.Zero;
        }

        return DefWindowProcW(h, msg, wParam, lParam);
    }

    private static void HandleTrayCallback(int evt)
    {
        switch (evt)
        {
            case WmLButtonDblClk:
                WakeUi(TrayIpc.CmdOpenOverlay, IntPtr.Zero);
                break;
            case WmRButtonUp:
            case WmContextMenu:
                ShowContextMenu();
                break;
            case NinBalloonUserClick:
                if (Environment.TickCount64 - balloonShownAt < 250)
                    break;
                string? action = balloonAction;
                string? file = balloonFile;
                balloonAction = null;
                balloonFile = null;
                if (!string.IsNullOrEmpty(action))
                    WakeUiWithText($"balloon:{action}");
                else if (!string.IsNullOrEmpty(file))
                    RevealInExplorer(file);
                break;
        }
    }

    private static void ShowContextMenu()
    {
        IntPtr menu = CreatePopupMenu();
        if (menu == IntPtr.Zero)
            return;
        try
        {
            bool hasLast = !string.IsNullOrEmpty(lastResultFile) && (File.Exists(lastResultFile) || Directory.Exists(lastResultFile));
            AppendMenuW(menu, 0, MenuOpen, "Open Winky");
            AppendMenuW(menu, 0, MenuTour, "Quick tour");
            AppendMenuW(menu, 0, MenuNews, "What's new");
            AppendMenuW(menu, hasLast ? 0u : 0x0003u, MenuLastResult, "Last result"); // MF_GRAYED | MF_DISABLED
            AppendMenuW(menu, 0, MenuCommunity, "Winky community");
            AppendMenuW(menu, 0, MenuSettings, "Settings");
            AppendMenuW(menu, updateMenuEnabled ? 0u : 0x0003u, MenuUpdate, updateMenuText);
            AppendMenuW(menu, 0, MenuQuit, "Quit");

            GetCursorPos(out POINT pt);
            SetForegroundWindow(hwnd);
            uint chosen = TrackPopupMenuEx(menu, 0x0100 | 0x0002, pt.X, pt.Y, hwnd, IntPtr.Zero); // TPM_RETURNCMD | TPM_RIGHTBUTTON
            PostMessageW(hwnd, 0, IntPtr.Zero, IntPtr.Zero); // WM_NULL per MSDN

            switch (chosen)
            {
                case MenuOpen: WakeUi(TrayIpc.CmdOpenOverlay, IntPtr.Zero); break;
                case MenuTour: WakeUi(TrayIpc.CmdTutorial, IntPtr.Zero); break;
                case MenuNews: WakeUi(TrayIpc.CmdNews, IntPtr.Zero); break;
                case MenuLastResult: WakeUi(TrayIpc.CmdLastResult, IntPtr.Zero); break;
                case MenuCommunity: WakeUi(TrayIpc.CmdSettingsCommunity, IntPtr.Zero); break;
                case MenuSettings: WakeUi(TrayIpc.CmdSettings, IntPtr.Zero); break;
                case MenuUpdate: WakeUi(TrayIpc.CmdUpdateClicked, IntPtr.Zero); break;
                case MenuQuit: QuitAll(); break;
            }
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    private static void HandleCopyData(int kind, string data)
    {
        if (kind == TrayIpc.CopyUiState)
        {
            string[] lines = data.Split('\n');
            if (lines.Length >= 2)
            {
                updateMenuEnabled = lines[0] == "1";
                updateMenuText = string.IsNullOrWhiteSpace(lines[1]) ? "Check for updates" : lines[1];
            }
            if (lines.Length >= 6)
            {
                lastResultFile = string.IsNullOrEmpty(lines[2]) ? null : lines[2];
                lastResultTemp = lines[3] == "1";
                lastResultSource = string.IsNullOrEmpty(lines[4]) ? null : lines[4];
                lastResultUpscaled = lines[5] == "1";
            }
        }
        else if (kind == TrayIpc.CopyNotify)
        {
            string[] lines = data.Split('\n', 4);
            if (lines.Length == 4)
            {
                int.TryParse(lines[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int icon);
                string? action = string.IsNullOrEmpty(lines[1]) ? null : lines[1];
                string? file = string.IsNullOrEmpty(lines[2]) ? null : lines[2];
                ShowBalloon(lines[3], file, action, icon);
            }
        }
    }

    private static void HandleTimer(uint id)
    {
        if (id == TimerHeartbeatId)
        {
            CheckUiLiveness();
            if (!IsUiRunning() && IsPhotoshopPanelOpen())
                WakeUi(TrayIpc.CmdPhotoshopWake, IntPtr.Zero);
        }
        else if (id == TimerStartupProbeId)
        {
            KillTimer(hwnd, TimerStartupProbeId);
            if (!theme.UpscaleOnCpu && !File.Exists(BackendCacheFile))
                LaunchProbeOutOfProcess();
        }
        else if (id == TimerUpdateCheckId)
        {
            KillTimer(hwnd, TimerUpdateCheckId);
            if (IsUiRunning())
            {
                TrayIpc.PostMessageW(uiHwnd, TrayIpc.MsgUiCommand, new IntPtr(TrayIpc.CmdUpdateCheck), IntPtr.Zero);
                SetTimer(hwnd, TimerUpdateCheckId, 3 * 3600 * 1000, IntPtr.Zero);
            }
            else if (Interlocked.CompareExchange(ref updateChecking, 1, 0) == 0)
            {
                ThreadPool.QueueUserWorkItem(_ => LightweightUpdateCheck());
            }
        }
    }

    private static bool IsPhotoshopPanelOpen()
    {
        try
        {
            string path = Path.Combine(PhotoshopFolder, "ready-paste.txt");
            if (!File.Exists(path))
                return false;
            var age = DateTime.UtcNow - File.GetLastWriteTimeUtc(path);
            return age >= TimeSpan.FromSeconds(-2) && age < TimeSpan.FromSeconds(4);
        }
        catch { return false; }
    }

    private static void LaunchProbeOutOfProcess()
    {
        if (Environment.ProcessPath is not string exe || !File.Exists(exe))
            return;
        try
        {
            using var child = Process.Start(new ProcessStartInfo(exe, "--probe-backend")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            });
            try { if (child is not null) child.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
        }
        catch { }
    }

    // Checks GitHub's latest release tag via native WinHTTP (no System.Net.Http / WPF loaded).
    // Only wakes the WPF UI when a newer version is actually available.
    private static void LightweightUpdateCheck()
    {
        bool reached = false;
        bool hasNewer = false;
        try
        {
            string? json = WinHttpRequest("GET", new Uri($"https://api.github.com/repos/zyromay/Winky/releases/latest"),
                "Winky-Updater/" + CurrentVersionString(), "application/vnd.github+json", 15_000, out int status);
            if (status == 200 && !string.IsNullOrEmpty(json))
            {
                reached = true;
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("tag_name", out var tagEl) && tagEl.GetString() is string tag)
                {
                    string clean = tag.TrimStart('v', 'V');
                    if (Version.TryParse(clean, out var latest) && latest > CurrentVersion())
                        hasNewer = true;
                }
            }
        }
        catch { }
        finally
        {
            Interlocked.Exchange(ref updateChecking, 0);
            updateFailures = reached ? 0 : Math.Min(updateFailures + 1, 10);
            int delayMs = updateFailures == 0
                ? 3 * 3600 * 1000
                : Math.Min(3 * 3600 * 1000, 5 * 60 * 1000 * (1 << Math.Min(updateFailures - 1, 6)));
            if (!shuttingDown && hwnd != IntPtr.Zero)
            {
                SetTimer(hwnd, TimerUpdateCheckId, (uint)delayMs, IntPtr.Zero);
                if (hasNewer)
                    TrayIpc.PostMessageW(hwnd, TrayIpc.MsgUiCommand, new IntPtr(TrayIpc.CmdUpdateCheck), IntPtr.Zero);
            }
        }
    }

    // Sends the exact same PUT /v2/presence/{code} heartbeat every 30 s while Winky is sleeping,
    // using native WinHTTP (~0.2 MB) instead of System.Net.Http. Skips automatically while --ui is running.
    private static void PresenceLoop(CancellationToken token)
    {
        if (token.WaitHandle.WaitOne(5_000))
            return;
        while (!token.IsCancellationRequested)
        {
            try
            {
                var snap = theme;
                var uri = serviceUri;
                if (uri is not null && snap.MayShare && Volatile.Read(ref uiAliveFlag) == 0)
                {
                    string code = PresenceSession.Resume(PresenceFile, DateTime.UtcNow);
                    var target = new Uri(uri, $"v2/presence/{code}");
                    string? body = WinHttpRequest("PUT", target, "Winky/" + CurrentVersionString(), null, 5000, out int status);
                    if (status is >= 200 and < 300
                        && int.TryParse(body?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int count)
                        && count > 0)
                    {
                        PresenceSession.Keep(PresenceFile, code);
                    }
                }
            }
            catch { }

            if (token.WaitHandle.WaitOne(30_000))
                break;
        }
    }

    private static bool IsUiRunning()
    {
        var proc = uiProcess;
        if (proc is not null)
        {
            try
            {
                if (!proc.HasExited)
                    return true;
            }
            catch { }
        }
        return uiHwnd != IntPtr.Zero && TrayIpc.IsWindow(uiHwnd);
    }

    private static void CheckUiLiveness()
    {
        bool alive = false;
        if (uiProcess is not null)
        {
            try { alive = !uiProcess.HasExited; } catch { alive = false; }
            if (!alive)
            {
                try { uiProcess.Dispose(); } catch { }
                uiProcess = null;
                uiHwnd = IntPtr.Zero;
                uiLaunchingUntil = 0;
            }
        }
        else if (uiHwnd != IntPtr.Zero && !TrayIpc.IsWindow(uiHwnd))
        {
            uiHwnd = IntPtr.Zero;
        }
        else if (uiHwnd != IntPtr.Zero)
        {
            alive = true;
        }
        Volatile.Write(ref uiAliveFlag, alive ? 1 : 0);
        if (!alive && hotkeyPaused)
            PauseHotkey(false);
        if (!alive && pendingUi.Count > 0 && Environment.TickCount64 >= uiLaunchingUntil)
            LaunchUiProcess(null);
    }

    private static void WakeUi(int cmd, IntPtr lParam, string? rawShortcutArg = null)
    {
        CheckUiLiveness();
        if (uiHwnd != IntPtr.Zero && TrayIpc.IsWindow(uiHwnd))
        {
            TrayIpc.PostMessageW(uiHwnd, TrayIpc.MsgUiCommand, new IntPtr(cmd), lParam);
            return;
        }
        // Ignore rapid double-taps of the shortcut while the UI process is still waking from sleep.
        if (cmd == TrayIpc.CmdShortcut)
        {
            foreach (var queued in pendingUi)
                if (queued.Cmd == TrayIpc.CmdShortcut)
                    return;
        }
        pendingUi.Enqueue((cmd, lParam, null));
        if (uiProcess is null || Environment.TickCount64 >= uiLaunchingUntil)
            LaunchUiProcess(rawShortcutArg);
    }

    private static void WakeUiWithText(string text, string? rawShortcutArg = null)
    {
        CheckUiLiveness();
        if (uiHwnd != IntPtr.Zero && TrayIpc.IsWindow(uiHwnd))
        {
            TrayIpc.SendCopyData(uiHwnd, TrayIpc.CopyUiCommandText, text);
            return;
        }
        pendingUi.Enqueue((0, IntPtr.Zero, text));
        if (uiProcess is null || Environment.TickCount64 >= uiLaunchingUntil)
            LaunchUiProcess(rawShortcutArg);
    }

    private static void LaunchUiProcess(string? rawShortcutArg)
    {
        if (shuttingDown || Environment.ProcessPath is not string exe || !File.Exists(exe))
            return;
        try
        {
            var args = new List<string> { "--ui", $"--tray-hwnd={hwnd.ToInt64()}" };
            if (!string.IsNullOrEmpty(rawShortcutArg))
                args.Add(rawShortcutArg);
            if (!string.IsNullOrEmpty(lastResultFile))
            {
                args.Add("--last-result=" + lastResultFile);
                if (lastResultTemp) args.Add("--last-temp");
                if (!string.IsNullOrEmpty(lastResultSource)) args.Add("--last-source=" + lastResultSource);
                if (lastResultUpscaled) args.Add("--last-upscaled");
            }
            var psi = new ProcessStartInfo(exe) { UseShellExecute = false };
            foreach (string a in args) psi.ArgumentList.Add(a);
            uiProcess = Process.Start(psi);
            Volatile.Write(ref uiAliveFlag, uiProcess is not null ? 1 : 0);
            uiLaunchingUntil = Environment.TickCount64 + 8000;
        }
        catch
        {
            pendingUi.Clear();
        }
    }

    private static void FlushPendingUi()
    {
        if (uiHwnd == IntPtr.Zero || !TrayIpc.IsWindow(uiHwnd))
            return;
        while (pendingUi.Count > 0)
        {
            var (cmd, lp, text) = pendingUi.Dequeue();
            if (text is not null)
                TrayIpc.SendCopyData(uiHwnd, TrayIpc.CopyUiCommandText, text);
            else
                TrayIpc.PostMessageW(uiHwnd, TrayIpc.MsgUiCommand, new IntPtr(cmd), lp);
        }
    }

    private static void ShutdownUiProcess(int waitMs)
    {
        if (uiHwnd != IntPtr.Zero && TrayIpc.IsWindow(uiHwnd))
            TrayIpc.PostMessageW(uiHwnd, TrayIpc.MsgUiCommand, new IntPtr(TrayIpc.CmdShutdown), IntPtr.Zero);
        var proc = uiProcess;
        if (proc is not null)
        {
            try
            {
                if (!proc.HasExited && !proc.WaitForExit(waitMs))
                    proc.Kill();
            }
            catch { }
            try { proc.Dispose(); } catch { }
            uiProcess = null;
        }
        uiHwnd = IntPtr.Zero;
        Volatile.Write(ref uiAliveFlag, 0);
    }

    private static void QuitAll()
    {
        shuttingDown = true;
        ShutdownUiProcess(waitMs: 1500);
        DestroyWindow(hwnd);
    }

    private static void RegisterCurrentHotkey(bool showBalloonOnFailure)
    {
        if (hotkeyPaused)
            return;
        if (registeredId != 0)
        {
            UnregisterHotKey(hwnd, registeredId);
            registeredId = 0;
        }
        if (RegisterHotKey(hwnd, 1, theme.ShortcutMod | 0x4000, theme.ShortcutVk))
        {
            registeredId = 1;
            registeredMod = theme.ShortcutMod;
            registeredVk = theme.ShortcutVk;
        }
        else if (showBalloonOnFailure)
        {
            ShowBalloon("This shortcut is already in use. Open Winky from the system tray.", null, null, 1);
        }
    }

    private static void PauseHotkey(bool paused)
    {
        hotkeyPaused = paused;
        if (paused)
        {
            if (registeredId != 0)
            {
                UnregisterHotKey(hwnd, registeredId);
                registeredId = 0;
            }
        }
        else
        {
            RegisterCurrentHotkey(showBalloonOnFailure: false);
        }
    }

    private static bool TryHotkey(uint mod, uint vk)
    {
        if (registeredId != 0 && !hotkeyPaused && registeredMod == mod && registeredVk == vk)
            return true;
        int probeId = registeredId == 1 ? 2 : 1;
        if (!RegisterHotKey(hwnd, probeId, mod | 0x4000, vk))
            return false;
        UnregisterHotKey(hwnd, probeId);
        return true;
    }

    private static void ReloadTheme()
    {
        var previous = theme;
        theme = LoadThemeSnapshot();
        if (!hotkeyPaused && (registeredId == 0 || previous.ShortcutMod != theme.ShortcutMod || previous.ShortcutVk != theme.ShortcutVk))
            RegisterCurrentHotkey(showBalloonOnFailure: false);
        if (previous.AccentRgb != theme.AccentRgb || previous.BackgroundRgb != theme.BackgroundRgb)
        {
            IntPtr old = trayIconHandle;
            trayIconHandle = CreateGlossTrayIcon(theme.AccentRgb, theme.BackgroundRgb, Math.Max(16, GetSystemMetrics(49)));
            UpdateTrayIcon();
            if (old != IntPtr.Zero) DestroyIcon(old);
        }
        if (!theme.UpscaleOnCpu && !File.Exists(BackendCacheFile))
            SetTimer(hwnd, TimerStartupProbeId, 90_000, IntPtr.Zero);
    }

    private static void AddTrayIcon()
    {
        var nid = CreateNid(0x0001 | 0x0002 | 0x0004); // NIF_MESSAGE | NIF_ICON | NIF_TIP
        trayAdded = Shell_NotifyIconW(0, ref nid); // NIM_ADD
    }

    private static void UpdateTrayIcon()
    {
        if (!trayAdded) { AddTrayIcon(); return; }
        var nid = CreateNid(0x0002); // NIF_ICON
        Shell_NotifyIconW(1, ref nid); // NIM_MODIFY
    }

    private static void RemoveTrayIcon()
    {
        if (!trayAdded) return;
        var nid = new NOTIFYICONDATAW { cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(), hWnd = hwnd, uID = 1 };
        Shell_NotifyIconW(2, ref nid); // NIM_DELETE
        trayAdded = false;
    }

    private static void ShowBalloon(string message, string? file, string? action, int icon)
    {
        if (!trayAdded) return;
        balloonFile = file;
        balloonAction = action;
        balloonShownAt = Environment.TickCount64;
        var nid = CreateNid(0x0010); // NIF_INFO
        nid.szInfoTitle = "Winky";
        nid.szInfo = message.Length > 250 ? message[..250] : message;
        nid.dwInfoFlags = icon switch { 2 => 2u, 3 => 3u, _ => 1u }; // NIIF_INFO=1, NIIF_WARNING=2, NIIF_ERROR=3
        Shell_NotifyIconW(1, ref nid);
    }

    private static NOTIFYICONDATAW CreateNid(uint flags) => new()
    {
        cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
        hWnd = hwnd,
        uID = 1,
        uFlags = flags,
        uCallbackMessage = WmTrayIcon,
        hIcon = trayIconHandle,
        szTip = "Winky",
        szInfo = "",
        szInfoTitle = ""
    };

    private static void RevealInExplorer(string path)
    {
        try
        {
            if (File.Exists(path))
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true })?.Dispose();
            else if (Directory.Exists(path))
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true })?.Dispose();
        }
        catch { }
    }

    private static void CleanOldSetupDownloads()
    {
        try
        {
            string dir = Path.Combine(AppPaths.Temp, "Updates");
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch { }
    }

    private static Version CurrentVersion() =>
        Assembly.GetExecutingAssembly().GetName().Version is { } v ? new Version(v.Major, v.Minor, v.Build) : new Version(1, 0, 0);

    private static string CurrentVersionString() => CurrentVersion().ToString();

    private static Uri? ReadServiceUrl()
    {
        foreach (var attr in typeof(TrayHost).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>())
        {
            if (attr.Key == "WinkyServiceUrl" && Uri.TryCreate(attr.Value, UriKind.Absolute, out var uri)
                && (uri.Scheme == "https" || (uri.Scheme == "http" && uri.IsLoopback))
                && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0)
                return new Uri(uri.AbsoluteUri.TrimEnd('/') + "/");
        }
        return null;
    }

    private static ThemeSnapshot LoadThemeSnapshot()
    {
        try
        {
            if (!File.Exists(ThemeFile))
                return ThemeSnapshot.Default;
            using var doc = JsonDocument.Parse(File.ReadAllText(ThemeFile));
            var root = doc.RootElement;
            uint bg = TryHex(root, "Background", out uint b) ? b : ThemeSnapshot.Default.BackgroundRgb;
            uint ac = TryHex(root, "Accent", out uint a) ? a : ThemeSnapshot.Default.AccentRgb;
            uint mod = 6, vk = 0x20;
            if (root.TryGetProperty("Shortcut", out var sc) && sc.ValueKind == JsonValueKind.Object
                && sc.TryGetProperty("Modifiers", out var mEl) && sc.TryGetProperty("VirtualKey", out var vEl)
                && mEl.TryGetUInt32(out uint m) && vEl.TryGetUInt32(out uint k)
                && (m & 7) != 0 && (m & ~7u) == 0 && k <= 255)
            {
                mod = m;
                vk = k;
            }
            bool termsAccepted = root.TryGetProperty("TermsAcceptedAt", out var ta) && ta.ValueKind == JsonValueKind.String;
            bool choiceRecorded = root.TryGetProperty("UsageNotice", out var un) && un.TryGetInt32(out int notice) && notice == 2
                && root.TryGetProperty("UsageChosenAt", out var uc) && uc.ValueKind == JsonValueKind.String;
            bool shareUsage = root.TryGetProperty("ShareUsage", out var su) && su.ValueKind == JsonValueKind.True;
            bool upscaleCpu = root.TryGetProperty("UpscaleOnCpu", out var cpu) && cpu.ValueKind == JsonValueKind.True;
            return new ThemeSnapshot(bg, ac, mod, vk, termsAccepted, termsAccepted && choiceRecorded && shareUsage, upscaleCpu);
        }
        catch { return ThemeSnapshot.Default; }
    }

    private static bool TryHex(JsonElement root, string name, out uint rgb)
    {
        rgb = 0;
        if (!root.TryGetProperty(name, out var el) || el.GetString() is not { Length: 7 } s || s[0] != '#')
            return false;
        return uint.TryParse(s.AsSpan(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out rgb);
    }

    // ---- Pure software Gloss tray icon rasterizer (matches GlossIcon.cs colors & shapes with zero WPF/GDI+) ----

    private static IntPtr CreateGlossTrayIcon(uint accentRgb, uint bgRgb, int size)
    {
        size = Math.Clamp(size, 16, 64);
        var (h, s, l) = RgbToHsl(accentRgb);
        double sat = s < 0.02 ? 0 : Math.Max(s, .35);
        var light = HslToRgb(h + 1, Math.Min(1, sat), Math.Max(.92, Math.Min(.95, l + .2)));
        var middle = HslToRgb(h, sat, Math.Clamp(l + .04, .45, .80));
        var deep = HslToRgb(h - 18, Math.Min(1, sat * .9), Math.Clamp(l - .14, .30, .60));
        var (bh, bs, bl) = RgbToHsl(bgRgb);
        if (bl > .35) (bh, bs, bl) = (h, Math.Min(.6, sat), .10);
        var ink = HslToRgb(bh, bs, Math.Min(.25, bl + .04));

        // 4x4 supersampled BGRA rasterizer on 256x256 virtual space.
        byte[] bgra = new byte[size * size * 4];
        const int ss = 4;
        for (int py = 0; py < size; py++)
        {
            for (int px = 0; px < size; px++)
            {
                double sumR = 0, sumG = 0, sumB = 0, sumA = 0;
                for (int sy = 0; sy < ss; sy++)
                {
                    double vy = (py + (sy + 0.5) / ss) * (256.0 / size);
                    for (int sx = 0; sx < ss; sx++)
                    {
                        double vx = (px + (sx + 0.5) / ss) * (256.0 / size);
                        // Rounded squircle plate: 8..248 with corner radius 64.
                        double dx = Math.Max(0, Math.Abs(vx - 128) - 56);
                        double dy = Math.Max(0, Math.Abs(vy - 128) - 56);
                        double dist = Math.Sqrt(dx * dx + dy * dy);
                        if (dist > 64) continue;

                        // Linear gradient from (34,6) to (165,248)
                        double t = Math.Clamp(((vx - 34) * 131 + (vy - 6) * 242) / (131.0 * 131 + 242.0 * 242), 0, 1);
                        double r, g, b;
                        if (t < 0.43)
                        {
                            double u = t / 0.43;
                            r = light.R + (middle.R - light.R) * u;
                            g = light.G + (middle.G - light.G) * u;
                            b = light.B + (middle.B - light.B) * u;
                        }
                        else
                        {
                            double u = (t - 0.43) / 0.57;
                            r = middle.R + (deep.R - middle.R) * u;
                            g = middle.G + (deep.G - middle.G) * u;
                            b = middle.B + (deep.B - middle.B) * u;
                        }

                        // Top-left gloss bounce
                        double bd = Math.Sqrt((vx - 26) * (vx - 26) + (vy - 12) * (vy - 12)) / 242.0;
                        double ba = Math.Max(0, 1 - bd / 0.78) * 0.75;
                        r += (255 - r) * ba; g += (248 - g) * ba; b += (254 - b) * ba;

                        // Eyes (transformed by 0.52, offset 28, 88)
                        double ex = (vx - 28) / 0.52, ey = (vy - 88) / 0.52;
                        bool inLeftEye = (ex - 75) * (ex - 75) + (ey - 75) * (ey - 75) <= 75 * 75;
                        // Winking right eye arc around x in [224..383], centered near y = 68 + arch
                        bool inRightEye = false;
                        if (ex >= 224 && ex <= 384)
                        {
                            double nx = (ex - 304) / 80.0;
                            double archY = 58 + 20 * nx * nx;
                            inRightEye = Math.Abs(ey - archY) <= 19;
                        }
                        if (inLeftEye || inRightEye)
                        {
                            r = ink.R; g = ink.G; b = ink.B;
                        }

                        sumR += r; sumG += g; sumB += b; sumA += 1;
                    }
                }
                if (sumA > 0)
                {
                    int idx = (py * size + px) * 4;
                    double a = sumA / (ss * ss);
                    bgra[idx] = (byte)Math.Clamp(Math.Round(sumB / sumA), 0, 255);
                    bgra[idx + 1] = (byte)Math.Clamp(Math.Round(sumG / sumA), 0, 255);
                    bgra[idx + 2] = (byte)Math.Clamp(Math.Round(sumR / sumA), 0, 255);
                    bgra[idx + 3] = (byte)Math.Clamp(Math.Round(a * 255), 0, 255);
                }
            }
        }

        var bmi = new BITMAPV5HEADER
        {
            bV5Size = (uint)Marshal.SizeOf<BITMAPV5HEADER>(),
            bV5Width = size,
            bV5Height = -size, // top-down
            bV5Planes = 1,
            bV5BitCount = 32,
            bV5Compression = 3, // BI_BITFIELDS
            bV5RedMask = 0x00FF0000,
            bV5GreenMask = 0x0000FF00,
            bV5BlueMask = 0x000000FF,
            bV5AlphaMask = 0xFF000000
        };
        IntPtr colorBmp = CreateDIBSection(IntPtr.Zero, ref bmi, 0, out IntPtr bits, IntPtr.Zero, 0);
        if (colorBmp == IntPtr.Zero || bits == IntPtr.Zero)
            return LoadIconW(IntPtr.Zero, new IntPtr(32512));
        Marshal.Copy(bgra, 0, bits, bgra.Length);
        IntPtr maskBmp = CreateBitmap(size, size, 1, 1, IntPtr.Zero);
        var ii = new ICONINFO { fIcon = true, hbmColor = colorBmp, hbmMask = maskBmp };
        IntPtr icon = CreateIconIndirect(ref ii);
        DeleteObject(colorBmp);
        if (maskBmp != IntPtr.Zero) DeleteObject(maskBmp);
        return icon != IntPtr.Zero ? icon : LoadIconW(IntPtr.Zero, new IntPtr(32512));
    }

    private static (double H, double S, double L) RgbToHsl(uint rgb)
    {
        double r = ((rgb >> 16) & 255) / 255.0, g = ((rgb >> 8) & 255) / 255.0, b = (rgb & 255) / 255.0;
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), d = max - min;
        double l = (max + min) / 2, h = 0, s = 0;
        if (d > 0)
        {
            s = l > .5 ? d / (2 - max - min) : d / (max + min);
            h = max == r ? (g - b) / d + (g < b ? 6 : 0) : max == g ? (b - r) / d + 2 : (r - g) / d + 4;
            h *= 60;
        }
        return (h, s, l);
    }

    private static (double R, double G, double B) HslToRgb(double h, double s, double l)
    {
        h = ((h % 360) + 360) % 360 / 360;
        static double Ch(double p, double q, double t)
        {
            if (t < 0) t += 1; if (t > 1) t -= 1;
            return t < 1 / 6.0 ? p + (q - p) * 6 * t : t < .5 ? q : t < 2 / 3.0 ? p + (q - p) * (2 / 3.0 - t) * 6 : p;
        }
        if (s == 0) return (l * 255, l * 255, l * 255);
        double q = l < .5 ? l * (1 + s) : l + s - l * s, p = 2 * l - q;
        return (Ch(p, q, h + 1 / 3.0) * 255, Ch(p, q, h) * 255, Ch(p, q, h - 1 / 3.0) * 255);
    }

    // ---- Native WinHTTP helper (no System.Net.Http / System.Security.Cryptography loaded) ----

    private static string? WinHttpRequest(string verb, Uri uri, string userAgent, string? accept, int timeoutMs, out int statusCode)
    {
        statusCode = 0;
        IntPtr session = IntPtr.Zero, connect = IntPtr.Zero, request = IntPtr.Zero;
        try
        {
            session = WinHttpOpen(userAgent, 4 /* WINHTTP_ACCESS_TYPE_AUTOMATIC_PROXY */, null, null, 0);
            if (session == IntPtr.Zero)
                session = WinHttpOpen(userAgent, 0, null, null, 0);
            if (session == IntPtr.Zero) return null;
            WinHttpSetTimeouts(session, timeoutMs, timeoutMs, timeoutMs, timeoutMs);
            connect = WinHttpConnect(session, uri.Host, (ushort)uri.Port, 0);
            if (connect == IntPtr.Zero) return null;
            uint flags = uri.Scheme == "https" ? 0x00800000u : 0u; // WINHTTP_FLAG_SECURE
            request = WinHttpOpenRequest(connect, verb, uri.PathAndQuery, null, null, null, flags);
            if (request == IntPtr.Zero) return null;
            // Disable redirects to match LivePresence's AllowAutoRedirect = false on non-GET.
            if (verb != "GET")
            {
                uint noRedirect = 2; // WINHTTP_OPTION_REDIRECT_POLICY_NEVER
                WinHttpSetOption(request, 88, ref noRedirect, sizeof(uint));
            }
            string headers = accept is not null ? $"Accept: {accept}\r\n" : "";
            if (!WinHttpSendRequest(request, headers, headers.Length, IntPtr.Zero, 0, 0, IntPtr.Zero))
                return null;
            if (!WinHttpReceiveResponse(request, IntPtr.Zero))
                return null;
            uint code = 0, codeLen = sizeof(uint);
            if (WinHttpQueryHeaders(request, 0x20000000u | 19u /* NUMBER | STATUS_CODE */, null, ref code, ref codeLen, IntPtr.Zero))
                statusCode = (int)code;
            using var ms = new MemoryStream();
            byte[] buf = new byte[4096];
            int total = 0;
            while (total < 65536 && WinHttpQueryDataAvailable(request, out uint avail) && avail > 0)
            {
                int want = (int)Math.Min(avail, (uint)Math.Min(buf.Length, 65536 - total));
                if (!WinHttpReadData(request, buf, (uint)want, out uint read) || read == 0)
                    break;
                ms.Write(buf, 0, (int)read);
                total += (int)read;
            }
            return Encoding.UTF8.GetString(ms.ToArray());
        }
        finally
        {
            if (request != IntPtr.Zero) WinHttpCloseHandle(request);
            if (connect != IntPtr.Zero) WinHttpCloseHandle(connect);
            if (session != IntPtr.Zero) WinHttpCloseHandle(session);
        }
    }

    // ---- Win32 P/Invoke ----

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize, style;
        public WndProcDelegate lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public IntPtr hInstance, hIcon, hCursor, hbrBackground;
        public string? lpszMenuName, lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public POINT pt; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID, uFlags, uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public uint dwState, dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPV5HEADER
    {
        public uint bV5Size;
        public int bV5Width, bV5Height;
        public ushort bV5Planes, bV5BitCount;
        public uint bV5Compression, bV5SizeImage;
        public int bV5XPelsPerMeter, bV5YPelsPerMeter;
        public uint bV5ClrUsed, bV5ClrImportant;
        public uint bV5RedMask, bV5GreenMask, bV5BlueMask, bV5AlphaMask, bV5CSType;
        public int bV5Endpoints0, bV5Endpoints1, bV5Endpoints2, bV5Endpoints3, bV5Endpoints4, bV5Endpoints5, bV5Endpoints6, bV5Endpoints7, bV5Endpoints8;
        public uint bV5GammaRed, bV5GammaGreen, bV5GammaBlue, bV5Intent, bV5ProfileData, bV5ProfileSize, bV5Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO { public bool fIcon; public int xHotspot, yHotspot; public IntPtr hbmMask, hbmColor; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandleW(string? name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassExW(ref WNDCLASSEXW wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateWindowExW(uint ex, string cls, string title, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern IntPtr DefWindowProcW(IntPtr h, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] private static extern int GetMessageW(out MSG msg, IntPtr h, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref MSG msg);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessageW(ref MSG msg);
    [DllImport("user32.dll")] private static extern void PostQuitMessage(int code);
    [DllImport("user32.dll")] private static extern bool PostMessageW(IntPtr h, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr h, int id, uint mod, uint vk);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr h, int id);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessageW(string name);
    [DllImport("user32.dll")] private static extern UIntPtr SetTimer(IntPtr h, uint id, uint ms, IntPtr proc);
    [DllImport("user32.dll")] private static extern bool KillTimer(IntPtr h, uint id);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT pt);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern IntPtr SetProcessDpiAwarenessContext(IntPtr ctx);
    [DllImport("user32.dll")] private static extern IntPtr CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool AppendMenuW(IntPtr menu, uint flags, uint id, string text);
    [DllImport("user32.dll")] private static extern uint TrackPopupMenuEx(IntPtr menu, uint flags, int x, int y, IntPtr hwnd, IntPtr tpm);
    [DllImport("user32.dll")] private static extern bool DestroyMenu(IntPtr menu);
    [DllImport("user32.dll")] private static extern IntPtr LoadIconW(IntPtr inst, IntPtr id);
    [DllImport("user32.dll")] private static extern IntPtr CreateIconIndirect(ref ICONINFO info);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPV5HEADER bmi, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateBitmap(int w, int h, uint planes, uint bpp, IntPtr bits);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern bool Shell_NotifyIconW(uint msg, ref NOTIFYICONDATAW data);

    [DllImport("winhttp.dll", CharSet = CharSet.Unicode)] private static extern IntPtr WinHttpOpen(string agent, uint accessType, string? proxy, string? bypass, uint flags);
    [DllImport("winhttp.dll", CharSet = CharSet.Unicode)] private static extern IntPtr WinHttpConnect(IntPtr session, string server, ushort port, uint reserved);
    [DllImport("winhttp.dll", CharSet = CharSet.Unicode)] private static extern IntPtr WinHttpOpenRequest(IntPtr connect, string verb, string path, string? ver, string? refUrl, IntPtr[]? acceptTypes, uint flags);
    [DllImport("winhttp.dll", CharSet = CharSet.Unicode)] private static extern bool WinHttpSendRequest(IntPtr request, string headers, int headersLen, IntPtr optional, uint optLen, uint totalLen, IntPtr ctx);
    [DllImport("winhttp.dll")] private static extern bool WinHttpReceiveResponse(IntPtr request, IntPtr reserved);
    [DllImport("winhttp.dll", CharSet = CharSet.Unicode)] private static extern bool WinHttpQueryHeaders(IntPtr request, uint infoLevel, string? name, ref uint buffer, ref uint len, IntPtr index);
    [DllImport("winhttp.dll")] private static extern bool WinHttpQueryDataAvailable(IntPtr request, out uint avail);
    [DllImport("winhttp.dll")] private static extern bool WinHttpReadData(IntPtr request, byte[] buffer, uint toRead, out uint read);
    [DllImport("winhttp.dll")] private static extern bool WinHttpCloseHandle(IntPtr handle);
    [DllImport("winhttp.dll")] private static extern bool WinHttpSetTimeouts(IntPtr handle, int resolve, int connect, int send, int receive);
    [DllImport("winhttp.dll")] private static extern bool WinHttpSetOption(IntPtr handle, uint option, ref uint value, uint len);
}
