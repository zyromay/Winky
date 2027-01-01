using System;
using System.Runtime.InteropServices;
using System.Text;

namespace Winky;

// Shared Win32 message IDs and WM_COPYDATA helpers between the lightweight Win32 TrayHost
// and the on-demand WPF UI process (--ui). Must never reference WPF or WinForms types.
internal static class TrayIpc
{
    internal const string MessageWindowTitle = "Winky";
    internal const string UiWindowTitle = "Winky.UI";
    internal const string InstanceMutexName = @"Local\Winky.Instance";

    // External / existing protocol messages (kept identical for second-instance and YouTube extension).
    internal const int ActivateMessage = 0x8000 + 0x57;
    internal const int YouTubeMessage = 0x8000 + 0x58;

    // TrayHost <-> UI worker control messages.
    internal const int MsgUiReady = 0x8000 + 0x60;      // UI -> Tray: wParam = uiHwnd, lParam = uiPid
    internal const int MsgPauseHotkey = 0x8000 + 0x61;  // UI -> Tray: wParam = 1 pause / 0 resume
    internal const int MsgTryHotkey = 0x8000 + 0x62;    // UI -> Tray (SendMessage): wParam = mod, lParam = vk -> 1 ok / 0 busy
    internal const int MsgReloadTheme = 0x8000 + 0x63;  // UI -> Tray: reload theme.json (hotkey, tray icon, presence)
    internal const int MsgQuitAll = 0x8000 + 0x64;      // UI -> Tray: quit entire app (e.g., PrivacyGate declined)
    internal const int MsgUiCommand = 0x8000 + 0x65;    // Tray -> UI: wParam = UiCmd, lParam = optional payload (e.g. cursor)

    internal const int WmCopyData = 0x004A;
    internal const int CopyUiCommandText = 1;           // Tray -> UI: UTF-8 string command (e.g. "youtube:<id>")
    internal const int CopyUiState = 2;                 // UI -> Tray: "updateEnabled\nupdateText\nlastResultFile\nlastResultTemp\nlastResultSource\nlastResultUpscaled"
    internal const int CopyNotify = 3;                  // UI -> Tray: "icon\nactionKind\nfile\nmessage"
    internal const int CopyBalloonAction = 4;           // Tray -> UI: "download" | "install"

    internal const int CmdOpenOverlay = 1;
    internal const int CmdShortcut = 2;                 // lParam = PackPoint(x, y)
    internal const int CmdTutorial = 3;
    internal const int CmdNews = 4;
    internal const int CmdNewsTour = 5;
    internal const int CmdLastResult = 6;
    internal const int CmdSettings = 7;
    internal const int CmdSettingsCommunity = 8;
    internal const int CmdUpdateClicked = 9;
    internal const int CmdPhotoshopWake = 10;
    internal const int CmdShutdown = 11;
    internal const int CmdUpdateCheck = 12;
    internal const int CmdNewsWhenFree = 13;

    internal static IntPtr PackPoint(int x, int y) =>
        new((nint)(((uint)(ushort)(short)y << 16) | (uint)(ushort)(short)x));

    internal static (int X, int Y) UnpackPoint(IntPtr value)
    {
        long v = value.ToInt64();
        return ((short)(v & 0xFFFF), (short)((v >> 16) & 0xFFFF));
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct CopyDataStruct
    {
        public IntPtr dwData;
        public int cbData;
        public IntPtr lpData;
    }

    internal static bool SendCopyData(IntPtr target, int kind, string text)
    {
        if (target == IntPtr.Zero)
            return false;
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        IntPtr buffer = bytes.Length > 0 ? Marshal.AllocHGlobal(bytes.Length) : IntPtr.Zero;
        try
        {
            if (bytes.Length > 0)
                Marshal.Copy(bytes, 0, buffer, bytes.Length);
            var cds = new CopyDataStruct
            {
                dwData = new IntPtr(kind),
                cbData = bytes.Length,
                lpData = buffer
            };
            SendMessageTimeoutW(target, WmCopyData, IntPtr.Zero, ref cds, 0x0002, 3000, out _);
            return true;
        }
        finally
        {
            if (buffer != IntPtr.Zero)
                Marshal.FreeHGlobal(buffer);
        }
    }

    internal static bool TryReadCopyData(IntPtr lParam, out int kind, out string text)
    {
        kind = 0;
        text = "";
        if (lParam == IntPtr.Zero)
            return false;
        var cds = Marshal.PtrToStructure<CopyDataStruct>(lParam);
        kind = (int)cds.dwData.ToInt64();
        if (cds.cbData <= 0 || cds.lpData == IntPtr.Zero)
            return true;
        if (cds.cbData > 65536)
            return false;
        byte[] bytes = new byte[cds.cbData];
        Marshal.Copy(cds.lpData, bytes, 0, cds.cbData);
        text = Encoding.UTF8.GetString(bytes);
        return true;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    internal static extern IntPtr FindWindowExW(IntPtr parent, IntPtr after, string? className, string? title);

    [DllImport("user32.dll")]
    internal static extern bool PostMessageW(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    internal static extern IntPtr SendMessageTimeoutW(IntPtr window, int message, IntPtr wParam, ref CopyDataStruct lParam,
        uint flags, uint timeoutMs, out IntPtr result);

    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW")]
    internal static extern IntPtr SendMessageTimeoutSimple(IntPtr window, int message, IntPtr wParam, IntPtr lParam,
        uint flags, uint timeoutMs, out IntPtr result);

    [DllImport("user32.dll")]
    internal static extern bool IsWindow(IntPtr window);
}
