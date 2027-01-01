using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace Winky;

internal sealed class PhotoshopShortcut : IDisposable
{
    private const int LowLevelKeyboard = 13;
    private const int KeyDown = 0x0100, KeyUp = 0x0101, SystemKeyUp = 0x0105;
    private const int KeyC = 0x43, KeyV = 0x56, Control = 0x11, Shift = 0x10, Alt = 0x12, LeftWin = 0x5B, RightWin = 0x5C;
    private readonly Dispatcher owner;
    private readonly Action<string> notify;
    private readonly HookProc callback;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(25) };
    // Folder the Winky plugin (2.0+) polls; it finds it next to its own data in roaming AppData.
    private readonly string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        AppPaths.Name, "PhotoshopShortcut");
    private IntPtr hook;
    private string? pending;
    private string? acknowledgement;
    private long expires;
    private long refreshAt;
    private long feedbackDeadline;
    private long swallowUntil;
    private bool ready;
    private bool pressed;
    private bool swallowRelease;
    internal bool IsActive => pending is not null || acknowledgement is not null || swallowRelease;

    internal PhotoshopShortcut(Dispatcher owner, Action<string> notify)
    {
        this.owner = owner;
        this.notify = notify;
        callback = OnKey;
        timer.Tick += (_, _) => Poll();
        try { Directory.CreateDirectory(folder); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    internal bool Arm(string payload)
    {
        Refresh();
        if (!ready)
            return false;

        pending = payload;
        expires = Environment.TickCount64 + 45_000;
        pressed = IsDown(KeyV);
        if (hook == IntPtr.Zero)
            hook = SetWindowsHookEx(LowLevelKeyboard, callback, GetModuleHandle(null), 0);

        timer.Interval = TimeSpan.FromMilliseconds(25);
        timer.Start();
        return true;
    }

    private void Poll()
    {
        long now = Environment.TickCount64;
        if (now >= refreshAt)
        {
            refreshAt = now + 300;
            if (pending is not null)
                Refresh();
            CheckAcknowledgement(now);
        }

        if (now >= expires)
        {
            pending = null;
            swallowRelease = false;
        }
        if (swallowRelease && now >= swallowUntil)
            swallowRelease = false;

        if (pending is not null)
        {
            // Some environments don't deliver hooks: also watch the physical key's edge.
            bool down = IsDown(KeyV);
            if (down && !pressed && PasteModifiers())
                TryDispatch();
            pressed = down;
        }
        if (pending is null && !swallowRelease)
        {
            UnhookKeyboard();
            if (acknowledgement is not null)
                timer.Interval = TimeSpan.FromMilliseconds(300);
            else
                Dispose();
        }
    }

    private void UnhookKeyboard()
    {
        if (hook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(hook);
            hook = IntPtr.Zero;
        }
    }

    private void Refresh()
    {
        try
        {
            var age = DateTime.UtcNow - File.GetLastWriteTimeUtc(Path.Combine(folder, "ready-paste.txt"));
            ready = age >= TimeSpan.FromSeconds(-2) && age < TimeSpan.FromSeconds(4);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { ready = false; }
    }

    private bool TryDispatch()
    {
        if (pending is not string payload || !ready || Environment.TickCount64 >= expires)
            return false;
        if (!IsPhotoshopForeground())
        {
            pending = null;
            return false;
        }

        pending = null;
        owner.BeginInvoke(() => SendRequest(payload));
        return true;
    }

    // Check only the active foreground window's process instead of enumerating every process on the system.
    private static bool IsPhotoshopForeground()
    {
        GetWindowThreadProcessId(GetForegroundWindow(), out uint processId);
        if (processId == 0)
            return false;
        try
        {
            using var process = Process.GetProcessById((int)processId);
            return string.Equals(process.ProcessName, "Photoshop", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private IntPtr OnKey(int code, IntPtr message, IntPtr data)
    {
        if (code >= 0 && (Marshal.ReadInt32(data, 8) & 0x10) == 0)
        {
            int key = Marshal.ReadInt32(data);
            int kind = message.ToInt32();
            if (key == KeyC && kind == KeyDown && pending is not null && PasteModifiers() && !IsPhotoshopForeground())
                pending = null;
            if (key != KeyV)
                return CallNextHookEx(IntPtr.Zero, code, message, data);
            if (swallowRelease && Environment.TickCount64 < swallowUntil && kind is KeyDown or KeyUp or SystemKeyUp)
            {
                if (kind is KeyUp or SystemKeyUp)
                    swallowRelease = false;
                return new IntPtr(1);
            }
            swallowRelease = false;
            if (kind == KeyDown && PasteModifiers() && TryDispatch())
            {
                swallowRelease = true;
                swallowUntil = Environment.TickCount64 + 1000;
                return new IntPtr(1);
            }
        }
        return CallNextHookEx(IntPtr.Zero, code, message, data);
    }

    private void SendRequest(string payload)
    {
        CleanOldAcknowledgements();
        string staged = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".tmp");
        string id = Guid.NewGuid().ToString("N");
        try
        {
            string expiry = DateTimeOffset.UtcNow.AddSeconds(10).ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
            File.WriteAllText(staged, expiry + "\n" + id + "\n" + payload);
            File.Move(staged, Path.Combine(folder, "request-paste.txt"), overwrite: true);
            acknowledgement = Path.Combine(folder, $"ack-{id}.txt");
            feedbackDeadline = Environment.TickCount64 + 35_000;
            timer.Start();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            notify("Photoshop did not receive the shortcut. Use the paste button in the Winky panel.");
        }
        finally
        {
            Upscaler.Delete(staged);
        }
    }

    private void CleanOldAcknowledgements()
    {
        try
        {
            var cutoff = DateTime.UtcNow.AddMinutes(-5);
            foreach (string file in Directory.EnumerateFiles(folder, "ack-*.txt"))
                if (File.GetLastWriteTimeUtc(file) < cutoff)
                    Upscaler.Delete(file);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private void CheckAcknowledgement(long now)
    {
        if (acknowledgement is not string file)
            return;
        try
        {
            if (File.Exists(file))
            {
                string status = File.ReadAllText(file).Trim();
                if (status.Length != 0)
                {
                    acknowledgement = null;
                    Upscaler.Delete(file);
                    if (status != "ok")
                        notify("Photoshop received the command. Check the Winky panel for the result.");
                    return;
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        if (now < feedbackDeadline)
            return;
        acknowledgement = null;
        notify("Photoshop did not confirm the paste. Check the Winky panel.");
    }

    public void Dispose()
    {
        pending = null;
        ready = false;
        swallowRelease = false;
        timer.Stop();
        UnhookKeyboard();
    }

    private static bool PasteModifiers() =>
        IsDown(Control) && !IsDown(Shift) && !IsDown(Alt) && !IsDown(LeftWin) && !IsDown(RightWin);

    private static bool IsDown(int key) => GetAsyncKeyState(key) < 0;
    private delegate IntPtr HookProc(int code, IntPtr message, IntPtr data);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int id, HookProc callback, IntPtr module, uint threadId);
    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);
    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? module);
}
