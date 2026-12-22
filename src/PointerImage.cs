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
    [StructLayout(LayoutKind.Sequential)] private struct Frame { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out Frame frame);
    private static Task? pending;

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

    // What accessibility knows about the pointed spot. Image is trusted; Hint still has to look like a picture.
    private sealed record Target(string? File = null, Rectangle Image = default, Rectangle Hint = default,
        Rectangle Clip = default, bool Private = false);

    internal static Task<PointerImage?> CaptureAsync() => CaptureAsync(Forms.Cursor.Position, OverlayGlass.CaptureDesktop);

    internal static async Task<PointerImage?> CaptureAsync(Point cursor, Func<Rectangle, BitmapSource?> capture)
    {
        var window = Root(cursor);
        var foreground = GetForegroundWindow();
        try
        {
            var name = new StringBuilder(128);
            GetClassName(window, name, name.Capacity);
            var shell = name.ToString();
            bool desktop = shell is "WorkerW" or "Progman";
            bool explorer = desktop || shell is "CabinetWClass" or "ExploreWClass";

            // Taken before anything else, so the pointer may move or the page scroll during the lookup.
            Task<PictureFinder?>? shot = null;
            if (window != IntPtr.Zero && !explorer && !shell.StartsWith("Shell_", StringComparison.Ordinal) && GetWindowRect(window, out var frame))
            {
                var area = Rectangle.Intersect(Rectangle.FromLTRB(frame.Left, frame.Top, frame.Right, frame.Bottom),
                    Forms.Screen.FromPoint(cursor).Bounds);
                shot = Task.Run(() => capture(area) is { } image ? new PictureFinder(image, area.Location) : null);
            }

            Target? target = null;
            // Accessibility providers and Shell folders may block. Allow one outstanding lookup.
            if (pending is not { IsCompleted: false })
            {
                var lookup = Task.Run<(string? Link, Target? Target)>(() => SelectedLink(foreground) is string link
                    ? (link, null) : (null, window == IntPtr.Zero ? null : Locate(window, cursor, explorer, desktop)));
                pending = lookup;
                try
                {
                    var hit = await lookup.WaitAsync(TimeSpan.FromMilliseconds(850));
                    if (hit.Link != null) return new(null, null, hit.Link);
                    target = hit.Target;
                }
                catch (Exception) { /* No answer from the app: the pixels below still work. */ }
            }
            if (target?.File != null) return new(target.File, null);
            if (target?.Private == true || shot == null || await shot is not { } finder) return null;
            return await Task.Run(() =>
            {
                var area = Choose(finder, target ?? new(), cursor);
                // Do not capture a dialog or a neighbouring window covering an image.
                if (area.IsEmpty) return null;
                foreach (int x in new[] { area.Left + 2, area.Right - 3 })
                    foreach (int y in new[] { area.Top + 2, area.Bottom - 3 })
                        if (Root(new Point(x, y)) != window) return null;
                return finder.Crop(area) is { } bitmap ? new PointerImage(null, bitmap) { Area = area } : null;
            });
        }
        catch (Exception) { return null; }
    }

    internal Rectangle Area { get; private init; }

    private static Rectangle Choose(PictureFinder finder, Target target, Point cursor)
    {
        var screen = Forms.Screen.FromPoint(cursor).Bounds;
        var image = Rectangle.Intersect(target.Image, screen);
        if (image.Width >= 36 && image.Height >= 36) return image;
        var found = finder.Around(cursor, target.Clip.IsEmpty ? screen : target.Clip);
        if (!found.IsEmpty) return found;
        var hint = Rectangle.Intersect(target.Hint, screen);
        return finder.LooksLikePicture(hint) ? hint : Rectangle.Empty;
    }

    private static Rectangle Pixels(System.Windows.Rect area) => area.IsEmpty ? Rectangle.Empty : Rectangle.FromLTRB(
        (int)Math.Ceiling(area.Left), (int)Math.Ceiling(area.Top), (int)Math.Floor(area.Right), (int)Math.Floor(area.Bottom));

    private static Target Locate(IntPtr root, Point cursor, bool explorer, bool desktop)
    {
        var point = new System.Windows.Point(cursor.X, cursor.Y);
        var item = AutomationElement.FromPoint(point);
        var image = System.Windows.Rect.Empty;
        var hint = System.Windows.Rect.Empty;
        var clip = System.Windows.Rect.Empty;
        var walker = TreeWalker.ControlViewWalker;
        for (int level = 0; level < 24 && item != null; level++, item = walker.GetParent(item))
        {
            var type = item.Current.ControlType;
            if (item.Current.IsPassword) return new(Private: true);
            if (explorer && (type == ControlType.ListItem || type == ControlType.DataItem))
                return new(FindFile(root, desktop, item.Current.Name));
            var area = item.Current.BoundingRectangle;
            bool container = type == ControlType.Document || type == ControlType.Pane || type == ControlType.Window;
            if (!explorer && !container && clip.IsEmpty && image.IsEmpty && area.Contains(point))
            {
                if (type == ControlType.Image) image = area;
                // The picture is often behind or inside the link or button that reacts to the pointer.
                else if (level < 4) image = ImageInside(item, point, level == 0 ? TreeScope.Descendants : TreeScope.Children);
                if (hint.IsEmpty && (type == ControlType.Hyperlink || type == ControlType.Button || type == ControlType.ListItem)) hint = area;
            }
            if (container && area.Contains(point)) clip = clip.IsEmpty ? area : System.Windows.Rect.Intersect(clip, area);
            if (type == ControlType.Window || item.Current.NativeWindowHandle == root.ToInt32()) break;
        }
        if (!clip.IsEmpty)
        {
            image.Intersect(clip);
            hint.Intersect(clip);
        }
        return new(null, Pixels(image), Pixels(hint), Pixels(clip));
    }

    private static System.Windows.Rect ImageInside(AutomationElement item, System.Windows.Point point, TreeScope scope)
    {
        var best = System.Windows.Rect.Empty;
        var request = new CacheRequest { AutomationElementMode = AutomationElementMode.None };
        request.Add(AutomationElement.BoundingRectangleProperty);
        using (request.Activate())
            foreach (AutomationElement child in item.FindAll(scope, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Image)))
            {
                var area = child.Cached.BoundingRectangle;
                if (area.Width >= 36 && area.Height >= 36 && area.Contains(point)
                    && (best.IsEmpty || area.Width * area.Height < best.Width * best.Height)) best = area;
            }
        return best;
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
