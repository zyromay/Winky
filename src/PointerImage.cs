using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Automation;
using System.Windows.Media.Imaging;
using Forms = System.Windows.Forms;
using Point = System.Drawing.Point;
using Rectangle = System.Drawing.Rectangle;

namespace Winky;

// Only consulted on an explicit shortcut. Neither the clipboard nor the selection is changed.
internal sealed record PointerImage(string? File, BitmapSource? Bitmap, string? Link = null)
{
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr window, StringBuilder text, int length);
    private static IntPtr Root(Point point) => GetAncestor(WindowFromPoint(point), 2);
    private static Task<(string? Link, string? File, Rectangle Area)>? pending;

    internal static string? WebSelection(string text)
    {
        if (text.Length > 4096) return null;
        text = text.Trim();
        if (text.Length == 0 || text.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))) return null;
        if (text.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ||
            System.Text.RegularExpressions.Regex.IsMatch(text, @"^[\w-]+(?:\.[\w-]+)+/"))
            text = "https://" + text;
        return Uri.TryCreate(text, UriKind.Absolute, out var uri) && LinkDownloader.IsWebLink(uri) ? text : null;
    }

    private static string? SelectedLink(IntPtr foreground)
    {
        try
        {
            if (foreground == IntPtr.Zero || GetForegroundWindow() != foreground) return null;
            var element = AutomationElement.FocusedElement;
            for (int i = 0; i < 10 && element != null; i++, element = TreeWalker.ControlViewWalker.GetParent(element))
            {
                if (element.Current.IsPassword || element.Current.IsOffscreen) return null;
                if (element.TryGetCurrentPattern(TextPattern.Pattern, out var pattern))
                {
                    var ranges = ((TextPattern)pattern).GetSelection();
                    return ranges.Length == 1 ? WebSelection(ranges[0].GetText(4097)) : null;
                }
                if (element.Current.ControlType == ControlType.Window) break;
            }
        }
        catch (Exception) { /* The focused app may not expose text selections. */ }
        return null;
    }

    internal static async Task<PointerImage?> CaptureAsync()
    {
        if (pending is { IsCompleted: false }) return null;
        var cursor = Forms.Cursor.Position;
        var window = Root(cursor);
        var foreground = GetForegroundWindow();
        try
        {
            // Accessibility providers and Shell folders may block. Allow one outstanding lookup.
            pending = Task.Run(() =>
            {
                if (SelectedLink(foreground) is string link) return (link, (string?)null, Rectangle.Empty);
                var target = window == IntPtr.Zero ? default : Locate(window, cursor);
                return ((string?)null, target.File, target.Area);
            });
            var hit = await pending.WaitAsync(TimeSpan.FromMilliseconds(850));
            if (GetForegroundWindow() != foreground) return null;
            if (hit.Link != null) return new(null, null, hit.Link);
            var now = Forms.Cursor.Position;
            if (Root(cursor) != window || Math.Abs(now.X - cursor.X) > 12 || Math.Abs(now.Y - cursor.Y) > 12) return null;
            if (hit.File != null) return new(hit.File, null);
            var area = Rectangle.Intersect(hit.Area, Forms.Screen.FromPoint(cursor).Bounds);
            if (area.Width < 36 || area.Height < 36 || !area.Contains(cursor)) return null;
            // Do not capture a dialog or a neighbouring window covering an image.
            foreach (int x in new[] { area.Left + 2, area.Right - 3 })
                foreach (int y in new[] { area.Top + 2, area.Bottom - 3 })
                    if (Root(new Point(x, y)) != window) return null;
            return OverlayGlass.CaptureDesktop(area) is { } bitmap ? new(null, bitmap) : null;
        }
        catch (Exception) { return null; }
    }

    private static (string? File, Rectangle Area) Locate(IntPtr root, Point cursor)
    {
        var name = new StringBuilder(128);
        GetClassName(root, name, name.Capacity);
        var shell = name.ToString();
        bool desktop = shell is "WorkerW" or "Progman";
        bool explorer = desktop || shell is "CabinetWClass" or "ExploreWClass";
        var point = new System.Windows.Point(cursor.X, cursor.Y);
        var item = AutomationElement.FromPoint(point);
        var image = System.Windows.Rect.Empty;
        var walker = TreeWalker.ControlViewWalker;
        for (int level = 0; level < 24 && item != null; level++, item = walker.GetParent(item))
        {
            var type = item.Current.ControlType;
            if (item.Current.IsPassword || item.Current.IsOffscreen) return default;
            if (explorer && (type == ControlType.ListItem || type == ControlType.DataItem))
                return (FindFile(root, desktop, item.Current.Name), default);
            if (type == ControlType.Image && image.IsEmpty) image = item.Current.BoundingRectangle;
            if (!image.IsEmpty && (type == ControlType.Document || type == ControlType.Pane || type == ControlType.Window))
            {
                var clip = item.Current.BoundingRectangle;
                if (!clip.IsEmpty) image.Intersect(clip);
                if (!image.Contains(point)) return default;
            }
            if (type == ControlType.Window || item.Current.NativeWindowHandle == root.ToInt32()) break;
        }
        if (explorer || image.IsEmpty || !image.Contains(point)) return default;
        return (null, Rectangle.FromLTRB((int)Math.Ceiling(image.Left), (int)Math.Ceiling(image.Top),
            (int)Math.Floor(image.Right), (int)Math.Floor(image.Bottom)));
    }

    private static string? FindFile(IntPtr root, bool desktop, string label)
    {
        if (string.IsNullOrWhiteSpace(label) || label.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (desktop)
        {
            directories.Add(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
            directories.Add(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory));
        }
        else
        {
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application", true)!)!;
            try
            {
                foreach (dynamic window in shell.Windows())
                {
                    try
                    {
                        if ((long)window.HWND != root.ToInt64()) continue;
                        string folder = window.Document.Folder.Self.Path;
                        if (Path.IsPathFullyQualified(folder) && !folder.StartsWith(@"\\")) directories.Add(folder);
                    }
                    catch (Exception) { /* closed tab or virtual folder */ }
                }
            }
            finally { Marshal.ReleaseComObject(shell); }
            if (directories.Count != 1) return null;
        }
        return MatchFile(directories, label);
    }

    internal static string? MatchFile(IEnumerable<string> directories, string label)
    {
        // Explorer may hide the extension. Never guess between two same-named images.
        string? found = null;
        foreach (var folder in directories.Where(Directory.Exists))
        {
            foreach (var path in Directory.EnumerateFiles(folder, label + "*"))
            {
                if (!string.Equals(Path.GetFileName(path), label, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(Path.GetFileNameWithoutExtension(path), label, StringComparison.OrdinalIgnoreCase)) continue;
                if (!Overlay.IsSupportedFile(path)) continue;
                if (found != null) return null;
                found = path;
            }
        }
        return found;
    }
}
