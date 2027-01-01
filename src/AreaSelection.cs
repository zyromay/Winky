using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Winky;

public partial class Overlay
{
    private Canvas? selectionLayer;

    private void BeginAreaSelection()
    {
        if (converting || copyingOutput || browserImport != null || selectionLayer != null) return;
        var snapshot = OverlayGlass.CaptureBehind(new WindowInteropHelper(this).Handle, currentScreenBounds, out _);
        if (snapshot == null)
        {
            Say("Screen capture unavailable.");
            return;
        }
        glassRefresh.Stop();
        var layer = new Canvas { Background = new ImageBrush(snapshot) { Stretch = Stretch.Fill }, Cursor = Cursors.Cross };
        selectionLayer = layer;
        var outline = new Border { BorderThickness = new Thickness(2), BorderBrush = Brushes.White,
            Background = new SolidColorBrush(Color.FromArgb(42, 171, 106, 255)), IsHitTestVisible = false };
        var help = new Border { Background = new SolidColorBrush(Color.FromRgb(32, 18, 49)), CornerRadius = new CornerRadius(14),
            Padding = new Thickness(16, 9, 16, 9), IsHitTestVisible = false,
            Child = new TextBlock { Text = "Drag to select  ·  Esc to cancel", Foreground = Brushes.White, FontSize = 15 } };
        layer.Children.Add(help);
        Canvas.SetTop(help, 20);
        Canvas.SetLeft(help, 20);
        layer.Children.Add(outline);
        Point start = default;
        Rect Region(MouseEventArgs e)
        {
            var end = e.GetPosition(layer);
            return new Rect(start, new Point(Math.Clamp(end.X, 0, layer.ActualWidth), Math.Clamp(end.Y, 0, layer.ActualHeight)));
        }
        layer.MouseLeftButtonDown += (_, e) =>
        {
            start = e.GetPosition(layer);
            help.Visibility = Visibility.Collapsed;
            layer.CaptureMouse();
            e.Handled = true;
        };
        layer.MouseMove += (_, e) =>
        {
            if (!layer.IsMouseCaptured) return;
            var area = Region(e);
            Canvas.SetLeft(outline, area.Left);
            Canvas.SetTop(outline, area.Top);
            outline.Width = area.Width;
            outline.Height = area.Height;
        };
        layer.MouseLeftButtonUp += (_, e) =>
        {
            if (!layer.IsMouseCaptured) return;
            var area = Region(e);
            double sx = snapshot.PixelWidth / layer.ActualWidth, sy = snapshot.PixelHeight / layer.ActualHeight;
            EndAreaSelection();
            if (area.Width < 3 || area.Height < 3 || layer.ActualWidth <= 0 || layer.ActualHeight <= 0) return;
            int x = Math.Clamp((int)(area.Left * sx), 0, snapshot.PixelWidth - 1);
            int y = Math.Clamp((int)(area.Top * sy), 0, snapshot.PixelHeight - 1);
            int w = Math.Clamp((int)Math.Ceiling(area.Width * sx), 1, snapshot.PixelWidth - x);
            int h = Math.Clamp((int)Math.Ceiling(area.Height * sy), 1, snapshot.PixelHeight - y);
            // Copy just the cropped pixels so the full-screen snapshot is not retained by CroppedBitmap.
            var crop = new WriteableBitmap(new CroppedBitmap(snapshot, new Int32Rect(x, y, w, h)));
            crop.Freeze();
            ImportPointerImage(crop);
        };
        layer.MouseRightButtonDown += (_, _) => EndAreaSelection();
        Backdrop.Children.Add(layer);
        Panel.SetZIndex(layer, int.MaxValue);
        Deactivated += CancelSelection;
    }

    private void CancelSelection(object? sender, EventArgs e) => EndAreaSelection();

    private void EndAreaSelection()
    {
        if (selectionLayer == null) return;
        Deactivated -= CancelSelection;
        selectionLayer.ReleaseMouseCapture();
        Backdrop.Children.Remove(selectionLayer);
        selectionLayer = null;
        if (IsVisible && glassEnabled) glassRefresh.Start();
    }
}
