using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;

namespace Winky;

// Tooltips in the colors of the style, with round corners, instead of the white system rectangle.
internal static class Tips
{
    private static readonly ControlTemplate Template = (ControlTemplate)XamlReader.Parse("""
        <ControlTemplate TargetType="ToolTip" xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
         <Border Background="{TemplateBinding Background}" BorderBrush="{TemplateBinding BorderBrush}" BorderThickness="1"
                 CornerRadius="7" Padding="9,5,9,6" SnapsToDevicePixels="True">
          <TextBlock Text="{TemplateBinding Content}" TextWrapping="Wrap" MaxWidth="300"/>
         </Border>
        </ControlTemplate>
        """);

    // hideFromGlass: the glass photographs the screen, and a tip over it would come back as a smudge behind itself.
    public static Style Create(Color surface, Color ink, bool hideFromGlass)
    {
        var style = new Style(typeof(ToolTip));
        void Set(DependencyProperty property, object value) => style.Setters.Add(new Setter(property, value));
        Set(Control.TemplateProperty, Template);
        Set(Control.BackgroundProperty, Frozen(surface));
        Set(Control.ForegroundProperty, Frozen(ink));
        Set(Control.BorderBrushProperty, Frozen(Color.FromArgb(70, ink.R, ink.G, ink.B)));
        Set(Control.FontFamilyProperty, new FontFamily("Segoe UI"));
        Set(Control.FontSizeProperty, 12.0);
        Set(ToolTip.HasDropShadowProperty, false);
        if (hideFromGlass)
            style.Setters.Add(new EventSetter(ToolTip.OpenedEvent, new RoutedEventHandler(Exclude)));
        return style;
    }

    private static void Exclude(object sender, RoutedEventArgs e)
    {
        if (PresentationSource.FromVisual((Visual)sender) is HwndSource source)
            SetWindowDisplayAffinity(source.Handle, 0x11);
    }

    private static SolidColorBrush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    [DllImport("user32.dll")]
    private static extern bool SetWindowDisplayAffinity(IntPtr window, uint affinity);
}
