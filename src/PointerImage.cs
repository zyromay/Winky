using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Automation;
using System.Windows.Media.Imaging;
using Forms = System.Windows.Forms;

namespace Winky;

internal static class PointerImage
{
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out int id);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(System.Drawing.Point point);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);

    private static Task<System.Drawing.Rectangle?>? pending;

    internal static async Task<BitmapSource?> CaptureAsync()
    {
        if (pending is { IsCompleted: false }) return null;
        var window = GetForegroundWindow();
        var cursor = Forms.Cursor.Position;
        try
        {
            GetWindowThreadProcessId(window, out int pid);
            using var process = Process.GetProcessById(pid);
            if (process.ProcessName.ToLowerInvariant() is not ("chrome" or "msedge" or "firefox" or "brave" or "opera" or "vivaldi"))
                return null;

            // UI Automation providers can block. Keep them off the dispatcher and bound the wait.
            pending = Task.Run<System.Drawing.Rectangle?>(() =>
            {
                try
                {
                    var item = AutomationElement.FromPoint(new System.Windows.Point(cursor.X, cursor.Y));
                    if (item?.Current.ControlType != ControlType.Image || item.Current.IsOffscreen) return null;
                    var rect = item.Current.BoundingRectangle;
                    for (int i = 0; i < 32 && item != null; i++)
                    {
                        if (item.Current.ControlType == ControlType.Document)
                        {
                            rect.Intersect(item.Current.BoundingRectangle);
                            if (rect.IsEmpty || rect.Width < 24 || rect.Height < 24 || !rect.Contains(cursor.X, cursor.Y)) return null;
                            return new System.Drawing.Rectangle((int)rect.X, (int)rect.Y, (int)rect.Width, (int)rect.Height);
                        }
                        item = TreeWalker.ControlViewWalker.GetParent(item);
                    }
                }
                catch (Exception) { } // Page changed or accessibility tree unavailable.
                return null;
            });
            var area = await pending.WaitAsync(TimeSpan.FromMilliseconds(600));
            if (area is not { } bounds || window != GetForegroundWindow() || Forms.Cursor.Position != cursor ||
                GetAncestor(WindowFromPoint(cursor), 2) != window || !Forms.Screen.FromPoint(cursor).Bounds.Contains(bounds))
                return null;
            return OverlayGlass.CaptureDesktop(bounds);
        }
        catch (Exception) { return null; }
    }
}
