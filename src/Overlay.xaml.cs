using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Linq;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Shapes;
using Forms = System.Windows.Forms;

namespace Winky;

public partial class Overlay : Window
{
    private const double WheelDisplayWidth = 536;
    private const double WheelWithPanelWidth = 420;
    private const double PaletteWidth = 218; // the same whatever the corners
    private double PaletteRadius => 19 * cornerScale;
    private double PanelRadius => 21 * cornerScale;
    private double cornerScale = 1, glassTint = .5, shadowDepth = .5;
    private const double CompactPanelScale = .78;
    private const double PopoverGap = 12;
    private const double Center = 310;
    private const double OuterRadius = 302;
    private const double InnerRadius = 121;
    private readonly List<Button> wheelButtons = new();
    private readonly List<Button> paletteButtons = new();
    private readonly TextBlock[,] toolLabels = new TextBlock[2, SectorCount];
    private bool compact;
    private bool sessionStarted;
    private bool glassEnabled;
    private Point? openingPointer;
    private bool? openedAbove; // which side of the pointer the palette opened on
    private long openedAt;
    private Point? draggedPalettePosition;
    private Vector paletteDragOffset;
    private List<Button> Buttons => compact ? paletteButtons : wheelButtons;
    internal static IReadOnlyList<(string Label, string Icon)> ToolList => tools; // also drawn in the Settings preview
    private static readonly (string Label, string Icon)[] tools =
    {
        ("Compress", "M 3,9 V 3 H 9 M 15,3 H 21 V 9 M 21,15 V 21 H 15 M 9,21 H 3 V 15 M 4,4 L 10,10 M 7,10 H 10 V 7 M 20,20 L 14,14 M 14,17 V 14 H 17"),
        ("Download from link", "M 2,16 V 22 H 22 V 16 M 12,2 V 16 M 6,10 L 12,16 18,10"),
        ("Remove background", "M 3,8 V 3 H 8 M 16,3 H 21 V 8 M 21,16 V 21 H 16 M 8,21 H 3 V 16 M 12,7 A 3,3 0 1 1 12,13 A 3,3 0 1 1 12,7 M 7,18 Q 7,14 12,14 Q 17,14 17,18"),
        ("Upscaling", "M 2,2 H 22 V 22 H 2 Z M 6,18 L 18,6 M 11,6 H 18 V 13 M 6,11 V 18 H 13"),
        ("Convert", "M 4,8 H 20 M 16,4 L 20,8 16,12 M 20,16 H 4 M 8,12 L 4,16 8,20")
    };

    private static readonly string ImagePatterns = string.Join(";", Converter.PhotoExtensions.Select(extension => "*." + extension));
    private const string VideoPatterns = "*.mp4;*.m4v;*.wmv;*.avi;*.mov;*.webm;*.mkv";
    private static readonly string MediaFilter = "Photos and videos|" + ImagePatterns + ";" + VideoPatterns +
        "|Photos and images|" + ImagePatterns + "|Video|" + VideoPatterns;
    private static readonly HashSet<string> ImageExtensions = Extensions(ImagePatterns);
    private static readonly HashSet<string> VideoExtensions = Extensions(VideoPatterns);
    private const string UnsupportedFile = "Choose a photo or video in a supported format.";

    public static readonly DependencyProperty ShowKeyboardSelectionProperty =
        DependencyProperty.Register(nameof(ShowKeyboardSelection), typeof(bool), typeof(Overlay),
            new PropertyMetadata(false, (owner, _) => ((Overlay)owner).RefreshToolHighlight()));

    public bool ShowKeyboardSelection
    {
        get => (bool)GetValue(ShowKeyboardSelectionProperty);
        private set => SetValue(ShowKeyboardSelectionProperty, value);
    }

    private static HashSet<string> Extensions(string patterns)
    {
        var extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string pattern in patterns.Split(';'))
            extensions.Add(pattern[1..]);
        return extensions;
    }

    internal static bool IsSupportedFile(string path)
    {
        string extension = System.IO.Path.GetExtension(path);
        return (ImageExtensions.Contains(extension) || VideoExtensions.Contains(extension)) && File.Exists(path);
    }
    private string DefaultHint => compact
        ? string.Empty
        : "Esc to close · Arrow keys to navigate";

    private const int CompressTool = 0;
    private const int DownloadTool = 1;
    private const int BackgroundTool = 2;
    private const int UpscaleTool = 3;
    private const int ConvertTool = 4;
    private int activeTool = ConvertTool;
    private int jobTool = ConvertTool;
    private int? toolWaitingForFile;
    private Uri? previewSource;
    private BitmapImage? pendingImage;
    private string? currentFile;
    private readonly List<string> mediaFiles = new();
    private readonly HashSet<string> checkedFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> folderOf = new(StringComparer.OrdinalIgnoreCase); // file -> the folder it was added with
    private readonly Dictionary<string, ToggleButton> previewChecks = new(StringComparer.OrdinalIgnoreCase);
    private string[] batchFiles = Array.Empty<string>();
    private bool IsBatch => batchFiles.Length > 1;
    private bool IsPhotoBatch => IsBatch && !SelectionHasVideo;
    private bool SelectionHasVideo => currentFile is string file && Converter.IsVideo(file) || batchFiles.Any(Converter.IsVideo);
    private bool IsMixedBatch => IsBatch && batchFiles.Any(Converter.IsVideo) && batchFiles.Any(Converter.IsImage);
    private string? batchConvertTarget;
    private (string Target, ImageQuality Quality, int LongSide)? batchCompressPreset;
    private string? lastOutput;
    private bool lastOutputIsTemporary;
    private bool copyingOutput;
    private sealed record RecentResult(string File, bool Temporary, string? Source, PhotoshopTransfer? Photoshop, bool Upscaled);
    private RecentResult? recentResult;
    private string? lastOutputSource;
    private bool lastUpscaled; // the last result is an upscaled photo: Compare shows it next to the original
private PhotoshopTransfer? lastPhotoshopTransfer;
    private bool converting;
    private CancellationTokenSource? jobCancellation;
    private CancellationTokenSource? browserImport;
    private CancellationTokenSource? backgroundWarmup;
    private CancellationTokenSource? upscaleWarmup;
    private bool panelImageInvalid;
    private int inspectRevision;
    private System.Drawing.Rectangle currentScreenBounds;
    private WheelTheme? appliedTheme;
    private bool appliedHighContrast;
    private readonly Dictionary<string, (long Ticks, BitmapSource Image)> previewThumbs = new(StringComparer.OrdinalIgnoreCase);
    private bool IsVideoPanel => (activeTool is CompressTool or ConvertTool) && SelectionHasVideo && !IsMixedBatch;
    private PixelSize? sourceSize;
    private int panelRevision;
    private bool updatingSize;
    private bool hubDragActive;
    private bool previewPaused;
    private Button? highlightedSector;
    private double sectorTintOpacity = 0.22;
    private const double RestingAuraOpacity = 0.76;
    private bool estimateEnabled;
    private VideoInfo? estimateVideoInfo;
    private CancellationTokenSource? estimateCancellation;
    private readonly SemaphoreSlim estimateSlot = new(1);
    private readonly System.Windows.Threading.DispatcherTimer copyReset = new() { Interval = TimeSpan.FromSeconds(1.6) };
    // The glass comes from a screen capture: with the palette open it refreshes now and then,
    // otherwise it would show windows that are gone (colored smudges over a white window).
    private readonly System.Windows.Threading.DispatcherTimer glassRefresh = new() { Interval = GlassIdleInterval };
    private long glassFingerprint;

    // Mixes the accent toward the ink color until it stands out from the background (contrast ratio of at least 1.9).
    internal static Color Distinct(Color accent, Color background, Color ink, double contrast = 1.9)
    {
        static double Lum(Color c)
        {
            static double L(byte v) { double s = v / 255.0; return s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4); }
            return 0.2126 * L(c.R) + 0.7152 * L(c.G) + 0.0722 * L(c.B);
        }
        static double Ratio(Color a, Color b) { double x = Lum(a) + 0.05, y = Lum(b) + 0.05; return Math.Max(x, y) / Math.Min(x, y); }
        if (Ratio(accent, background) >= contrast)
            return accent;
        for (double t = 0.1; t <= 1.0; t += 0.05)
        {
            var mixed = Color.FromRgb((byte)(accent.R + (ink.R - accent.R) * t), (byte)(accent.G + (ink.G - accent.G) * t), (byte)(accent.B + (ink.B - accent.B) * t));
            if (Ratio(mixed, background) >= contrast)
                return mixed;
        }
        return ink;
    }

    private static SolidColorBrush FrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    internal void ApplyTheme(WheelTheme theme)
    {
        bool highContrast = SystemParameters.HighContrast;
        if (theme == appliedTheme && highContrast == appliedHighContrast)
        {
            if (IsVisible)
                ApplyPaletteSize(Forms.Screen.FromHandle(new WindowInteropHelper(this).Handle));
            return;
        }
        appliedTheme = theme;
        appliedHighContrast = highContrast;

        WheelTheme.TryColor(theme.Background, out var background);
        WheelTheme.TryColor(theme.Accent, out var accent);
        PaletteSize = theme.PaletteSize is >= .8 and <= 2 ? theme.PaletteSize : 0;
        if (IsVisible)
            ApplyPaletteSize(Forms.Screen.FromHandle(new WindowInteropHelper(this).Handle));
        // Off with the Glass slider at zero, and always in Windows high contrast.
        glassEnabled = theme.HasGlass && !highContrast;
        cornerScale = WheelTheme.CornerScale(theme.Corners);
        glassTint = theme.Tint;
        shadowDepth = Math.Clamp(theme.Shadow, 0, 1);
        PaletteFace.CornerRadius = new CornerRadius(PaletteRadius);
        Resources["InnerCorners"] = new CornerRadius(10 * cornerScale); // drop row and tools follow the palette's own corners
        Resources["ButtonCorners"] = new CornerRadius(ButtonRadius);
        ToolPanel.CornerRadius = new CornerRadius(PanelRadius);
        JobCard.CornerRadius = ResultCard.CornerRadius = HintCard.CornerRadius = new CornerRadius(StatusRadius);
        UpdateNoteBody.CornerRadius = new CornerRadius(13 * cornerScale);
        if (!glassEnabled)
            GlassScene.SetDesktop(null);
        // The layered window passes mouse input through pixels with zero alpha.
        Background = compact ? Brushes.Transparent
            : FrozenBrush(Color.FromArgb(glassEnabled ? (byte)45 : (byte)198, 18, 20, 24));
        GlassScene.Visibility = glassEnabled ? Visibility.Visible : Visibility.Collapsed;
        var ink = WheelTheme.Ink(background);
        var logoAccent = accent;
        // An accent that matches the background would hide every selected chip and tool: push it away from the background.
        accent = Distinct(accent, background, ink);
        Resources["WheelInk"] = FrozenBrush(ink);
        if (highContrast)
            Resources.Remove(typeof(ToolTip));
        else
            Resources[typeof(ToolTip)] = Tips.Create(Tone(background, ink, .1), ink, glassEnabled);
        Resources["Accent"] = FrozenBrush(accent);
        Resources["AccentInk"] = FrozenBrush(WheelTheme.Ink(accent));
        // The update dot is tiny: it needs more contrast than a whole button to be noticed.
        Resources["UpdateMark"] = FrozenBrush(Distinct(accent, background, ink, 4.5));
        Resources["WheelBorder"] = FrozenBrush(WithAlpha(ink, glassEnabled ? (byte)94 : (byte)84));
        Resources["SectorFill"] = FrozenBrush(glassEnabled ? WithAlpha(background, 44) : background);
        bool light = ink == Colors.Black;
        glassBackground = background;
        GlassScene.SetStrength(theme.GlassStrength);
        GlassScene.Edge = Math.Clamp(theme.EdgeLight, 0, 1);
        double strength = theme.GlassStrength, tint = theme.Tint;
        GlassScene.Tint = light => WheelTheme.GlassTint(background, strength, light, tint);
        GlassScene.Shadow = shadowDepth;
        double gradient = GlassScene.Gradient = Math.Clamp(theme.Gradient, 0, 1);
        solidSurface = WheelTheme.Sweep(WheelTheme.Shades(background, gradient));
        GlassScene.Retint();
        // The glass draws its own edge light and shadow (OverlayGlass). A WPF shadow on a see-through card
        // would come from its text, and soften it.
        PaletteFace.Effect = ToolPanel.Effect = PanelShadow();

        UpdateNoteBody.Effect = glassEnabled || shadowDepth == 0 ? null
            : new DropShadowEffect { BlurRadius = 26, ShadowDepth = 7, Direction = 270, Opacity = .9 * shadowDepth };
        Resources["GlassEdge"] = glassEnabled ? Brushes.Transparent : Resources["WheelBorder"];
        // The drop target shares the refracted desktop behind the palette.
        // Keep a thin highlight here instead of stacking opaque hover and drop fills.
        Resources["SourceSurface"] = FrozenBrush(glassEnabled ? WithAlpha(ink, 24)
            : WithAlpha(light ? Colors.White : Colors.Black, 34));
        var drop = new LinearGradientBrush(WithAlpha(ink, 29), WithAlpha(ink, 5), 72);
        drop.GradientStops.Add(new GradientStop(WithAlpha(accent, 12), .6));
        drop.Freeze();
        Resources["DropGlass"] = glassEnabled ? drop : Resources["SourceSurface"];
        Resources["DropEdge"] = FrozenBrush(WithAlpha(ink, glassEnabled ? (byte)45 : (byte)84));
        Resources["PanelSurface"] = solidSurface;
        // Solid accent on the selected tool and chips, as in the website demo.
        var accentShades = WheelTheme.AccentShades(accent, gradient);
        Resources["AccentSurface"] = WheelTheme.Sweep(accentShades);
        // On buttons the accent lets a little glass through, and a brighter line on the top left catches the light.
        Resources["AccentGlass"] = WheelTheme.Sweep(accentShades, glassEnabled ? (byte)214 : (byte)255);
        if (glassEnabled)
        {
            var edge = new LinearGradientBrush(WithAlpha(ink, light ? (byte)62 : (byte)112), WithAlpha(ink, light ? (byte)46 : (byte)58), 45);
            edge.GradientStops.Add(new GradientStop(WithAlpha(ink, 26), .5));
            edge.Freeze();
            Resources["ButtonEdge"] = edge;
        }
        else
            Resources["ButtonEdge"] = Resources["WheelBorder"];
        // The Gloss icon follows the theme: the gradient comes from the accent color, the eyes from the background.
        Resources["GlossIcon"] = GlossIcon.Create(logoAccent, background);
        logoColors = (logoAccent, background);
        if (PaletteTitle.Template?.FindName("PaletteLogo", PaletteTitle) is Image logo && logo.ReadLocalValue(Image.SourceProperty) != DependencyProperty.UnsetValue)
            logo.Source = GlossIcon.CreateWinking(logoAccent, background, logoWink); // keep the animated copy in the theme colors
        Resources["HubBackground"] = glassEnabled ? Resources["DropGlass"] : FrozenBrush(Tone(background, ink, 0.07));
        Resources["WheelEdge"] = FrozenBrush(glassEnabled ? WithAlpha(ink, 40) : Tone(background, Colors.Black, 0.30));
        double chip = light ? 70 : 20;
        if (glassEnabled)
        {
            var chipBrush = new LinearGradientBrush(WithAlpha(Colors.White, (byte)(chip * (1 + .6 * gradient))), WithAlpha(Colors.White, (byte)(chip * (1 - .45 * gradient))), 70);
            chipBrush.Freeze();
            Resources["ChipBackground"] = chipBrush;
        }
        else
            Resources["ChipBackground"] = WheelTheme.Sweep(WheelTheme.Shades(Tone(background, ink, 0.05), gradient));
        sectorTintOpacity = WheelTheme.Ink(Tone(background, accent, 0.22)) == ink ? 0.22
            : WheelTheme.Ink(Tone(background, accent, 0.08)) == ink ? 0.08 : 0;

        var glow = new RadialGradientBrush();
        glow.GradientStops.Add(new GradientStop(WithAlpha(accent, 0), 0.80));
        glow.GradientStops.Add(new GradientStop(WithAlpha(accent, 88), 0.865));
        glow.GradientStops.Add(new GradientStop(WithAlpha(accent, 39), 0.91));
        glow.GradientStops.Add(new GradientStop(WithAlpha(accent, 0), 1));
        glow.Freeze();
        Resources["AuraFill"] = glow;

        var rim = new LinearGradientBrush(WithAlpha(accent, 176), WithAlpha(accent, 20), 45);
        rim.GradientStops.Insert(1, new GradientStop(WithAlpha(accent, 80), 0.56));
        rim.Freeze();
        var glassRim = new LinearGradientBrush(WithAlpha(Colors.White, 164), WithAlpha(accent, 38), 145);
        glassRim.Freeze();
        Resources["AuraRim"] = glassEnabled ? glassRim : rim;
        SetAuraOpacity();
        UpdateGlass();
        AdaptTint();
    }

    private DropShadowEffect? PanelShadow() =>
        compact && !glassEnabled && shadowDepth > 0
            ? new DropShadowEffect { BlurRadius = 20, ShadowDepth = 5, Direction = 270, Opacity = .6 * shadowDepth } : null;

    private static Color WithAlpha(Color color, byte alpha) => Color.FromArgb(alpha, color.R, color.G, color.B);

    private static Color Tone(Color from, Color toward, double amount) => Color.FromRgb(
        Blend(from.R, toward.R, amount), Blend(from.G, toward.G, amount), Blend(from.B, toward.B, amount));
    private static byte Blend(byte from, byte toward, double amount) => (byte)Math.Round(from + (toward - from) * amount);

    private void ApplyLayout(bool usePalette)
    {
        if (compact == usePalette)
            return;

        bool showDefaultHint = Hint.Text == DefaultHint;
        compact = usePalette;
        if (showDefaultHint)
            Hint.Text = DefaultHint;
        Grid.SetRow(ToolPanel, compact ? 0 : 1);
        ToolPanel.AllowDrop = compact;
        ToolPanel.LayoutTransform = compact ? new ScaleTransform(CompactPanelScale, CompactPanelScale) : Transform.Identity;
        OverlayView.Margin = compact ? new Thickness(12) : new Thickness(24, 36, 24, 18);
        if (!compact)
            OverlayPosition.X = OverlayPosition.Y = 0;
        // in the palette the panel is as tall as the palette: aligned edges and buttons always in the same place
        ToolPanel.VerticalAlignment = compact ? VerticalAlignment.Stretch : VerticalAlignment.Center;
        SyncPanelHeight();
        PaletteFace.Effect = ToolPanel.Effect = PanelShadow();
        WheelFace.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        PaletteFace.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
        HubArea.HorizontalAlignment = compact ? HorizontalAlignment.Left : HorizontalAlignment.Center;
        HubArea.VerticalAlignment = compact ? VerticalAlignment.Top : VerticalAlignment.Center;
        HubArea.Margin = compact ? new Thickness(18, 54, 0, 0) : new Thickness(0);
        ToolPicker.VerticalAlignment = compact ? VerticalAlignment.Top : VerticalAlignment.Center;
        Hub.IsTabStop = !compact;
        Hub.Focusable = !compact;
        Hub.Visibility = compact ? Visibility.Hidden : Visibility.Visible;
        HubTitle.Visibility = HubHint.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        PreviewCaption.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        UpdateInputActions();
        UpdateLayoutForPanel();
        RefreshToolHighlight();
    }

    // Every panel beside the palette is exactly as tall as the palette, never taller: extra options scroll inside it.
    // The panel is scaled by CompactPanelScale, so its own height is the palette's divided by that scale.
    private void SyncPanelHeight() =>
        ToolPanel.Height = compact && ToolPicker.ActualHeight > 0 ? ToolPicker.ActualHeight / CompactPanelScale : double.NaN;

    private void UpdateLayoutForPanel()
    {
        bool panelOpen = ToolPanel.Visibility == Visibility.Visible;
        double wheelWidth = panelOpen ? WheelWithPanelWidth : WheelDisplayWidth;
        ToolPicker.Width = compact ? PaletteWidth : wheelWidth;
        var hubScale = compact ? 0.13 : wheelWidth / (2 * Center);
        HubArea.LayoutTransform = new ScaleTransform(hubScale, hubScale);
        // Panel to the right of the palette; if there's no room on the right it opens on the left (panelOnLeft),
        // so the palette stays under the pointer instead of jumping away.
        bool left = compact && panelOnLeft;
        var panelColumn = new GridLength(ToolPanel.Width * CompactPanelScale + PopoverGap);
        var columns = ((Grid)ToolPicker.Parent).ColumnDefinitions;
        columns[0].Width = left ? panelColumn : GridLength.Auto;
        SecondColumn.Width = compact && !left ? panelColumn : GridLength.Auto;
        Grid.SetColumn(ToolPicker, left ? 1 : 0);
        Grid.SetColumn(ToolPanel, compact ? (left ? 0 : 1) : 0);
        ToolPanel.Margin = compact ? (left ? new Thickness(0, 0, PopoverGap, 0) : new Thickness(PopoverGap, 0, 0, 0)) : new Thickness(0, 14, 0, 0);
        ToolPanel.HorizontalAlignment = left ? HorizontalAlignment.Right : HorizontalAlignment.Stretch;
        // Progress, result and messages always sit under the palette and are as wide as it, even with the panel open.
        Grid.SetColumn(OverlayStatus, compact && left ? 1 : 0);
        Grid.SetColumnSpan(OverlayStatus, compact ? 1 : 2);
        OverlayStatus.MaxWidth = compact ? PaletteWidth : 900;
        UpdateHintVisibility();
    }

    private void UpdateGlass()
    {
        if (!glassEnabled || !IsVisible || !Backdrop.IsArrangeValid || !GlassScene.IsArrangeValid)
            return;

        var picker = compact ? GlassSurface(PaletteFace, PaletteRadius, 0) : GlassSurface(WheelGlass, double.PositiveInfinity, 0);
        var panel = GlassSurface(ToolPanel, PanelRadius, 1);
        var status = GlassSurface(StatusCard, StatusRadius, 2);
        GlassScene.SetCoach(CoachLayer.Children.Count > 0 && CoachLayer.Children[0] is Border coach
            ? GlassSurface(coach, coach.CornerRadius.TopLeft, 4) : default);
        // Use the cached scene immediately. Live screen updates continue independently.
        if (paletteDragging && GlassScene.Move(picker, panel, status, out bool needsFollow))
        {
            if (needsFollow)
                GlassScene.Follow();
            return;
        }
        GlassScene.Update(picker, panel, status);
        // If a panel, status card, or update bubble expanded outside our local scene crop, refresh immediately.
        if (!paletteDragging && !glassCapturing && GlassScene.HasScene && !GlassScene.CoversVisible(GlassPatchMargin))
            RefreshGlass();

        OverlayGlass.Surface GlassSurface(FrameworkElement element, double radius, int slot)
        {
            if (!element.IsVisible || !element.IsArrangeValid || element.ActualWidth <= 0 || element.ActualHeight <= 0)
                return new OverlayGlass.Surface(Rect.Empty, 0);
            var bounds = element.TransformToAncestor(Backdrop).TransformBounds(new Rect(element.RenderSize));
            double actualRadius = Math.Min(radius * bounds.Width / element.ActualWidth, Math.Min(bounds.Width, bounds.Height) / 2);
            return new OverlayGlass.Surface(bounds, actualRadius) { Buttons = GlassButtons(element, bounds.Width / element.ActualWidth, slot) };
        }
    }

    private double ButtonRadius => 9 * cornerScale;
    private readonly OverlayGlass.Inset[]?[] glassButtons = new OverlayGlass.Inset[]?[5];

    // The glass buttons on a surface, where they rest.
    // Returns the previous array when nothing changed, so the glass isn't computed again.
    private OverlayGlass.Inset[]? GlassButtons(FrameworkElement surface, double scale, int slot)
    {
        if (paletteDragging && glassButtons[slot] is { } resting)
            return resting;
        var found = new List<OverlayGlass.Inset>();
        var whole = new Rect(0, 0, surface.ActualWidth * scale, surface.ActualHeight * scale);
        foreach (var child in OverlayGlass.LiveButtons)
        {
            if (!child.IsVisible || child.ActualWidth <= 0 || !surface.IsAncestorOf(child))
                continue;
            var bounds = Place(child);
            var area = whole;
            for (DependencyObject? above = VisualTreeHelper.GetParent(child); above is not null && above != surface; above = VisualTreeHelper.GetParent(above))
                if (above is ScrollContentPresenter list)
                    area.Intersect(Place(list));
            if (!area.IsEmpty && bounds.IntersectsWith(area))
                found.Add(new OverlayGlass.Inset(bounds, (child is Border border ? border.CornerRadius.TopLeft : ButtonRadius) * scale, area, child.IsEnabled ? 1 : .4f));
        }
        // Larger first: a button inside a field is drawn over it. The rest only keeps the order steady.
        found.Sort((a, b) =>
        {
            int order = (b.Bounds.Width * b.Bounds.Height).CompareTo(a.Bounds.Width * a.Bounds.Height);
            if (order == 0) order = a.Bounds.Y.CompareTo(b.Bounds.Y);
            return order != 0 ? order : a.Bounds.X.CompareTo(b.Bounds.X);
        });
        if (glassButtons[slot] is not { } known || !known.AsSpan().SequenceEqual(found.ToArray()))
            glassButtons[slot] = found.ToArray();
        return glassButtons[slot];

        Rect Place(FrameworkElement child)
        {
            var center = child.TransformToAncestor(surface).Transform(new Point(child.ActualWidth / 2, child.ActualHeight / 2));
            // An entrance or a shake moves controls without a new layout: the glass would stay where it caught them.
            for (DependencyObject? moving = child; moving is not null && moving != surface; moving = VisualTreeHelper.GetParent(moving))
                if (moving is UIElement { RenderTransform: TranslateTransform shift })
                    center -= new Vector(shift.X, shift.Y);
            return new Rect((center.X - child.ActualWidth / 2) * scale, (center.Y - child.ActualHeight / 2) * scale, child.ActualWidth * scale, child.ActualHeight * scale);
        }
    }

    // The highlight behind the tools glides to the row under the pointer; over a row that's off it fades away.
    private Button? hoveredTool;

    private void GlideToolHover(object sender, MouseEventArgs e)
    {
        double y = e.GetPosition(PaletteTools).Y;
        MoveToolHover(paletteButtons.Find(button =>
        {
            double top = button.TranslatePoint(new Point(), PaletteTools).Y;
            return y >= top && y < top + button.ActualHeight;
        }));
    }

    private void HideToolHover(object sender, MouseEventArgs e) => MoveToolHover(null);

    private void MoveToolHover(Button? button)
    {
        if (button is { IsEnabled: false })
            button = null;
        if (button == hoveredTool)
            return;
        bool appearing = hoveredTool is null;
        hoveredTool = button;
        if (button is not null)
        {
            ToolHover.Height = Math.Max(0, button.ActualHeight - 2);
            double from = ToolHoverShift.Y, to = button.TranslatePoint(new Point(), PaletteTools).Y + 1;
            ToolHoverShift.Y = to;
            ToolHoverShift.BeginAnimation(TranslateTransform.YProperty, Animated && !appearing
                ? new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(170)) { EasingFunction = SoftEase, FillBehavior = FillBehavior.Stop } : null);
        }
        double shown = ToolHover.Opacity, target = button is null ? 0 : 1;
        ToolHover.Opacity = target;
        ToolHover.BeginAnimation(OpacityProperty, Animated
            ? new DoubleAnimation(shown, target, TimeSpan.FromMilliseconds(button is null ? 180 : 110)) { FillBehavior = FillBehavior.Stop } : null);
    }

    // Refresh small patches at display cadence during motion. Full-screen fallback
    // stays capped; back off quickly once the desktop stops changing.
    // Capture and computation overlap: the next capture starts while the last one is being turned into glass,
    // but there's never more than one of each in flight, so a slow PC just refreshes less often.
    // While dragging, two things run apart: the glass moves with the palette on every frame (Move, then
    // Follow re-refracts it at the new spot from the scene already there), and captures keep refreshing the
    // scene around the palette as fast as they can (~60 a second), so a video underneath keeps playing in it.
    // The wider margin while dragging covers where the palette is going before the next capture lands.
    private const int GlassPatchMargin = 64, GlassDragMargin = 96, GlassCropMargin = 112;
    // Adaptive cadence: full 60+ FPS (15 ms) whenever video/scrolling/dragging moves behind the glass,
    // stepping smoothly down to 48 ms -> 200 ms -> 1000 ms (1 Hz) once the background is completely still.
    private static readonly TimeSpan GlassActiveInterval = TimeSpan.FromMilliseconds(15),
        GlassIdleInterval = TimeSpan.FromMilliseconds(48),
        GlassQuietInterval = TimeSpan.FromMilliseconds(200),
        GlassStillInterval = TimeSpan.FromMilliseconds(1000),
        GlassDragInterval = TimeSpan.FromMilliseconds(15);
    private int glassQuietCount;
    private long glassCaptured;
    private bool glassMotion, refineGlass;
    private bool glassCapturing, glassPatching;
    private (OverlayGlass.RawCapture Shot, Int32Rect Area)? pendingPatch;

    private async void RefreshGlass()
    {
        if (!glassEnabled || !IsVisible)
        {
            glassRefresh.Stop();
            return;
        }
        // one capture at a time, and none while a finished one still waits for its patch:
        // a slower PC simply refreshes less often instead of piling up work
        if (glassCapturing || pendingPatch is not null)
            return;
        // While a job runs, screen captures would compete with it and with every other window: a few per second are enough.
        if (converting && !paletteDragging && Environment.TickCount64 - glassCaptured < 400)
            return;
        glassCaptured = Environment.TickCount64;
        var handle = new WindowInteropHelper(this).Handle;
        var screen = Forms.Screen.FromHandle(handle).Bounds;
        var area = GlassScene.PatchArea(paletteDragging ? GlassDragMargin : GlassPatchMargin);
        if (area is not Int32Rect patch)
        {
            await RefreshWholeGlass(handle, screen);
            return;
        }
        // Somewhere else on the screen: always new, even if it looks the same as the last spot (two blank pages).
        if (patch != glassPatch)
            glassFingerprint = 0;
        glassPatch = patch;
        var bounds = new System.Drawing.Rectangle(screen.X + patch.X, screen.Y + patch.Y, patch.Width, patch.Height);
        OverlayGlass.RawCapture? shot;
        glassCapturing = true;
        try
        {
            shot = await OverlayGlass.CaptureBehindRawAsync(handle, bounds, () => paletteDragging);
        }
        finally
        {
            glassCapturing = false;
        }
        if (shot is null)
        {
            if (IsVisible)
                glassRefresh.Stop(); // Windows without capture exclusion: keep the capture taken when opening
            return;
        }
        if (!IsVisible || screen != currentScreenBounds || !NoteGlassChange(shot.Fingerprint, smallPatch: (long)patch.Width * patch.Height <= 500_000))
        {
            OverlayGlass.Release(shot);
            return;
        }
        pendingPatch = (shot, patch);
        if (glassPatching)
            return;
        glassPatching = true;
        try
        {
            while (pendingPatch is { } next)
            {
                pendingPatch = null;
                bool fast = paletteDragging || glassMotion;
                refineGlass = fast;
                await GlassScene.PatchAsync(next.Shot, next.Area, fast);
                if (fast && !paletteDragging && !glassMotion)
                {
                    refineGlass = false;
                    GlassScene.Follow(fast: false);
                }
            }
        }
        finally
        {
            glassPatching = false;
        }
    }

    private Int32Rect glassPatch;
    private bool glassSweeping;
    private long glassSwept;

    // Patches only keep the surroundings of the glass fresh; the rest of the scene dates back to the opening.
    // Refresh all of it as the pointer reaches the palette and every now and then while it is dragged, or it
    // would show for a moment what used to be at the spot it moves to.
    private async void SweepGlass()
    {
        if (glassSweeping || !glassEnabled || !IsVisible || !paletteDragging && Environment.TickCount64 - glassSwept < 500)
            return;
        glassSweeping = true;
        try
        {
            do
            {
                while (glassCapturing) // one capture at a time: the end of one shows the window to captures again
                    await System.Threading.Tasks.Task.Delay(3);
                if (!IsVisible || !glassEnabled || !GlassScene.HasScene)
                    return;
                var handle = new WindowInteropHelper(this).Handle;
                var screen = Forms.Screen.FromHandle(handle).Bounds;
                if (screen.Width > 4096 || screen.Height > 4096)
                    return;
                OverlayGlass.RawCapture? shot;
                glassCapturing = true;
                try
                {
                    shot = await OverlayGlass.CaptureBehindRawAsync(handle, screen, () => paletteDragging);
                }
                finally
                {
                    glassCapturing = false;
                }
                if (shot is null)
                    return;
                if (screen == currentScreenBounds)
                    await GlassScene.SweepAsync(shot);
                else
                    OverlayGlass.Release(shot); // the palette went to another monitor meanwhile
                glassSwept = Environment.TickCount64;
                if (paletteDragging)
                    await System.Threading.Tasks.Task.Delay(300);
            }
            while (paletteDragging);
        }
        finally
        {
            glassSweeping = false;
        }
    }

    // No scene to patch yet (or a surface grew outside our local crop): capture only the fitted local region
    // unless the monitor exceeds MaxSceneSide (4096 px) and needs full-screen resampling.
    private async System.Threading.Tasks.Task RefreshWholeGlass(IntPtr handle, System.Drawing.Rectangle screen)
    {
        if (screen.Width <= 4096 && screen.Height <= 4096 && GlassScene.VisibleArea(GlassCropMargin) is Int32Rect local)
        {
            var cropBounds = new System.Drawing.Rectangle(screen.X + local.X, screen.Y + local.Y, local.Width, local.Height);
            OverlayGlass.RawCapture? shot;
            glassCapturing = true;
            try
            {
                shot = await OverlayGlass.CaptureBehindRawAsync(handle, cropBounds, () => paletteDragging);
            }
            finally
            {
                glassCapturing = false;
            }
            if (!IsVisible || screen != currentScreenBounds)
            {
                if (shot is not null) OverlayGlass.Release(shot);
                return;
            }
            if (shot is null)
            {
                glassRefresh.Stop();
                return;
            }
            glassFingerprint = shot.Fingerprint;
            glassQuietCount = 0;
            GlassScene.RefreshRaw(shot, originX: local.X, originY: local.Y);
            UpdateGlass();
            return;
        }
        BitmapSource? snapshot;
        long fingerprint;
        glassCapturing = true;
        try
        {
            (snapshot, fingerprint) = await OverlayGlass.CaptureBehindAsync(handle, screen, () => paletteDragging);
        }
        finally
        {
            glassCapturing = false;
        }
        if (!IsVisible || screen != currentScreenBounds)
            return;
        if (snapshot is null)
        {
            glassRefresh.Stop();
            return;
        }
        if (NoteGlassChange(fingerprint))
            GlassScene.Refresh(snapshot);
    }

    // False when the screen behind is the same as last time; ramps down smoothly to 1 Hz while still,
    // and snaps immediately back to 60+ FPS (15 ms) the moment anything moves behind the glass (video, scroll, drag).
    private bool NoteGlassChange(long fingerprint, bool smallPatch = false)
    {
        if (fingerprint == glassFingerprint)
        {
            if (paletteDragging) return false;
            if (glassQuietCount >= 12) return false;
            glassQuietCount++;
            if (glassQuietCount == 3)
            {
                glassMotion = false;
                glassRefresh.Interval = GlassIdleInterval;
                if (refineGlass && !glassPatching)
                {
                    refineGlass = false;
                    GlassScene.Follow(fast: false);
                }
            }
            else if (glassQuietCount == 5)
                glassRefresh.Interval = GlassQuietInterval;
            else if (glassQuietCount == 12)
                glassRefresh.Interval = GlassStillInterval;
            return false;
        }
        // Use the fast 3-sample drag renderer for sustained motion (video playback, scrolling, dragging).
        glassMotion = smallPatch && glassQuietCount < 3 && glassFingerprint != 0;
        glassFingerprint = fingerprint;
        glassQuietCount = 0;
        var interval = paletteDragging || smallPatch ? GlassActiveInterval : GlassIdleInterval;
        if (glassRefresh.Interval != interval)
            glassRefresh.Interval = interval;
        return true;
    }

    private Color glassBackground;

    // The job card and the result card take turns under the palette: the glass follows whichever is showing.
    private double StatusRadius => 12 * cornerScale;
    private Border StatusCard => JobCard.IsVisible ? JobCard : ResultCard.IsVisible ? ResultCard : HintCard;

    private void AdaptTint()
    {
        Adapt(PaletteFace, GlassScene.PickerLight);
        Adapt(ToolPanel, GlassScene.PanelLight);
        Adapt(JobCard, GlassScene.StatusLight);
        Adapt(ResultCard, GlassScene.StatusLight);
        Adapt(HintCard, GlassScene.StatusLight);
        Adapt(UpdateNoteBody, GlassScene.BubbleLight);
        if (CoachLayer.Children.Count > 0 && CoachLayer.Children[0] is Border coach)
            Adapt(coach, GlassScene.CoachLight);
        // The arrow sits outside the bubble's glass: same tint, a bit more solid.
        if (updateNotePlace == NotePlace.Over)
            UpdateNoteArrow.Fill = solidSurface;
        var arrow = WheelTheme.GlassTint(glassBackground, GlassScene.Strength, glassEnabled ? GlassScene.BubbleLight : null, glassTint);
        arrow.A = Math.Max(arrow.A, (byte)150);
        if (updateNotePlace != NotePlace.Over && (UpdateNoteArrow.Fill is not SolidColorBrush arrowFill || arrowFill.Color != arrow))
            UpdateNoteArrow.Fill = new SolidColorBrush(arrow);
        if (!compact)
        {
            var color = glassEnabled ? WheelTheme.GlassTint(glassBackground, GlassScene.Strength, GlassScene.PickerLight, glassTint)
                : Tone(glassBackground, Colors.Black, .30);
            if (WheelGlass.Fill is not SolidColorBrush existing || existing.Color != color)
                WheelGlass.Fill = new SolidColorBrush(color);
        }

        void Adapt(Border surface, double? behind)
        {
            // With glass behind, the tint is already mixed into it; solid until the first glass arrives.
            var fill = glassEnabled && behind is not null ? Brushes.Transparent : solidSurface;
            if (surface.Background != fill)
                surface.Background = fill;
        }
    }

    private Brush solidSurface = Brushes.Transparent;
    private bool panelOnLeft;

    private const double StatusReserve = 112;

    private void UpdatePalettePlacement()
    {
        if (!compact || openingPointer is not Point screenPoint || !IsVisible || !Backdrop.IsArrangeValid || !ToolPicker.IsArrangeValid)
            return;

        var pointer = Backdrop.PointFromScreen(screenPoint);
        var picker = ToolPicker.TransformToAncestor(Backdrop).TransformBounds(new Rect(ToolPicker.RenderSize));
        var visible = picker;
        if (ToolPanel.IsVisible && ToolPanel.IsArrangeValid)
            visible.Union(ToolPanel.TransformToAncestor(Backdrop).TransformBounds(new Rect(ToolPanel.RenderSize)));
        if (OverlayStatus.ActualHeight > 0 && OverlayStatus.IsArrangeValid)
            visible.Union(OverlayStatus.TransformToAncestor(Backdrop).TransformBounds(new Rect(OverlayStatus.RenderSize)));
        // Room for a message or the job/result card stays reserved under the palette even when empty:
        // near the bottom of the screen the palette would otherwise jump up every time one appears.
        double scale = ToolPicker.ActualWidth > 0 ? picker.Width / ToolPicker.ActualWidth : 1;
        visible.Union(new Rect(picker.Left, picker.Bottom, 1, StatusReserve * scale));

        double requestedX = pointer.X + 10;
        double requestedY = pointer.Y + 12;
        // The side is chosen while the palette opens. A list that grows later only pushes it up as much as it needs.
        if (openedAbove is null || Environment.TickCount64 - openedAt < 600)
            openedAbove = requestedY + picker.Height > Backdrop.ActualHeight - 8;
        if (openedAbove == true)
            requestedY = pointer.Y - picker.Height - 10;

        if (draggedPalettePosition is Point dragged)
        {
            requestedX = dragged.X;
            requestedY = dragged.Y;
        }

        // The panel sits on the right; if it goes off screen there and there's room on the left, it opens on the left.
        bool wantLeft = false;
        if (ToolPanel.IsVisible && ToolPicker.ActualWidth > 0)
        {
            double factor = picker.Width / ToolPicker.ActualWidth;
            double panelWidth = (ToolPanel.Width * CompactPanelScale + PopoverGap) * factor;
            wantLeft = requestedX + picker.Width + panelWidth > Backdrop.ActualWidth - 8 && requestedX - panelWidth >= 8;
        }
        if (wantLeft != panelOnLeft)
        {
            panelOnLeft = wantLeft;
            UpdateLayoutForPanel();
            return; // the next LayoutUpdated recomputes the position with the new columns
        }

        double dx = Fit(requestedX - picker.Left, visible.Left, visible.Right, Backdrop.ActualWidth);
        double dy = Fit(requestedY - picker.Top, visible.Top, visible.Bottom, Backdrop.ActualHeight);
        if (Math.Abs(dx) > .25)
            OverlayPosition.X += dx;
        if (Math.Abs(dy) > .25)
            OverlayPosition.Y += dy;

        static double Fit(double shift, double start, double end, double extent) =>
            Math.Clamp(shift, 8 - start, Math.Max(8 - start, extent - end - 8));
    }

    private const double ClickSlack = 8;
    private Point palettePress;
    private bool paletteMoved;

    private void StartPaletteDrag(object sender, System.Windows.Controls.Primitives.DragStartedEventArgs e)
    {
        palettePress = Mouse.GetPosition(Backdrop);
        paletteDragOffset = palettePress - ToolPicker.TranslatePoint(new Point(), Backdrop);
        paletteMoved = false;
        paletteDragging = true;
        glassRefresh.Interval = GlassDragInterval;
        SweepGlass();
        PrepareWinkLogo(); // ready before the release, so the first wink starts on a smooth frame
    }

    private void MovePaletteDrag(object sender, System.Windows.Controls.Primitives.DragDeltaEventArgs e)
    {
        var pointer = Mouse.GetPosition(Backdrop);
        if (!paletteMoved)
        {
            // The hand shifts a little while clicking: the palette stays still until it is clearly being dragged.
            var shift = pointer - palettePress;
            if (shift.Length < ClickSlack)
                return;
            paletteMoved = true;
            paletteDragOffset += shift; // it starts from where it is, without a jump
        }
        // The window covers one monitor: when the pointer crosses to another one, the palette goes with it.
        var screen = Forms.Screen.FromPoint(Forms.Cursor.Position);
        if (screen.Bounds != currentScreenBounds)
        {
            MovePaletteToScreen(screen);
            pointer = Backdrop.PointFromScreen(new Point(Forms.Cursor.Position.X, Forms.Cursor.Position.Y));
        }
        // Coalesce mouse events before shifting either the content or the lens.
        draggedPalettePosition = pointer - paletteDragOffset;
        RequestGlass();
    }

    private void MovePaletteToScreen(Forms.Screen screen)
    {
        var bounds = screen.Bounds;
        // Taken before the palette gets there, so it isn't in the picture.
        BitmapSource? snapshot = glassEnabled ? OverlayGlass.CaptureDesktop(bounds) : null;
        currentScreenBounds = bounds; // captures of the other monitor still in flight are dropped when they see this
        if (pendingPatch is { } old)
        {
            pendingPatch = null;
            OverlayGlass.Release(old.Shot);
        }
        double before = AppliedPaletteScale;
        ApplyPaletteSize(screen);
        paletteDragOffset *= AppliedPaletteScale / before; // the same spot of the bar stays under the pointer
        var handle = new WindowInteropHelper(this).Handle;
        SetWindowPos(handle, new IntPtr(-1), bounds.X, bounds.Y, bounds.Width, bounds.Height, 0x0010);
        UpdateLayout();
        GlassScene.SetDesktop(snapshot);
        glassFingerprint = 0;
        glassQuietCount = 0;
        if (glassEnabled)
            glassRefresh.Start();
    }

    private void EndPaletteDrag(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
    {
        UpdatePalettePlacement();
        UpdateGlass();
        paletteDragging = false;
        glassMotion = refineGlass = false;
        glassQuietCount = 0;
        glassRefresh.Interval = GlassIdleInterval;
        if (!glassCapturing)
            OverlayGlass.IncludeInCapture(new WindowInteropHelper(this).Handle); // a capture in flight puts it back itself
        GlassScene.Follow(fast: false); // the full glass again at the spot where it was dropped
        GlassScene.CropToSurfaces(GlassCropMargin); // release the full-screen drag scene now that the palette landed
        RequestGlass();
        // a press on the logo that didn't move the palette is a click: Winky winks back
        if (!paletteMoved && !e.Canceled)
            Wink();
    }

    // The winking eye of the Gloss icon opens, looks for a moment and winks again, while the icon
    // pops up on the opening and gives a smaller tilted pop when the wink comes back.
    private readonly GlossIcon.WinkRig logoWink = GlossIcon.WinkRig.Create();
    private (Color Accent, Color Background) logoColors;

    private static EasingDoubleKeyFrame Frame(double value, int ms, IEasingFunction? ease = null) =>
        new(value, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(ms)), ease);

    private static DoubleAnimationUsingKeyFrames Keys(int ms, params EasingDoubleKeyFrame[] keys)
    {
        var animation = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(ms) };
        foreach (var key in keys)
            animation.KeyFrames.Add(key);
        return animation;
    }

    // Resources get frozen: the logo gets its own animatable copy of the icon, once.
    private Image? PrepareWinkLogo()
    {
        if (PaletteTitle.Template?.FindName("PaletteLogo", PaletteTitle) is not Image logo)
            return null;
        if (logo.ReadLocalValue(Image.SourceProperty) == DependencyProperty.UnsetValue)
            logo.Source = GlossIcon.CreateWinking(logoColors.Accent, logoColors.Background, logoWink);
        return logo;
    }

    private void Wink()
    {
        // Also with the animations of Windows off: it is tiny and only answers a click on the logo.
        if (PrepareWinkLogo() is not Image logo)
            return;
        // One continuous motion, no holds: every curve keeps moving until the very end, and the
        // eye changes overlap so there is never a still frame in the middle.
        var sineIn = new SineEase { EasingMode = EasingMode.EaseIn };
        var sineOut = new SineEase { EasingMode = EasingMode.EaseOut };
        var sineInOut = new SineEase { EasingMode = EasingMode.EaseInOut };
        var settle = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = .35 };

        // Relay on one line: the arc folds flat, the open eye unfolds from that same line, then folds
        // back and the arc unfolds again. The two shapes are never visible together.
        logoWink.Arc.BeginAnimation(ScaleTransform.ScaleYProperty, Keys(680,
            Frame(1, 0), Frame(0, 90, sineIn), Frame(0, 400), Frame(1, 580, settle), Frame(1, 680)));
        logoWink.Open.BeginAnimation(ScaleTransform.ScaleYProperty, Keys(680,
            Frame(0, 0), Frame(0, 90), Frame(1.05, 240, sineOut), Frame(1, 300, sineInOut), Frame(0, 400, sineIn), Frame(0, 680)));
        logoWink.Open.BeginAnimation(ScaleTransform.ScaleXProperty, Keys(680,
            Frame(1, 0), Frame(1, 680)));

        // the icon rises and settles in one arc while it swings left and then right like a pendulum
        var scale = new ScaleTransform();
        var tilt = new RotateTransform();
        logo.RenderTransform = new TransformGroup { Children = { scale, tilt } };
        var hop = Keys(760, Frame(1, 0), Frame(1.13, 260, sineOut), Frame(1, 760, sineInOut));
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, hop);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, hop);
        tilt.BeginAnimation(RotateTransform.AngleProperty, Keys(760,
            Frame(0, 0), Frame(-7, 230, sineOut), Frame(5, 500, sineInOut), Frame(0, 760, sineInOut)));
    }

    // The mouse sends far more moves than frames: the glass is recomputed only once per frame,
    // right before rendering, so it stays aligned with the palette without piling up work.
    private bool glassQueued, paletteDragging;

    internal void RequestGlass()
    {
        if (glassQueued)
            return;
        glassQueued = true;
        CompositionTarget.Rendering += GlassFrame;
    }

    private void GlassFrame(object? sender, EventArgs e)
    {
        CompositionTarget.Rendering -= GlassFrame;
        glassQueued = false;
        if (!IsVisible) return;
        UpdatePalettePlacement();
        UpdateGlass();
    }

    internal event Action? SettingsRequested;
    // Update icon: always in the palette bar. Click to check; a dot means a new version, click to download it;
    // once downloaded the icon fills and the note asks before installing.
    internal event Action? UpdateClicked;
    internal event Action? UpdateInstallRequested;
    private UpdateStage updateStage;
    private Version? updateVersion;
    private double updateProgress;
    private bool updateNoteOpen;
    private bool updateNoteAnnounced; // opened by itself, not by a click: it stays longer
    private System.Windows.Threading.DispatcherTimer? updateNoteTimer;

    internal void ShowUpdate(UpdateStage stage, Version version, double progress)
    {
        bool changed = stage != updateStage;
        bool pop = changed && stage is (UpdateStage.Available or UpdateStage.Ready);
        if (changed)
            updateNoteAnnounced = false;
        updateStage = stage;
        updateVersion = version;
        updateProgress = progress;

        bool ready = stage == UpdateStage.Ready;
        UpdateFill.Visibility = ready ? Visibility.Visible : Visibility.Collapsed;
        UpdateRing.Visibility = ready ? Visibility.Collapsed : Visibility.Visible;
        UpdateArrow.SetResourceReference(Shape.StrokeProperty, ready ? "AccentInk" : "WheelInk");
        bool available = stage == UpdateStage.Available;
        UpdateDot.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        UpdateRing.SetResourceReference(Shape.StrokeProperty, available ? "UpdateMark" : "WheelInk");
        UpdateRing.Opacity = available ? 1 : 0.55;
        bool busy = stage is UpdateStage.Checking or UpdateStage.Downloading;
        UpdateArc.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        UpdateArc.Data = ArcGeometry(stage == UpdateStage.Checking ? 0.28 : Math.Max(0.02, progress));
        if (changed)
        {
            UpdateArcSpin.BeginAnimation(RotateTransform.AngleProperty,
                stage == UpdateStage.Checking && SystemParameters.ClientAreaAnimation
                    ? new DoubleAnimation(0, 360, TimeSpan.FromSeconds(0.9)) { RepeatBehavior = RepeatBehavior.Forever }
                    : null);
        }

        string tip = stage switch
        {
            UpdateStage.Checking => "Checking for updates…",
            UpdateStage.Available => $"Winky {version} is available: click to download it",
            UpdateStage.Downloading => $"Downloading Winky {version} · {progress:0%}",
            UpdateStage.Ready => $"Winky {version} is downloaded: click to install it",
            _ => $"Winky {version} · Check for updates",
        };
        UpdateButton.ToolTip = tip;
        AutomationProperties.SetName(UpdateButton, tip);

        (string title, string detail) = stage switch
        {
            UpdateStage.Checking => ("Checking for updates…", $"You have Winky {version}."),
            UpdateStage.UpToDate => ("You're up to date", $"Winky {version} is the latest version."),
            UpdateStage.Failed => ("Couldn't check for updates", "Check your connection and try again."),
            UpdateStage.Available => ($"Winky {version} is available", $"You have {Updater.Current}. Download it now, install when you want."),
            UpdateStage.Downloading => ($"Downloading Winky {version}", $"{progress:0%} · You can keep working."),
            UpdateStage.Ready => ($"Winky {version} is ready", "Install now? Winky restarts in a few seconds. Shortcut and styles stay."),
            _ => ("", ""),
        };
        UpdateNoteTitle.Text = title;
        UpdateNoteDetail.Text = detail;
        UpdateNoteTrack.Visibility = stage == UpdateStage.Downloading ? Visibility.Visible : Visibility.Collapsed;
        UpdateNoteBarScale.ScaleX = progress;
        UpdateNoteActions.Visibility = stage is UpdateStage.Available or UpdateStage.Ready ? Visibility.Visible : Visibility.Collapsed;
        UpdateNotePrimary.Content = ready ? "Install now" : "Download";
        // A finished download is worth telling even if the popup was closed meanwhile.
        if (changed && ready)
            updateNoteOpen = true;
        bool opening = SetUpdateNoteVisible(updateNoteOpen && stage != UpdateStage.None);
        if (changed || opening)
            RestartUpdateNoteTimer();

        if (pop && SystemParameters.ClientAreaAnimation)
        {
            var bounce = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(520) };
            bounce.KeyFrames.Add(new EasingDoubleKeyFrame(0.4, KeyTime.FromPercent(0)));
            bounce.KeyFrames.Add(new EasingDoubleKeyFrame(1.18, KeyTime.FromPercent(0.55), new CubicEase { EasingMode = EasingMode.EaseOut }));
            bounce.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromPercent(1), new CubicEase { EasingMode = EasingMode.EaseInOut }));
            UpdateBadgeScale.BeginAnimation(ScaleTransform.ScaleXProperty, bounce);
            UpdateBadgeScale.BeginAnimation(ScaleTransform.ScaleYProperty, bounce);
        }
    }

    // A new version was found: the popup opens by itself (App does this once per version).
    internal void AnnounceUpdate()
    {
        updateNoteOpen = updateNoteAnnounced = true;
        RefreshUpdate();
        RestartUpdateNoteTimer();
    }

    // A one-off message in the update popup (for example a failed download).
    internal void ShowUpdateNote(string title, string detail)
    {
        updateNoteOpen = true;
        UpdateNoteTitle.Text = title;
        UpdateNoteDetail.Text = detail;
        SetUpdateNoteVisible(true);
        RestartUpdateNoteTimer();
    }

    // The popup floats above the palette, pointing at the icon; true when it has just opened.
    private bool SetUpdateNoteVisible(bool show)
    {
        bool shown = UpdateNote.Visibility == Visibility.Visible;
        if (show == shown)
            return false;
        if (!show)
        {
            updateNoteTimer?.Stop();
            UpdateNote.Visibility = Visibility.Collapsed;
            GlassScene.SetBubble(default);
            return false;
        }
        UpdateNote.Visibility = Visibility.Visible;
        // Measure once with Canvas's natural constraint so PlaceUpdateNote never invalidates layout inside LayoutUpdated.
        UpdateNote.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        PlaceUpdateNote();
        if (SystemParameters.ClientAreaAnimation)
        {
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var grow = new DoubleAnimation(0.9, 1, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease };
            UpdateNoteScale.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
            UpdateNoteScale.BeginAnimation(ScaleTransform.ScaleYProperty, grow);
            UpdateNote.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)));
        }
        return true;
    }

    // Above the palette, so it never covers the files or the tools. With no room above it goes beside the palette,
    // and only as a last resort over it: then it is solid, or its text would mix with the one underneath.
    private enum NotePlace { None, Above, Right, Left, Over }
    private NotePlace updateNotePlace;

    private void PlaceUpdateNote()
    {
        if (UpdateNote.Visibility != Visibility.Visible || !UpdateButton.IsVisible || UpdateLayer.ActualWidth == 0)
            return;
        // Right edge lined up with the palette, arrow tip resting on the palette's top edge.
        var iconTop = UpdateButton.TranslatePoint(new Point(UpdateButton.ActualWidth / 2, 0), UpdateLayer);
        var iconBottom = UpdateButton.TranslatePoint(new Point(UpdateButton.ActualWidth / 2, UpdateButton.ActualHeight), UpdateLayer);
        var face = PaletteFace.IsVisible ? PaletteFace.TranslatePoint(new Point(PaletteFace.ActualWidth, 0), UpdateLayer) : new Point(iconTop.X + 30, iconTop.Y);
        double width = UpdateNote.ActualWidth > 0 ? UpdateNote.ActualWidth : UpdateNote.Width;
        double height = UpdateNote.ActualHeight > 0 ? UpdateNote.ActualHeight : UpdateNote.DesiredSize.Height;
        if (height <= 0)
            return;
        double left = Math.Max(8, Math.Min(UpdateLayer.ActualWidth - width - 8, face.X - width));
        double faceLeft = PaletteFace.IsVisible ? PaletteFace.TranslatePoint(new Point(), UpdateLayer).X : face.X - 60;
        const double Gap = 9;
        bool panelOpen = ToolPanel.IsVisible;
        var place = face.Y - 8 - height >= 8 ? NotePlace.Above
            : face.X + Gap + width <= UpdateLayer.ActualWidth - 8 && !(panelOpen && !panelOnLeft) ? NotePlace.Right
            : faceLeft - Gap - width >= 8 && !(panelOpen && panelOnLeft) ? NotePlace.Left
            : NotePlace.Over;
        double iconY = (iconTop.Y + iconBottom.Y) / 2;
        double top = place switch
        {
            NotePlace.Above => face.Y - 8 - height,
            NotePlace.Over => iconBottom.Y + 7,
            _ => Math.Max(8, Math.Min(UpdateLayer.ActualHeight - height - 8, iconY - 26)),
        };
        if (place == NotePlace.Right)
            left = face.X + Gap;
        else if (place == NotePlace.Left)
            left = faceLeft - Gap - width;
        if (Math.Abs(Canvas.GetLeft(UpdateNote) - left) > 0.25 || double.IsNaN(Canvas.GetLeft(UpdateNote)))
            Canvas.SetLeft(UpdateNote, left);
        if (Math.Abs(Canvas.GetTop(UpdateNote) - top) > 0.25 || double.IsNaN(Canvas.GetTop(UpdateNote)))
            Canvas.SetTop(UpdateNote, top);
        double side = Math.Max(12, left + width - iconTop.X - 8);
        double pointY = Math.Max(12, Math.Min(height - 28, iconY - top - 8));
        var arrow = place switch
        {
            NotePlace.Above => new Thickness(0, 0, side, -7),
            NotePlace.Over => new Thickness(0, -7, side, 0),
            NotePlace.Right => new Thickness(-7, pointY, 0, 0),
            _ => new Thickness(0, pointY, -7, 0),
        };
        if (UpdateNoteArrow.Margin != arrow)
            UpdateNoteArrow.Margin = arrow;
        if (updateNotePlace != place)
        {
            updateNotePlace = place;
            UpdateNoteArrow.VerticalAlignment = place == NotePlace.Above ? VerticalAlignment.Bottom : VerticalAlignment.Top;
            UpdateNoteArrow.HorizontalAlignment = place == NotePlace.Right ? HorizontalAlignment.Left : HorizontalAlignment.Right;
            UpdateNoteArrow.Data = Geometry.Parse(place switch
            {
                NotePlace.Above => "M 0,0 L 8,8 L 16,0 Z",
                NotePlace.Over => "M 0,8 L 8,0 L 16,8 Z",
                NotePlace.Right => "M 8,0 L 0,8 L 8,16 Z",
                _ => "M 0,0 L 8,8 L 0,16 Z",
            });
            UpdateNote.RenderTransformOrigin = place switch
            {
                NotePlace.Above => new Point(0.88, 1),
                NotePlace.Over => new Point(0.88, 0),
                NotePlace.Right => new Point(0, 0.25),
                _ => new Point(1, 0.25),
            };
            UpdateNoteBody.SetResourceReference(Border.BorderBrushProperty, place == NotePlace.Over ? "WheelBorder" : "GlassEdge");
            if (place == NotePlace.Over)
                GlassScene.SetBubble(default);
            AdaptTint();
        }
        // glass behind the bubble, like the palette (final place, without the opening scale)
        if (glassEnabled && place != NotePlace.Over)
        {
            // The layer grows with the palette size: the glass of the buttons has to grow with it.
            var bounds = UpdateLayer.TransformToAncestor(Backdrop).TransformBounds(new Rect(left, top, width, height));
            double zoom = bounds.Width / width;
            GlassScene.SetBubble(new OverlayGlass.Surface(bounds, 13 * cornerScale * zoom)
                { Buttons = GlassButtons(UpdateNoteBody, zoom, 3) });
        }
    }

    // The popup closes by itself after a few seconds (not while checking, and not while the pointer is on it).
    private void RestartUpdateNoteTimer()
    {
        if (updateNoteTimer is null)
        {
            updateNoteTimer = new System.Windows.Threading.DispatcherTimer();
            updateNoteTimer.Tick += CloseUpdateNote;
        }
        updateNoteTimer.Stop();
        if (UpdateNote.Visibility != Visibility.Visible || updateStage == UpdateStage.Checking)
            return;
        updateNoteTimer.Interval = TimeSpan.FromSeconds(updateNoteAnnounced ? 12 : updateStage == UpdateStage.Ready ? 8 : 5);
        updateNoteTimer.Start();
    }

    private static Geometry ArcGeometry(double share)
    {
        // Same centre line as UpdateRing (18 px box, 0.6 margin, 1.25 stroke), so the arc sits on the ring.
        const double c = 9, r = 7.8;
        double angle = Math.Min(share, 0.999) * 2 * Math.PI;
        var end = new Point(c + r * Math.Sin(angle), c - r * Math.Cos(angle));
        var figure = new PathFigure { StartPoint = new Point(c, c - r) };
        figure.Segments.Add(new ArcSegment(end, new Size(r, r), 0, angle > Math.PI, SweepDirection.Clockwise, true));
        return new PathGeometry(new[] { figure });
    }

    private void ClickUpdate(object sender, RoutedEventArgs e)
    {
        // Downloaded: the click opens (or closes) the question, it never installs by itself.
        if (updateStage == UpdateStage.Ready)
        {
            updateNoteOpen = UpdateNote.Visibility != Visibility.Visible;
            RefreshUpdate();
            return;
        }
        updateNoteOpen = true;
        UpdateClicked?.Invoke();
        RefreshUpdate();
    }

    private void ConfirmUpdateNote(object sender, RoutedEventArgs e)
    {
        if (updateStage == UpdateStage.Ready)
        {
            updateNoteOpen = false;
            RefreshUpdate();
            UpdateInstallRequested?.Invoke();
        }
        else
            UpdateClicked?.Invoke();
    }

    private void DismissUpdateNote(object sender, RoutedEventArgs e)
    {
        updateNoteOpen = false;
        RefreshUpdate();
    }

    private void CloseUpdateNote(object? sender, EventArgs e)
    {
        updateNoteTimer?.Stop();
        if (UpdateNote.IsMouseOver || UpdateNote.IsKeyboardFocusWithin)
        {
            updateNoteTimer?.Start();
            return;
        }
        updateNoteOpen = false;
        RefreshUpdate();
    }

    private void RefreshUpdate() => ShowUpdate(updateStage, updateVersion ?? Updater.Current, updateProgress);

    // First-run tour (Tutorial.cs): only the signals and anchor points live here.
    internal event Action<TutorialMoment>? TutorialMoment;
    internal Canvas CoachHost => CoachLayer;
    internal Rect? PaletteBounds()
    {
        if (!IsVisible || !ToolPicker.IsArrangeValid || ToolPicker.ActualWidth == 0)
            return null;
        var bounds = ToolPicker.TransformToAncestor(Backdrop).TransformBounds(new Rect(ToolPicker.RenderSize));
        if (ToolPanel.IsVisible && ToolPanel.IsArrangeValid)
            bounds.Union(ToolPanel.TransformToAncestor(Backdrop).TransformBounds(new Rect(ToolPanel.RenderSize)));
        return bounds;
    }
    internal Size BackdropSize => new(Backdrop.ActualWidth, Backdrop.ActualHeight);
    internal bool HasFiles => mediaFiles.Count > 0;
    internal void AddFiles(string[] files) => SetFiles(files);

    private void OpenPaletteSettings(object sender, RoutedEventArgs e) => SettingsRequested?.Invoke();

    private void ClosePalette(object sender, RoutedEventArgs e) => Hide();

    // Repeating the same message (a second click on a disabled tool) shows it again instead of doing nothing.
    private void Say(string text)
    {
        if (Hint.Text == text)
            Hint.Text = DefaultHint;
        Hint.Text = text;
    }

    private void UpdateHintVisibility() =>
        Hint.Visibility = compact && Hint.Text == DefaultHint ? Visibility.Collapsed : Visibility.Visible;

    [DllImport("user32.dll")] private static extern int GetWindowLongW(IntPtr window, int index);
    [DllImport("user32.dll")] private static extern int SetWindowLongW(IntPtr window, int index, int value);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool SetPropW(IntPtr window, string name, IntPtr value);

    internal void ImportPointerTarget(PointerImage? hit)
    {
        if (converting || copyingOutput || browserImport != null) return;
        if (hit?.Link is string link) SetDownloadLink(link);
        else if (hit?.File is string file) AddFiles(new[] { file });
        else if (hit?.Bitmap is BitmapSource image) ImportPointerImage(image);
        else if (CoachLayer.Children.Count == 0) Say($"No link, file or image found. Press {(appliedTheme ?? WheelTheme.Default).EffectiveScreenshot} to select an area.");
    }

    private void ImportPointerImage(BitmapSource image)
    {
        if (!converting && !copyingOutput && browserImport == null)
            ImportBrowserPhoto(new BrowserPhotoImport(null, image));
    }

    public Overlay()
    {
        InitializeComponent();
        pickOutputFolder = AskOutputFolder;
        SourceInitialized += (_, _) =>
        {
            var handle = new WindowInteropHelper(this).Handle;
            // WS_EX_TOOLWINDOW excludes the palette from Alt+Tab. Keep the notification icon.
            SetWindowLongW(handle, -20, (GetWindowLongW(handle, -20) | 0x80) & ~0x40000);
            // The window covers the whole monitor, but it isn't a full-screen app: without this Windows takes it for
            // one over a maximized window and keeps an auto-hidden taskbar from coming up.
            SetPropW(handle, "NonRudeHWND", new IntPtr(1));
        };
        Deactivated += (_, _) =>
        {
            if (!inDialog && appliedTheme?.HideOnBlur == true && IsVisible && IsWindowEnabled(new WindowInteropHelper(this).Handle))
                Hide();
        };
        SpeechFeedback.Attach(this, () => appliedTheme?.Speak == true);
        var textDescriptor = System.ComponentModel.DependencyPropertyDescriptor.FromProperty(TextBlock.TextProperty, typeof(TextBlock));
        var liveHandlers = new List<(TextBlock Label, EventHandler Handler)>(4);
        foreach (var label in new[] { Hint, JobTitle, ResultDetail })
        {
            AutomationProperties.SetLiveSetting(label, System.Windows.Automation.AutomationLiveSetting.Polite);
            EventHandler handler = (_, _) =>
            {
                if (!IsVisible || string.IsNullOrWhiteSpace(label.Text) || label.Text == DefaultHint) return;
                if (appliedTheme?.Speak == true) SpeechFeedback.Say(label.Text);
                System.Windows.Automation.Peers.UIElementAutomationPeer.FromElement(label)?.RaiseAutomationEvent(
                    System.Windows.Automation.Peers.AutomationEvents.LiveRegionChanged);
            };
            textDescriptor.AddValueChanged(label, handler);
            liveHandlers.Add((label, handler));
        }
        ToolPicker.SizeChanged += (_, _) => SyncPanelHeight();
        GlassScene.Refracted += AdaptTint;
        LayoutUpdated += (_, _) =>
        {
            if (paletteDragging && glassQueued) return;
            UpdatePalettePlacement();
            UpdateGlass();
            PlaceUpdateNote();
        };
        UpdateLayoutForPanel();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible && !sessionStarted)
            {
                sessionStarted = true;
                ResetWheel();
            }
            else if (IsVisible && statusSeen)
                ClearFinishedStatus();
            // What was on screen has been seen; a job that ends while hidden keeps its card for the next opening.
            statusSeen = !IsVisible;
            if (!IsVisible)
            {
                if (paletteDragging && !glassCapturing)
                    OverlayGlass.IncludeInCapture(new WindowInteropHelper(this).Handle);
                EndAreaSelection();
                browserImport?.Cancel();
                glassRefresh.Stop();
                updateNoteTimer?.Stop();
                hintTimeout.Stop();
                UpdateArcSpin.BeginAnimation(RotateTransform.AngleProperty, null);
                ProgressSpin.BeginAnimation(RotateTransform.AngleProperty, null);
                GlassScene.SetDesktop(null);
                OverlayGlass.ReleaseCaptureResources();
                OverlayGlass.ReleasePool();
                ScreenBehind.ReleaseSoon();
                // Shrink the hidden layered window to 1x1 so DWM/WPF releases its full-screen backbuffer (8 MB @ 1080p, 35 MB @ 4K)
                // while keeping Overlay warm in memory for instant (~30 ms) reopening.
                var hiddenHandle = new WindowInteropHelper(this).Handle;
                if (hiddenHandle != IntPtr.Zero)
                    SetWindowPos(hiddenHandle, IntPtr.Zero, 0, 0, 1, 1, 0x0002 | 0x0004 | 0x0010);
                openingPointer = null;
                draggedPalettePosition = null;
                paletteDragging = false;
                StopSizeEstimate();
                if (!converting)
                {
                    backgroundWarmup?.Cancel();
                    upscaleWarmup?.Cancel();
                }
                ResetAura();
                RefreshToolHighlight();
                // Release the file handle on any local video so Windows Explorer can move/rename/delete it while hidden.
                if (videoPreview?.Source is not null)
                {
                    videoPreview.Close();
                    videoPreview.Source = null;
                }
            }
            else
            {
                if (updateStage == UpdateStage.Checking && SystemParameters.ClientAreaAnimation)
                    UpdateArcSpin.BeginAnimation(RotateTransform.AngleProperty,
                        new DoubleAnimation(0, 360, TimeSpan.FromSeconds(0.9)) { RepeatBehavior = RepeatBehavior.Forever });
                if (converting && Animated)
                    ProgressSpin.BeginAnimation(RotateTransform.AngleProperty,
                        new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(900)) { RepeatBehavior = RepeatBehavior.Forever });
                if (UpdateNote.Visibility == Visibility.Visible)
                    RestartUpdateNoteTimer();
                if (previewSource is { IsFile: true } videoUri &&
                    VideoExtensions.Contains(System.IO.Path.GetExtension(videoUri.LocalPath)))
                {
                    var player = EnsureVideoPreview();
                    player.Source = videoUri;
                    if (!previewPaused)
                        player.Play();
                }
            }
            TutorialMoment?.Invoke(IsVisible ? Winky.TutorialMoment.Shown : Winky.TutorialMoment.Hidden);
        };
        ToolPanel.IsVisibleChanged += (_, _) =>
        {
            SetAuraOpacity();
            RefreshImageSetup();
            if (ToolPanel.IsVisible)
                UpdateSizeEstimate();
            UpdateLayoutForPanel();
            RefreshToolHighlight();
        };
        for (int index = 0; index < tools.Length; index++)
        {
            AddTool(index, isPalette: false);
            AddTool(index, isPalette: true);
        }
        ApplyLayout(usePalette: true);
        glassRefresh.Tick += (_, _) => RefreshGlass();
        hintTimeout.Tick += (_, _) =>
        {
            hintTimeout.Stop();
            if (HintCard.IsMouseOver)
                return; // reading it: it leaves when the pointer does
            Hint.Text = DefaultHint;
        };
        HintCard.MouseLeave += (_, _) =>
        {
            if (compact && Hint.Text != DefaultHint && !hintTimeout.IsEnabled)
                hintTimeout.Start();
        };
        copyReset.Tick += (_, _) =>
        {
            copyReset.Stop();
            CopyButton.Content = "Copy";
        };
        // Each new message under the palette fades in briefly, so you notice it changed.
        EventHandler hintHandler = (_, _) =>
        {
            UpdateHintVisibility();
            hintTimeout.Stop();
            if (compact && Hint.Text != DefaultHint)
                hintTimeout.Start();
            if (Animated && IsVisible)
                Hint.BeginAnimation(OpacityProperty, new DoubleAnimation(0.25, 1, TimeSpan.FromMilliseconds(180)));
        };
        textDescriptor.AddValueChanged(Hint, hintHandler);
        liveHandlers.Add((Hint, hintHandler));
        // Unsubscribe static DependencyPropertyDescriptor listeners and release resources so a closed idle Overlay can be GC'd.
        Closed += (_, _) =>
        {
            foreach (var (label, handler) in liveHandlers)
                textDescriptor.RemoveValueChanged(label, handler);
            liveHandlers.Clear();
            CompositionTarget.Rendering -= GlassFrame;
            glassQueued = false;
            glassRefresh.Stop();
            hintTimeout.Stop();
            copyReset.Stop();
            updateNoteTimer?.Stop();
            GlassScene.Refracted -= AdaptTint;
            GlassScene.SetDesktop(null);
            OverlayGlass.ReleaseCaptureResources();
            OverlayGlass.ReleasePool();
            OverlayGlass.LiveButtons.RemoveWhere(control => Window.GetWindow(control) == this);
            previewThumbs.Clear();
        };
    }

    // Lightweight state preserved across idle Overlay disposal so "Last result" in the tray stays intact.
    internal sealed record IdleState(string? RecentFile, bool RecentTemporary, string? RecentSource, PhotoshopTransfer? RecentPhotoshop, bool RecentUpscaled)
    {
        internal bool HasRecentResult => RecentFile is not null && (File.Exists(RecentFile) || Directory.Exists(RecentFile));
    }

    internal bool CanDisposeWhenIdle => !IsVisible && !Working && mediaFiles.Count == 0
        && string.IsNullOrWhiteSpace(DownloadAddress.Text) && statusSeen;

    internal IdleState? CaptureIdleState() => recentResult is { } r
        ? new IdleState(r.File, r.Temporary, r.Source, r.Photoshop, r.Upscaled) : null;

    internal void RestoreIdleState(IdleState? state)
    {
        if (state is null || state.RecentFile is null)
            return;
        recentResult = new RecentResult(state.RecentFile, state.RecentTemporary, state.RecentSource, state.RecentPhotoshop, state.RecentUpscaled);
    }

    // Palette size: chosen in Settings, or Auto (0) from the monitor. On a small screen with many pixels
    // (a 13–15" laptop) Windows' own scaling still leaves the palette physically smaller than on a desktop
    // monitor, so Auto grows it by how dense the screen is in Windows units per real inch.
    internal double PaletteSize { get; set; }
    internal double AppliedPaletteScale { get; private set; } = 1;

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateDC(string driver, string device, string? output, IntPtr data);
    [DllImport("gdi32.dll")]
    private static extern int GetDeviceCaps(IntPtr dc, int index);
    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr dc);

    internal static double AutoPaletteScale(Forms.Screen screen, double dpiScale)
    {
        double widthMm = 0;
        var dc = CreateDC("DISPLAY", screen.DeviceName, null, IntPtr.Zero);
        if (dc != IntPtr.Zero)
        {
            widthMm = GetDeviceCaps(dc, 4); // HORZSIZE, from the monitor's EDID
            DeleteDC(dc);
        }
        if (widthMm < 150 || widthMm > 2000) // unknown or nonsense (projectors, some TVs): keep 100%
            return 1;
        double unitsPerInch = screen.Bounds.Width / dpiScale / (widthMm / 25.4);
        // 96 units per inch is the size Windows designs for (a 24" 1080p monitor is ~92); laptops are seen a bit closer,
        // so only part of the difference is made up.
        return Math.Round(Math.Clamp(1 + (unitsPerInch / 96 - 1) * 0.7, 1, 1.4), 2);
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(System.Drawing.Point point, uint flags);
    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint dpiX, out uint dpiY);

    // The scale of the monitor the palette opens on, not of the one the window was on before.
    private double DpiScaleOf(Forms.Screen screen)
    {
        var center = new System.Drawing.Point(screen.Bounds.X + screen.Bounds.Width / 2, screen.Bounds.Y + screen.Bounds.Height / 2);
        try
        {
            if (GetDpiForMonitor(MonitorFromPoint(center, 2), 0, out uint dpiX, out _) == 0 && dpiX > 0)
                return dpiX / 96.0;
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
        return VisualTreeHelper.GetDpi(this).DpiScaleX;
    }

    private void ApplyPaletteSize(Forms.Screen screen)
    {
        double dpi = DpiScaleOf(screen);
        double scale = PaletteSize > 0 ? PaletteSize : AutoPaletteScale(screen, dpi);
        if (appliedTheme?.LargeText == true) scale = Math.Max(scale, 1.3);
        AppliedPaletteScale = scale;
        Transform transform = compact && scale != 1 ? new ScaleTransform(scale, scale) : Transform.Identity;
        Wheel.LayoutTransform = transform;
        UpdateLayer.LayoutTransform = transform;
    }

    public void OpenOnPointerMonitor()
    {
        var cursor = Forms.Cursor.Position;
        var screen = Forms.Screen.FromPoint(cursor);
        var bounds = screen.Bounds;
        var handle = new WindowInteropHelper(this).EnsureHandle();
        bool monitorChanged = IsVisible && bounds != currentScreenBounds;
        if (!IsVisible || monitorChanged)
        {
            currentScreenBounds = bounds;
            draggedPalettePosition = null;
            ApplyPaletteSize(screen);
            openingPointer = new Point(cursor.X, cursor.Y);
            openedAbove = null;
            openedAt = Environment.TickCount64;
            UpdateLayoutForPanel();
            if (monitorChanged)
                SetWindowPos(handle, new IntPtr(-1), bounds.X, bounds.Y, bounds.Width, bounds.Height, 0x0010);
            if (!glassEnabled)
                GlassScene.SetDesktop(null);
            else if (IsVisible)
                GlassScene.SetDesktop(OverlayGlass.CaptureBehind(handle, bounds, out _));
            else if (bounds.Width <= 4096 && bounds.Height <= 4096)
            {
                // Capture only the local screen area around where the palette will appear (6-14x smaller than full monitor).
                var crop = InitialGlassCrop(screen, cursor);
                GlassScene.SetRawScene(OverlayGlass.CaptureDesktopRaw(crop), crop.X - bounds.X, crop.Y - bounds.Y);
            }
            else
                GlassScene.SetRawScene(OverlayGlass.CaptureDesktopRaw(bounds));
            glassMotion = refineGlass = false;
            glassFingerprint = 0;
            glassQuietCount = 0;
            glassRefresh.Interval = GlassIdleInterval;
            if (glassEnabled)
                glassRefresh.Start();
        }
        SetWindowPos(handle, new IntPtr(-1), bounds.X, bounds.Y, bounds.Width, bounds.Height, 0x0010);
        if (!IsVisible)
        {
            Show();
            AnimateOpening();
        }
        SetWindowPos(handle, new IntPtr(-1), bounds.X, bounds.Y, bounds.Width, bounds.Height, 0x0010);
        UpdatePalettePlacement();
        UpdateGlass();
        Activate();
        if (FocusManager.GetFocusedElement(this) is UIElement { IsVisible: true, IsEnabled: true } previous)
            previous.Focus();
        else
            (compact ? CompactSource : Hub).Focus();
    }

    private System.Drawing.Rectangle InitialGlassCrop(Forms.Screen screen, System.Drawing.Point cursor)
    {
        var bounds = screen.Bounds;
        double dpi = DpiScaleOf(screen);
        double pScale = AppliedPaletteScale * dpi;
        int halo = (int)Math.Ceiling(GlassCropMargin * dpi);
        int palW = (int)Math.Ceiling(PaletteWidth * pScale);
        int palH = (int)Math.Ceiling(420 * pScale);
        bool above = (cursor.Y - bounds.Y) + (int)Math.Ceiling(12 * dpi) + palH > bounds.Height - (int)Math.Ceiling(8 * dpi);
        int x0 = bounds.X + ((Math.Clamp(cursor.X - halo, bounds.X, Math.Max(bounds.X, bounds.Right - palW - 2 * halo)) - bounds.X) & ~3);
        int x1 = Math.Min(bounds.Right, Math.Max(cursor.X + palW + halo + (int)Math.Ceiling(40 * pScale), x0 + palW + 2 * halo));
        int y0Raw = above
            ? Math.Max(bounds.Y, cursor.Y - palH - halo - (int)Math.Ceiling(100 * pScale))
            : Math.Max(bounds.Y, cursor.Y - halo - (int)Math.Ceiling(40 * pScale));
        int y0 = bounds.Y + ((y0Raw - bounds.Y) & ~3);
        int y1 = above
            ? Math.Min(bounds.Bottom, cursor.Y + halo + (int)Math.Ceiling(140 * pScale))
            : Math.Min(bounds.Bottom, cursor.Y + palH + halo + (int)Math.Ceiling(140 * pScale));
        return System.Drawing.Rectangle.FromLTRB(Math.Max(bounds.X, x0), y0, Math.Max(bounds.X + 1, x1), Math.Max(y0 + 1, y1));
    }

    private void AnimateOpening()
    {
        if (!Animated)
            return;
        if (compact)
        {
            FadeIn(Backdrop, 0.3, 170);
            if (glassEnabled)
            {
                var glint = new DoubleAnimationUsingKeyFrames { FillBehavior = FillBehavior.Stop };
                glint.KeyFrames.Add(new LinearDoubleKeyFrame(0.65, TimeSpan.FromMilliseconds(65)));
                glint.KeyFrames.Add(new EasingDoubleKeyFrame(0, TimeSpan.FromMilliseconds(260), SoftEase));
                PaletteGlint.BeginAnimation(OpacityProperty, glint);
                PaletteGlintScale.BeginAnimation(ScaleTransform.ScaleXProperty,
                    new DoubleAnimation(0.25, 1, TimeSpan.FromMilliseconds(260)) { EasingFunction = SoftEase, FillBehavior = FillBehavior.Stop });
            }
            return;
        }
        var duration = TimeSpan.FromMilliseconds(185);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        Wheel.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, duration) { EasingFunction = ease });
        if (!glassEnabled)
        {
            WheelScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.91, 1, duration) { EasingFunction = ease });
            WheelScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.91, 1, duration) { EasingFunction = ease });
        }
        PlayAuraRipple(glassEnabled ? 0.18 : 0.36);
    }

    private static Point Polar(double radius, double angle)
    {
        double radians = angle * Math.PI / 180;
        return new Point(Center + radius * Math.Cos(radians), Center + radius * Math.Sin(radians));
    }

    internal static int SectorCount => tools.Length;
    private static double SectorAngle => 360.0 / SectorCount;

    internal static Geometry Slice(int index)
    {
        double start = -90 + index * SectorAngle;
        double end = start + SectorAngle;
        var shape = new StreamGeometry();
        using (var drawing = shape.Open())
        {
            drawing.BeginFigure(Polar(OuterRadius, start), true, true);
            drawing.ArcTo(Polar(OuterRadius, end), new Size(OuterRadius, OuterRadius), 0, false, SweepDirection.Clockwise, true, false);
            drawing.LineTo(Polar(InnerRadius, end), true, false);
            drawing.ArcTo(Polar(InnerRadius, start), new Size(InnerRadius, InnerRadius), 0, false, SweepDirection.Counterclockwise, true, false);
        }
        shape.Freeze();
        return shape;
    }

    private void AddTool(int index, bool isPalette)
    {
        var tool = tools[index];
        var button = new Button
        {
            Style = (Style)FindResource(isPalette ? "PaletteTool" : "Sector"),
            Tag = isPalette ? null : Slice(index)
        };
        AutomationProperties.SetName(button, tool.Label);
        button.Cursor = Cursors.Hand;
        var icon = new System.Windows.Shapes.Path
        {
            Width = isPalette ? 15 : 35, Height = isPalette ? 15 : 35, Stretch = Stretch.Uniform,
            Data = Geometry.Parse(tool.Icon), StrokeThickness = 1.8
        };
        icon.SetBinding(Shape.StrokeProperty, new System.Windows.Data.Binding(nameof(Button.Foreground)) { Source = button });
        var label = new TextBlock { Text = tool.Label, VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = isPalette ? TextTrimming.CharacterEllipsis : TextTrimming.None };
        toolLabels[isPalette ? 1 : 0, index] = label;

        if (isPalette)
        {
            var row = new DockPanel();
            // Logo, file and tool icons start 10 from the left edge, like the X and the bins end 10 from the right.
            icon.Margin = new Thickness(0, 0, 11, 0);
            row.Children.Add(icon);
            row.Children.Add(label);
            var nudge = new TranslateTransform();
            icon.RenderTransform = nudge;
            button.MouseEnter += (_, _) => SetIconPosition(3, 110);
            button.MouseLeave += (_, _) => SetIconPosition(0, 145);

            void SetIconPosition(double target, int milliseconds)
            {
                double current = nudge.X;
                nudge.X = target;
                nudge.BeginAnimation(TranslateTransform.XProperty, Animated
                    ? new DoubleAnimation(current, target, TimeSpan.FromMilliseconds(milliseconds))
                        { EasingFunction = SoftEase, FillBehavior = FillBehavior.Stop }
                    : null);
            }
            button.Content = row;
            PaletteTools.Children.Add(button);
            paletteButtons.Add(button);
        }
        else
        {
            label.Margin = new Thickness(0, 10, 0, 0);
            label.FontSize = 18;
            label.FontWeight = FontWeights.SemiBold;
            label.TextAlignment = TextAlignment.Center;
            label.TextWrapping = TextWrapping.Wrap;
            var group = new StackPanel { Width = 158 };
            group.Children.Add(icon);
            group.Children.Add(label);
            var location = Polar(213, -90 + (index + 0.5) * SectorAngle);
            Canvas.SetLeft(group, location.X - group.Width / 2);
            Canvas.SetTop(group, location.Y - 35);
            var content = new Canvas();
            content.Children.Add(group);
            button.Content = content;
            Sectors.Children.Add(button);
            wheelButtons.Add(button);
            button.MouseEnter += (_, _) => RefreshToolHighlight();
            button.MouseLeave += (_, _) => RefreshToolHighlight();
            button.IsKeyboardFocusedChanged += (_, _) => RefreshToolHighlight();
        }
        button.Click += (_, _) => OpenTool(index);
    }

    private void OpenTool(int index)
    {
        if (index != DownloadTool && !converting && mediaFiles.Count > 0)
        {
            if (checkedFiles.Count == 0)
            {
                ClosePanel();
                Say("Select at least one file.");
                if (mediaFiles.Count == 1)
                    InputReadyBadge.Focus();
                else
                    previewChecks[mediaFiles[0]].Focus();
                return;
            }
            // One file gone from a folder counts as failed in the batch, it doesn't stop the others.
            if (checkedFiles.Any(file => !folderOf.ContainsKey(file) && !IsSupportedFile(file)))
            {
                ClosePanel();
                Say("A selected file is missing. Deselect it or add it again.");
                return;
            }
            if (currentFile is null)
                ApplyMediaSelection();
            if (UnavailableToolReason(index) is string reason)
            {
                ClosePanel();
                toolWaitingForFile = null;
                UpdateDropCue();
                Say(reason);
                return;
            }
        }
        if (index != DownloadTool && currentFile is null && !converting)
        {
            // The file tools are off without a file (keys 1–5 still land here): point at the
            // drop area instead of selecting a tool that has nothing to work on.
            var target = compact ? CompactSource : Hub;
            Pulse(target);
            return;
        }

        toolWaitingForFile = null;
        UpdateDropCue();
        if (compact && ToolPanel.IsVisible && activeTool == index)
        {
            ReturnToWheel(this, new RoutedEventArgs());
            return;
        }

        switch (index)
        {
            case CompressTool: ShowCompressPanel(); break;
            case DownloadTool: ShowDownloadPanel(); break;
            case BackgroundTool: ShowBackgroundPanel(); break;
            case UpscaleTool: ShowUpscalePanel(); break;
            case ConvertTool: ShowConvertPanel(); break;
        }
    }

    private void RefreshToolHighlight()
    {
        for (int index = 0; index < paletteButtons.Count; index++)
            paletteButtons[index].Tag = (ToolPanel.IsVisible && activeTool == index) || toolWaitingForFile == index ? "Active" : null;

        Button? next = null;
        if (IsVisible && !compact)
        {
            next = wheelButtons.Find(button => ShowKeyboardSelection ? button.IsKeyboardFocused : button.IsMouseOver);
            if (next is null && ToolPanel.IsVisible)
                next = wheelButtons[activeTool];
        }
        if (highlightedSector == next)
            return;

        if (highlightedSector is Button previous)
            SetSectorHighlight(previous, false, Animated && IsVisible);
        highlightedSector = next;
        if (next is not null)
            SetSectorHighlight(next, true, Animated);
    }

    private void SetSectorHighlight(Button button, bool selected, bool animate)
    {
        if (button.Template.FindName("SectorTint", button) is not UIElement tint ||
            button.Template.FindName("SectorOutline", button) is not UIElement outline ||
            button.Template.FindName("SectorContent", button) is not ContentPresenter { RenderTransform: TranslateTransform lift } content)
            return;

        if (lift.IsFrozen)
        {
            lift = lift.Clone();
            content.RenderTransform = lift;
        }

        SetOpacity(tint, selected ? sectorTintOpacity : 0);
        SetOpacity(outline, selected ? 0.92 : 0);
        double previousY = lift.Y;
        double targetY = selected && animate ? -3 : 0;
        lift.Y = targetY;
        lift.BeginAnimation(TranslateTransform.YProperty, Transition(previousY, targetY));

        void SetOpacity(UIElement part, double value)
        {
            double previous = part.Opacity;
            part.Opacity = value;
            part.BeginAnimation(OpacityProperty, Transition(previous, value));
        }

        DoubleAnimation? Transition(double from, double to) => animate && from != to
            ? new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(selected ? 135 : 165))
            {
                EasingFunction = SoftEase,
                FillBehavior = FillBehavior.Stop
            }
            : null;
    }

    private void UsePointer(object sender, MouseEventArgs e) => ShowKeyboardSelection = false;

    private void HandleKey(object sender, KeyEventArgs e)
    {
        if (selectionLayer != null)
        {
            if (e.Key == Key.Escape) EndAreaSelection();
            e.Handled = true;
            return;
        }
        // F10 and Alt combinations arrive as system keys.
        if (!e.IsRepeat && OpeningShortcut.Capture(e.Key == Key.System ? e.SystemKey : e.Key, Keyboard.Modifiers, false)
            .SameBinding((appliedTheme ?? WheelTheme.Default).EffectiveScreenshot))
        {
            BeginAreaSelection();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && browserImport is { IsCancellationRequested: false })
        {
            browserImport.Cancel();
            Hint.Text = "Import canceled";
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && jobCancellation is { IsCancellationRequested: false })
        {
            CancelJob(sender, e);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control &&
            Keyboard.FocusedElement is not System.Windows.Controls.Primitives.TextBoxBase)
        {
            if (ToolPanel.IsVisible)
                RunPanelAction(CopyActionButton, e);
            else
                CopyOutput(CopyButton, e);
            e.Handled = true;
            return;
        }
        if (DownloadAddress.IsKeyboardFocused && e.Key == Key.Enter)
        {
            UseDownloadAddress(this, e);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control &&
            Keyboard.FocusedElement is not System.Windows.Controls.Primitives.TextBoxBase)
        {
            PasteLink();
            e.Handled = true;
            return;
        }
        if (compact && Keyboard.Modifiers == ModifierKeys.None &&
            e.Key is >= Key.D1 and <= Key.D5 &&
            Keyboard.FocusedElement is not System.Windows.Controls.Primitives.TextBoxBase)
        {
            OpenTool(e.Key - Key.D1);
            e.Handled = true;
            return;
        }
        if (ToolPanel.IsVisible && ToolPanel.IsKeyboardFocusWithin)
        {
            ShowKeyboardSelection = true;
            if (e.Key == Key.Escape)
            {
                ReturnToWheel(sender, e);
                e.Handled = true;
            }
            else if (e.Key == Key.Enter &&
                (Keyboard.FocusedElement is TextBox or RadioButton || ActionButton.IsKeyboardFocused || CopyActionButton.IsKeyboardFocused))
            {
                RunPanelAction(CopyActionButton.IsKeyboardFocused ? CopyActionButton : ActionButton, e);
                e.Handled = true;
            }
            return;
        }
        if (e.Key == Key.Escape && ToolPanel.IsVisible)
        {
            ReturnToWheel(sender, e);
            e.Handled = true;
            return;
        }
        switch (e.Key)
        {
            case Key.Tab:
                ShowKeyboardSelection = true;
                return;
            case Key.Escape:
                if (toolWaitingForFile is int waiting)
                {
                    toolWaitingForFile = null;
                    Hint.Text = DefaultHint;
                    UpdateDropCue();
                    Buttons[waiting].Focus();
                }
                else
                    Hide();
                break;
            case Key.Left:
            case Key.Up:
                MoveSelection(-1);
                break;
            case Key.Right:
            case Key.Down:
                MoveSelection(1);
                break;
            case Key.O when Keyboard.Modifiers == ModifierKeys.Control && lastOutput is not null && !lastOutputIsTemporary:
                Hide();
                RevealOutput(lastOutput);
                break;
            default:
                return;
        }
        e.Handled = true;
    }

    private void MoveSelection(int direction)
    {
        var available = Buttons.Where(button => button.IsEnabled).ToList();
        if (available.Count == 0)
            return;
        int selected = ShowKeyboardSelection && Keyboard.FocusedElement is Button focused
            ? available.IndexOf(focused) : -1;
        ShowKeyboardSelection = true;
        int initial = direction > 0 ? 0 : available.Count - 1;
        int index = selected < 0 ? initial : (selected + direction + available.Count) % available.Count;
        available[index].Focus();
    }

    private void DismissOutside(object sender, MouseButtonEventArgs e)
    {
        if (!compact && (e.OriginalSource == this || e.OriginalSource == Backdrop))
            Hide();
    }

    private bool inDialog;
    private Func<string?> pickOutputFolder; // a field, so that tests can answer for the dialog
    private bool? ShowPicker(Microsoft.Win32.CommonDialog picker)
    {
        inDialog = true;
        try { return picker.ShowDialog(this); }
        finally { inDialog = false; }
    }

    private void ChooseFile(object sender, RoutedEventArgs e)
    {
        var picker = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Choose photos or videos",
            Filter = MediaFilter,
            CheckFileExists = true,
            Multiselect = true
        };
        if (ShowPicker(picker) == true)
            SetFiles(picker.FileNames);
    }

    private void ChooseFolder(object sender, RoutedEventArgs e)
    {
        var picker = new Microsoft.Win32.OpenFolderDialog { Title = "Choose folders with photos or videos", Multiselect = true };
        if (ShowPicker(picker) == true)
            SetFiles(picker.FolderNames);
    }

    private void HandleDragOver(object sender, DragEventArgs e)
    {
        bool accepted = (e.Data.GetData(DataFormats.FileDrop) is string[] files && CanSelectFiles(files))
            || BrowserPhotoImport.MayContainPhoto(e.Data);
        var allowed = e.AllowedEffects & (DragDropEffects.Copy | DragDropEffects.Link);
        e.Effects = !converting && accepted
            ? allowed.HasFlag(DragDropEffects.Copy) ? DragDropEffects.Copy : allowed
            : DragDropEffects.None;
        ScaleHub(e.Effects != DragDropEffects.None ? 1.04 : 1);
        e.Handled = true;
    }

    private void HandleDragLeave(object sender, DragEventArgs e) => ScaleHub(1);

    private void HandleDrop(object sender, DragEventArgs e)
    {
        ScaleHub(1);
        var files = e.Data.GetData(DataFormats.FileDrop) as string[];
        if (files is { Length: > 0 } && CanSelectFiles(files))
            SetFiles(files);
        else if (!TryImportBrowserPhoto(e.Data, allowBareUrl: true))
        {
            if (files is { Length: > 0 })
                SetFiles(files);
            else
                Hint.Text = "Drag the image here, or copy it and press Ctrl + V.";
        }
        e.Handled = true;
    }

    private bool TryImportBrowserPhoto(IDataObject? data, bool allowBareUrl = false)
    {
        if (data is null)
            return false;
        try
        {
            if (BrowserPhotoImport.Read(data, allowBareUrl) is not { } photo)
                return false;

            if (converting)
                Hint.Text = BusyWait;
            else
                ImportBrowserPhoto(photo);
        }
        catch (Exception error) when (error is InvalidDataException or COMException or UnauthorizedAccessException)
        {
            Hint.Text = error is InvalidDataException ? error.Message : "Could not read the image from the browser.";
        }
        return true;
    }

    private async void ImportBrowserPhoto(BrowserPhotoImport photo)
    {
        browserImport?.Cancel();
        using var request = new CancellationTokenSource();
        browserImport = request;
        Hint.Text = "Importing image…";
        try
        {
            string file = await photo.SaveAsync(request.Token);
            if (request.IsCancellationRequested)
                return;

            browserImport = null;
            SetFiles(new[] { file });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
            or System.Net.Http.HttpRequestException or OperationCanceledException)
        {
            if (!request.IsCancellationRequested)
                Hint.Text = error is InvalidDataException ? error.Message
                    : "Image unavailable. Copy the image in your browser and press Ctrl + V.";
        }
        finally
        {
            if (browserImport == request)
                browserImport = null;
        }
    }

    // Asked at every move of a drag: folders are accepted without looking inside.
    private static bool CanSelectFiles(string[] files) => files.Any(file => IsSupportedFile(file) || Directory.Exists(file));

    private void SetFiles(string[] files)
    {
        if (converting || copyingOutput)
        {
            Hint.Text = BusyWait;
            return;
        }
        if (files.Any(Directory.Exists))
            AddFolders(files);
        else
            AddMedia(files.Where(IsSupportedFile).Select(System.IO.Path.GetFullPath).ToArray(), files.Length);
    }

    // Folders are read in the background: a big one, or one on a network drive, must not freeze the palette.
    private async void AddFolders(string[] paths)
    {
        browserImport?.Cancel();
        using var request = new CancellationTokenSource();
        browserImport = request;
        Hint.Text = "Reading folder…";
        var files = new List<string>();
        var roots = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        bool cut = false;
        try
        {
            await Task.Run(() =>
            {
                foreach (string path in paths)
                {
                    if (!Directory.Exists(path))
                    {
                        if (IsSupportedFile(path))
                            files.Add(System.IO.Path.GetFullPath(path));
                        continue;
                    }
                    string root = System.IO.Path.GetFullPath(path);
                    string[] found = MediaFolder.Find(root, request.Token);
                    cut |= found.Length == MediaFolder.MaxFiles;
                    files.AddRange(found);
                    if (found.Length > 1) // a folder with a single file is just that file
                        foreach (string file in found)
                            roots.TryAdd(file, root);
                }
            });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            if (!request.IsCancellationRequested)
                Hint.Text = "Could not read this folder.";
            return;
        }
        finally
        {
            if (browserImport == request)
                browserImport = null;
        }
        if (request.IsCancellationRequested)
            return;
        if (converting || copyingOutput)
        {
            Hint.Text = BusyWait;
            return;
        }
        if (files.Count == 0)
        {
            Hint.Text = "No photos or videos in this folder.";
            Shake(Hint);
            return;
        }
        // Added again: what is no longer in the folder leaves the list.
        var readAgain = roots.Values.ToHashSet(StringComparer.OrdinalIgnoreCase);
        ForgetFiles(folderOf.Where(entry => readAgain.Contains(entry.Value) && !roots.ContainsKey(entry.Key)).Select(entry => entry.Key).ToArray());
        Hint.Text = DefaultHint;
        AddMedia(files.ToArray(), files.Count, roots);
        if (cut)
            Hint.Text = $"Large folder · Only the first {Count(MediaFolder.MaxFiles)} files were added";
    }

    private void ForgetFiles(string[] files)
    {
        var gone = files.ToHashSet(StringComparer.OrdinalIgnoreCase);
        mediaFiles.RemoveAll(gone.Contains);
        foreach (string file in files)
        {
            checkedFiles.Remove(file);
            fileTraits.Remove(file);
            previewThumbs.Remove(file);
            folderOf.Remove(file);
        }
    }

    private void AddMedia(string[] supported, int given, Dictionary<string, string>? roots = null)
    {
        if (supported.Length == 0)
        {
            Hint.Text = UnsupportedFile;
            Shake(Hint);
            return;
        }
        browserImport?.Cancel();
        var known = mediaFiles.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (string file in supported)
        {
            if (known.Add(file))
            {
                mediaFiles.Add(file);
                if (roots?.TryGetValue(file, out string? root) == true)
                    folderOf[file] = root;
            }
            checkedFiles.Add(file);
            fileTraits.Remove(file); // added again: it may have changed on disk
        }
        RenderMediaPreviews();
        ApplyMediaSelection();
        // Files of a folder aren't opened one by one: a damaged one is reported by the batch instead of stopping it.
        InspectFiles(supported.Where(file => !folderOf.ContainsKey(file)).ToArray());

        if (compact)
        {
            foreach (var check in supported.Select(file => mediaFiles.Count == 1 ? InputReadyBadge : previewChecks[file]).Distinct())
            {
                check.ApplyTemplate();
                if (check.Template.FindName("Tick", check) is Shape tick)
                    PlayConfirmation(check, tick);
            }
            if (Animated)
                CompactDropFill.BeginAnimation(OpacityProperty,
                    new DoubleAnimation(0.26, 0, TimeSpan.FromMilliseconds(270))
                        { EasingFunction = SoftEase, FillBehavior = FillBehavior.Stop });
        }
        if (toolWaitingForFile is int waiting)
            OpenTool(waiting);
        else if (!compact)
            Pulse(Hub);
        if (supported.Length < given)
            Hint.Text = "Files added · Unsupported formats were skipped";
        TutorialMoment?.Invoke(Winky.TutorialMoment.FilesAdded);
    }

    // ---- What each photo really is (readable, transparent, animated): checked in the background as it arrives ----

    private readonly Dictionary<string, ImageTraits> fileTraits = new(StringComparer.OrdinalIgnoreCase);

    private async void InspectFiles(string[] files)
    {
        int revision = inspectRevision;
        foreach (string file in files.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (revision != inspectRevision)
                return;
            if (!Converter.IsImage(file) || fileTraits.ContainsKey(file))
                continue;
            ImageTraits traits;
            try { traits = await Converter.InspectAsync(file); }
            catch (OutOfMemoryException) { continue; } // nothing known about it: the tools stay on and say so if it doesn't fit
            if (revision != inspectRevision || !mediaFiles.Contains(file, StringComparer.OrdinalIgnoreCase))
                continue;
            fileTraits[file] = traits;
            if (converting)
                continue;
            bool isCurrent = string.Equals(currentFile, file, StringComparison.OrdinalIgnoreCase);
            if (!traits.Readable)
            {
                // A damaged file says so on its own row and the tools stay off, instead of failing after a click.
                if (mediaFiles.Count > 1)
                    RenderMediaPreviews();
                else if (isCurrent)
                    HubHint.Text = FileDetail(file);
                UpdateMediaSectors();
                UpdateDropCue();
                if (ToolPanel.IsVisible && activeTool != DownloadTool && UnavailableToolReason(activeTool) is string reason)
                {
                    ClosePanel();
                    Hint.Text = reason;
                }
            }
            else if (ToolPanel.IsVisible && isCurrent)
                ApplyTraitsToPanel();
        }
    }

    private bool IsUnreadable(string file) => fileTraits.TryGetValue(file, out var traits) && !traits.Readable;

    private string? UnreadableSelection =>
        (IsBatch ? batchFiles : currentFile is string file ? new[] { file } : Array.Empty<string>()).FirstOrDefault(IsUnreadable);

    // True when the photo really has transparent pixels; for formats Windows can't read, a guess from the type.
    private bool MayBeTransparent(string file) =>
        fileTraits.TryGetValue(file, out var traits) && traits.Transparent is bool known
            ? known
            : Converter.KindOf(file) is not ("jpg" or "heic") && !Converter.IsRaw(Converter.KindOf(file));

    private bool IsAnimated(string file) => fileTraits.TryGetValue(file, out var traits) && traits.Animated;

    private string FileDetail(string file)
    {
        string extension = System.IO.Path.GetExtension(file).TrimStart('.').ToUpperInvariant();
        if (IsUnreadable(file))
            return "Can't read"; // the row is narrow: the type gives way to the message (full reason in the tooltip of the tools)
        return Converter.Weight(file) is long bytes ? $"{extension} · {Converter.FormatBytes(bytes)}" : extension;
    }

    private void RenderMediaPreviews()
    {
        previewChecks.Clear();
        MediaTiles.Children.Clear();
        bool multiple = mediaFiles.Count > 1;
        MediaPreviews.Visibility = multiple ? Visibility.Visible : Visibility.Collapsed;
        HubArea.Visibility = compact && multiple ? Visibility.Collapsed : Visibility.Visible;
        if (!multiple)
            return;

        // A folder is one row for its photos and one for its videos, however many they are.
        var folders = mediaFiles.Where(folderOf.ContainsKey)
            .GroupBy(file => (Root: folderOf[file].ToUpperInvariant(), Video: Converter.IsVideo(file)))
            .ToDictionary(group => group.Key, group => group.ToArray());
        foreach (string file in mediaFiles)
        {
            if (folderOf.TryGetValue(file, out string? root))
            {
                if (folders.Remove((root.ToUpperInvariant(), Converter.IsVideo(file)), out string[]? inside))
                    AddFolderRow(root, inside);
                continue;
            }
            string name = System.IO.Path.GetFileName(file);
            var check = new ToggleButton
            {
                Style = (Style)FindResource("PreviewCheck"),
                IsChecked = checkedFiles.Contains(file)
            };
            SetPreviewCheckLabel(check, file);
            check.Checked += (_, _) => ChangePreviewCheck(check, file);
            check.Unchecked += (_, _) => ChangePreviewCheck(check, file);
            previewChecks.Add(file, check);

            // same columns as the drop row above
            var thumbnail = new Grid { Width = 32, Height = 32, Margin = new Thickness(0, 0, 10, 0) };
            thumbnail.Children.Add(PreviewArtwork(file));
            DockPanel.SetDock(thumbnail, Dock.Left);
            DockPanel.SetDock(check, Dock.Right);
            // one bin per row: removes just this file from the list (the bin above still clears them all)
            var bin = new Button
            {
                Style = (Style)FindResource("PaletteCommand"), Width = 24, Height = 24, Padding = new Thickness(0), Margin = new Thickness(2, 0, 0, 0),
                HorizontalContentAlignment = HorizontalAlignment.Center, ToolTip = "Remove from the list",
                Content = new System.Windows.Shapes.Path { Style = (Style)FindResource("BinIcon") }
            };
            System.Windows.Automation.AutomationProperties.SetName(bin, $"Remove {name}");
            bin.Click += (_, _) => RemoveMediaFile(file);
            DockPanel.SetDock(bin, Dock.Right);
            var row = new DockPanel();
            row.Children.Add(thumbnail);
            row.Children.Add(bin);
            row.Children.Add(check);
            bool unreadable = IsUnreadable(file);
            // The type is on the second line, as in the drop row: the extension would only push the name into "…".
            var labels = RowLabels(System.IO.Path.GetFileNameWithoutExtension(file), FileDetail(file),
                unreadable ? $"{file}\nCan't read this file. It may be damaged." : file);
            labels.Opacity = unreadable ? 0.6 : 1;
            row.Children.Add(labels);
            AddMediaRow(row);
        }
    }

    // Name and detail with the same letters as the drop row.
    private StackPanel RowLabels(string name, string detail, string tip)
    {
        var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0),
            Background = Brushes.Transparent, ToolTip = tip };
        var title = new TextBlock { Text = name, FontSize = CompactSourceTitle.FontSize, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        var help = new TextBlock { Text = detail, FontSize = CompactSourceHelp.FontSize, Opacity = 0.9, TextTrimming = TextTrimming.CharacterEllipsis };
        title.SetResourceReference(TextBlock.ForegroundProperty, "WheelInk");
        help.SetResourceReference(TextBlock.ForegroundProperty, "WheelInk");
        labels.Children.Add(title);
        labels.Children.Add(help);
        return labels;
    }

    // As tall as the drop row above.
    private void AddMediaRow(DockPanel row)
    {
        var tile = new Border { Height = 48, Padding = new Thickness(10, 4, 4, 4), Margin = new Thickness(0, 0, 0, 4), Child = row };
        tile.SetResourceReference(Border.CornerRadiusProperty, "InnerCorners");
        tile.SetResourceReference(Border.BackgroundProperty, "SourceSurface");
        MediaTiles.Children.Add(tile);
    }

    private void AddFolderRow(string root, string[] files)
    {
        string name = MediaFolder.NameOf(root);
        bool video = Converter.IsVideo(files[0]);
        string count = $"{Count(files.Length)} {(video ? "video" : "photo")}{(files.Length == 1 ? "" : "s")}";
        var check = new ToggleButton { Style = (Style)FindResource("PreviewCheck"), IsChecked = files.Any(checkedFiles.Contains) };
        void Label()
        {
            AutomationProperties.SetName(check, $"Select {count} from {name}");
            check.ToolTip = check.IsChecked == true ? "Deselect" : "Select for processing";
        }
        void Change(object sender, RoutedEventArgs e)
        {
            foreach (string file in files)
                if (check.IsChecked == true) checkedFiles.Add(file);
                else checkedFiles.Remove(file);
            Label();
            ApplyMediaSelection();
        }
        Label();
        check.Checked += Change;
        check.Unchecked += Change;
        foreach (string file in files)
            previewChecks[file] = check;

        var artwork = new Grid { Width = 32, Height = 32, Margin = new Thickness(0, 0, 10, 0) };
        var circle = new Ellipse();
        circle.SetResourceReference(Shape.FillProperty, "HubBackground");
        var icon = new System.Windows.Shapes.Path
        {
            Width = 15, Height = 13, Stretch = Stretch.Uniform, StrokeThickness = 1.4, StrokeLineJoin = PenLineJoin.Round,
            Data = Geometry.Parse("M 1,13 V 2.5 H 6 L 8,4.5 H 15 V 13 Z"),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };
        icon.SetResourceReference(Shape.StrokeProperty, "WheelInk");
        artwork.Children.Add(circle);
        artwork.Children.Add(icon);

        var bin = new Button
        {
            Style = (Style)FindResource("PaletteCommand"), Width = 24, Height = 24, Padding = new Thickness(0), Margin = new Thickness(2, 0, 0, 0),
            HorizontalContentAlignment = HorizontalAlignment.Center, ToolTip = "Remove from the list",
            Content = new System.Windows.Shapes.Path { Style = (Style)FindResource("BinIcon") }
        };
        AutomationProperties.SetName(bin, $"Remove {count} from {name}");
        bin.Click += (_, _) => RemoveMedia(files);

        var labels = RowLabels(name, count, $"{root}\nSubfolders included");

        DockPanel.SetDock(artwork, Dock.Left);
        DockPanel.SetDock(bin, Dock.Right);
        DockPanel.SetDock(check, Dock.Right);
        var row = new DockPanel();
        row.Children.Add(artwork);
        row.Children.Add(bin);
        row.Children.Add(check);
        row.Children.Add(labels);
        AddMediaRow(row);
    }

    // Rows that scroll under the top or bottom edge fade out softly instead of being cut by a hard line.
    private void FadeMediaEdges(object sender, ScrollChangedEventArgs e)
    {
        double height = MediaPreviews.ActualHeight;
        if (height <= 0)
            return;
        const double fade = 22;
        bool top = MediaPreviews.VerticalOffset > 0.5;
        bool bottom = MediaPreviews.VerticalOffset < MediaPreviews.ScrollableHeight - 0.5;
        if (!top && !bottom)
        {
            MediaPreviews.OpacityMask = null;
            return;
        }
        double edge = Math.Min(0.45, fade / height);
        var mask = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        mask.GradientStops.Add(new GradientStop(Color.FromArgb(top ? (byte)0 : (byte)255, 0, 0, 0), 0));
        mask.GradientStops.Add(new GradientStop(Colors.Black, top ? edge : 0));
        mask.GradientStops.Add(new GradientStop(Colors.Black, bottom ? 1 - edge : 1));
        mask.GradientStops.Add(new GradientStop(Color.FromArgb(bottom ? (byte)0 : (byte)255, 0, 0, 0), 1));
        mask.Freeze();
        MediaPreviews.OpacityMask = mask;
    }

    private void RemoveMediaFile(string file) => RemoveMedia(new[] { file });

    // Removes a file, or the files of a folder, from the list; the last one left becomes the selected file.
    private void RemoveMedia(string[] files)
    {
        if (converting || copyingOutput)
        {
            Hint.Text = BusyWait;
            return;
        }
        ForgetFiles(files);
        if (mediaFiles.Count == 0)
        {
            ResetWheel();
            return;
        }
        if (mediaFiles.Count == 1)
            checkedFiles.Add(mediaFiles[0]);
        RenderMediaPreviews();
        ApplyMediaSelection();
    }

    private FrameworkElement PreviewArtwork(string file)
    {
        var artwork = new Grid();
        var circle = new Ellipse();
        circle.SetResourceReference(Shape.FillProperty, "HubBackground");
        artwork.Children.Add(circle);
        bool video = Converter.IsVideo(file);
        if (!video)
        {
            try
            {
                long ticks = File.GetLastWriteTimeUtc(file).Ticks;
                BitmapSource image;
                if (previewThumbs.TryGetValue(file, out var cached) && cached.Ticks == ticks)
                    image = cached.Image;
                else
                {
                    if (Converter.KindOf(file) == "svg")
                        image = Converter.RenderSvg(file, null, 64);
                    else
                        image = ResultPreview.Load(file, null, 96);
                    previewThumbs[file] = (ticks, image);
                }
                var brush = new ImageBrush(image) { Stretch = Stretch.UniformToFill };
                brush.Freeze();
                circle.Fill = brush;
                return artwork;
            }
            catch (Exception error) when (error is IOException or NotSupportedException or ArgumentException or
                FileFormatException or OverflowException or COMException or UnauthorizedAccessException or ConversionException or System.Xml.XmlException
                or InvalidOperationException or OutOfMemoryException) { }
        }
        var icon = new System.Windows.Shapes.Path
        {
            Width = 14, Height = 14, Stretch = Stretch.Uniform, StrokeThickness = 1.4,
            Data = Geometry.Parse(video ? "M 3,2 L 13,8 3,14 Z" : "M 1,2 H 15 V 13 H 1 Z M 1,11 L 5,7 9,11 12,8 15,10")
        };
        icon.SetResourceReference(Shape.StrokeProperty, "WheelInk");
        icon.HorizontalAlignment = HorizontalAlignment.Center;
        icon.VerticalAlignment = VerticalAlignment.Center;
        artwork.Children.Add(icon);
        return artwork;
    }

    private static void SetPreviewCheckLabel(ToggleButton check, string file)
    {
        string label = $"Select {System.IO.Path.GetFileName(file)}";
        AutomationProperties.SetName(check, label);
        check.ToolTip = check.IsChecked == true ? "Deselect" : "Select for processing";
    }

    private void ToggleSinglePreview(object sender, RoutedEventArgs e)
    {
        if (mediaFiles.Count == 1)
            ChangePreviewCheck(InputReadyBadge, mediaFiles[0]);
    }

    private void ChangePreviewCheck(ToggleButton check, string file)
    {
        bool changed = check.IsChecked == true ? checkedFiles.Add(file) : checkedFiles.Remove(file);
        SetPreviewCheckLabel(check, file);
        if (changed)
            ApplyMediaSelection();
    }

    private void ApplyMediaSelection()
    {
        var selection = mediaFiles.Where(checkedFiles.Contains).ToArray();
        if (selection.Length == 0 || !IsSupportedFile(selection[0]))
        {
            ClosePanel();
            currentFile = null;
            batchFiles = Array.Empty<string>();
            if (mediaFiles.Count != 1)
                ClearPreview();
            UpdateMediaSectors();
            Hint.Text = selection.Length == 0 ? "Select the file you want to process." : "The selected file is missing.";
        }
        else
        {
            SetFile(selection[0]);
            batchFiles = selection.Length > 1 ? selection : Array.Empty<string>();
            UpdateMediaSectors();
        }
        UpdateDropCue();
        UpdateInputActions();
    }

    private void SetFile(string file)
    {
        if (converting)
        {
            Hint.Text = BusyWait;
            return;
        }
        if (!IsSupportedFile(file))
        {
            Hint.Text = UnsupportedFile;
            Shake(Hint);
            return;
        }

        ClosePanel();
        ResultActions.Visibility = Visibility.Collapsed;
        currentFile = file;
        batchFiles = Array.Empty<string>();
        UpdateMediaSectors();
        lastOutput = null;
        lastOutputIsTemporary = false;
        lastPhotoshopTransfer = null;
        sourceSize = null;
        Hint.Text = DefaultHint;
        HubTitle.Text = System.IO.Path.GetFileName(file);
        if (compact && mediaFiles.Count > 1)
        {
            string title = HubTitle.Text;
            ClearPreview();
            previewSource = new Uri(file);
            HubTitle.Text = title;
        }
        else
            ShowMedia(new Uri(file), HubTitle.Text);
        // Under the name: file type and size (it used to say "Add files", which looked like a second file's name).
        // More files are added by dragging them or by clicking the row.
        HubHint.Text = FileDetail(file);
        UpdateDropCue();
        UpdateInputActions();
        if (string.Equals(System.IO.Path.GetExtension(file), ".svg", StringComparison.OrdinalIgnoreCase))
            Buttons[ConvertTool].Focus();
    }

    internal bool HasRecentResult => recentResult is { } result && (File.Exists(result.File) || Directory.Exists(result.File));

    internal void ShowRecentResult()
    {
        if (recentResult is not { } result || !HasRecentResult || converting || copyingOutput)
            return;
        ClosePanel();
        toolWaitingForFile = null;
        UpdateDropCue();
        lastOutput = result.File;
        lastOutputIsTemporary = result.Temporary;
        lastOutputSource = result.Source;
        lastPhotoshopTransfer = result.Photoshop;
        lastUpscaled = result.Upscaled;
CopyButton.Content = "Copy";
        Hint.Text = DefaultHint;
        SetResultDetail(result.Temporary ? "Last result · not saved yet" : Directory.Exists(result.File) ? "Last batch export" : "Last result");
        ShowResultActions();
    }

    private void ShowResultActions(bool previous = false, bool celebrate = false)
    {
        bool file = File.Exists(lastOutput);
        string? trimmed = lastOutput?.TrimEnd('\\', '/');
        string? name = System.IO.Path.GetFileName(trimmed) is { Length: > 0 } leaf ? leaf : lastOutput;
        ResultLabel.Text = previous ? $"Previous: {name}" : name;
        ResultCheckBadge.Visibility = previous ? Visibility.Collapsed : Visibility.Visible;
        if (previous)
            SetResultDetail(null);
        CopyButton.Visibility = file ? Visibility.Visible : Visibility.Collapsed;
        PhotoshopCopyButton.Visibility = lastPhotoshopTransfer is null ? Visibility.Collapsed : Visibility.Visible;
        CompareResultButton.Visibility = file && (lastPhotoshopTransfer is not null || lastUpscaled) && File.Exists(lastOutputSource)
            ? Visibility.Visible : Visibility.Collapsed;
        SaveCopiedButton.Visibility = lastOutputIsTemporary ? Visibility.Visible : Visibility.Collapsed;
        OpenOutputButton.Visibility = lastOutputIsTemporary ? Visibility.Collapsed : Visibility.Visible;
        ResultActions.Visibility = Visibility.Visible;
        if (celebrate && IsVisible)
        {
            RevealResult();
            PlayConfirmation(ResultCheckBadge, ResultCheckTick);
        }
        if (IsActive)
            (lastOutputIsTemporary ? SaveCopiedButton : OpenOutputButton).Focus();
        if (!previous)
            TutorialMoment?.Invoke(Winky.TutorialMoment.ResultReady);
    }

    private void ResetWheel()
    {
        browserImport?.Cancel();
        ClosePanel();
        inspectRevision++;
        mediaFiles.Clear();
        checkedFiles.Clear();
        folderOf.Clear();
        fileTraits.Clear();
        previewThumbs.Clear();
        RenderMediaPreviews();
        ClearPreview();
        currentFile = null;
        batchFiles = Array.Empty<string>();
        sourceSize = null;
        lastOutput = null;
        lastOutputIsTemporary = false;
        lastPhotoshopTransfer = null;
        copyReset.Stop();
        ResultActions.Visibility = Visibility.Collapsed;
        ShowKeyboardSelection = false;
        toolWaitingForFile = null;
        HubTitle.Text = "Drop a file here";
        HubHint.Text = "or click to browse";
        UpdateDropCue();
        UpdateInputActions();
        InputActions.Visibility = Visibility.Visible;
        Hint.Text = DefaultHint;
        UpdateMediaSectors();
    }

    // Files the last job is done with: with "Clear the list after saving" they leave the list. Failed ones stay.
    private readonly List<string> savedSources = new();

    private void ClearSaved(bool link)
    {
        if (appliedTheme?.AutoClear != true || !link && savedSources.Count == 0)
            return;
        // The result card stays: only the input goes.
        var result = (lastOutput, lastOutputIsTemporary, lastOutputSource, lastPhotoshopTransfer, lastUpscaled);
        var card = ResultActions.Visibility;
        ForgetFiles(savedSources.ToArray());
        savedSources.Clear();
        if (mediaFiles.Count == 0)
            ResetWheel();
        else
        {
            if (mediaFiles.Count == 1)
                checkedFiles.Add(mediaFiles[0]);
            RenderMediaPreviews();
            ApplyMediaSelection();
            Hint.Text = DefaultHint;
        }
        (lastOutput, lastOutputIsTemporary, lastOutputSource, lastPhotoshopTransfer, lastUpscaled) = result;
        ResultActions.Visibility = card;
    }

    private const string BusyWait = "Wait for the current job to finish, or cancel it.";

    private void UpdateMediaSectors()
    {
        string suffix = IsMixedBatch ? "" : currentFile is null ? "" : SelectionHasVideo ? " video" : PhotoWord;
        SetLabel(CompressTool);
        SetLabel(ConvertTool);
        foreach (int index in new[] { CompressTool, ConvertTool, BackgroundTool, UpscaleTool })
        {
            string? reason = UnavailableToolReason(index);
            foreach (var button in new[] { paletteButtons[index], wheelButtons[index] })
            {
                button.IsEnabled = reason is null;
                button.ToolTip = reason;
                ToolTipService.SetShowOnDisabled(button, true);
                AutomationProperties.SetHelpText(button, reason ?? "");
            }
        }

        void SetLabel(int index)
        {
            string label = tools[index].Label + suffix;
            toolLabels[0, index].Text = toolLabels[1, index].Text = label;
            AutomationProperties.SetName(wheelButtons[index], label);
            AutomationProperties.SetName(paletteButtons[index], label);
        }
    }

    private string? UnavailableToolReason(int index) => index switch
    {
        // Nothing to work on: the file tools stay off until a file is added and selected.
        CompressTool or ConvertTool or BackgroundTool or UpscaleTool when currentFile is null => mediaFiles.Count == 0
            ? "Add a photo or video first."
            : "Select a file first.",
        CompressTool or ConvertTool or BackgroundTool or UpscaleTool when UnreadableSelection is string damaged => IsBatch
            ? $"Can't read {System.IO.Path.GetFileName(damaged)}. Deselect it to continue."
            : "Can't read this file. It may be damaged.",
        // In a group with photos, say what to do instead of only what's wrong.
        BackgroundTool when SelectionHasVideo && IsBatch && batchFiles.Any(Converter.IsImage) =>
            $"Deselect the {VideoWord} to remove the background from the photos.",
        UpscaleTool when SelectionHasVideo && IsBatch && batchFiles.Any(Converter.IsImage) =>
            $"Deselect the {VideoWord} to upscale the photos.",
        BackgroundTool when SelectionHasVideo => "Remove background is available for photos only.",
        UpscaleTool when SelectionHasVideo => "Upscaling is available for photos only.",
        ConvertTool when IsMixedBatch => "Select only photos or only videos to convert.",
        // A single file the tool can't handle: the tool is disabled (as for videos) instead of
        // turning on and then answering with an error.
        CompressTool when SingleKind is "svg" or "gif" or "ico" => "Use Convert for SVG, GIF, or ICO files.",
        BackgroundTool when SingleKind is "svg" || (IsBatch && !batchFiles.Any(BackgroundRemover.Supports)) =>
            "Background removal does not support SVG files. Use Convert first.",
        UpscaleTool when SingleKind is "svg" || (IsBatch && !batchFiles.Any(Upscaler.Supports)) =>
            "SVGs scale without losing quality. Use Convert to export at a larger size.",
        _ => null
    };

    // A logo or an icon is not a photo.
    private string PhotoWord => SingleKind is "svg" or "ico" ? " image" : " photo";

    private string VideoWord => batchFiles.Count(Converter.IsVideo) == 1 ? "video" : "videos";

    // File kind when there's only one in the selection (null with groups, links or nothing).
    private string? SingleKind => !IsBatch && currentFile is not null && Converter.IsImage(currentFile) ? Converter.KindOf(currentFile) : null;

    // The panel is shared: each tool shows only its own rows.
    private void UsePanelFor(int tool)
    {
        backgroundWarmup?.Cancel();
        upscaleWarmup?.Cancel();
        StopSizeEstimate();
        panelRevision++;
        panelImageInvalid = false;
        activeTool = tool;
        Hint.Text = DefaultHint;
        RefreshToolHighlight();
        formatPickedByUser = false;
        bool download = tool == DownloadTool;
        bool video = IsVideoPanel;
        bool compress = tool == CompressTool && !video, upscale = tool == UpscaleTool, background = tool == BackgroundTool;
        bool convert = tool == ConvertTool && !video;
        PanelTitle.Text = download ? "Download from link" : video ? (tool == CompressTool ? "Compress video" : "Convert video")
            : compress ? "Compress" + PhotoWord : upscale ? "Upscaling" : background ? "Remove background" : "Convert" + PhotoWord;
        PanelInfo.Visibility = convert ? Visibility.Collapsed : Visibility.Visible;
        CompressRows.Visibility = compress || video ? Visibility.Visible : Visibility.Collapsed;
        LongSideLabel.Visibility = LongSideChoices.Visibility = compress ? Visibility.Visible : Visibility.Collapsed;
        MixedPhotoHeading.Visibility = MixedVideoOptions.Visibility = compress && IsMixedBatch
            ? Visibility.Visible : Visibility.Collapsed;
        UpscaleRows.Visibility = upscale ? Visibility.Visible : Visibility.Collapsed;
        BackgroundRows.Visibility = background ? Visibility.Visible : Visibility.Collapsed;
        DownloadRows.Visibility = download ? Visibility.Visible : Visibility.Collapsed;
        FormatChoices.Visibility = convert ? Visibility.Visible : Visibility.Collapsed;
        SizeRow.Visibility = FormatChoices.Visibility;
        SizeEstimate.Visibility = !IsBatch && (tool is CompressTool or ConvertTool) ? Visibility.Visible : Visibility.Collapsed;
        SizeEstimate.Text = "Estimating file size…";
        SizeEstimate.ToolTip = null;
        ShowSetupNotice(null);
        bool batchAction = tool != DownloadTool && IsBatch;
        CopyActionButton.Visibility = batchAction ? Visibility.Collapsed : Visibility.Visible;
        ActionButton.Content = batchAction ? "Choose folder…" : "Save to disk";
        PanelKeysHint.Text = batchAction ? "Enter to choose a folder" : "Enter to save · Ctrl + C to copy";
        ActionButton.IsEnabled = true;
        TutorialMoment?.Invoke(Winky.TutorialMoment.ToolOpened);
    }

    private void ShowSetupNotice(string? message)
    {
        SetupNotice.Text = message;
        SetupNotice.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private RadioButton Chip(string label, object tag, string group, Panel parent)
    {
        var chip = new RadioButton { Style = (Style)FindResource("FormatChip"), Content = label, Tag = tag, GroupName = group };
        if (parent == FormatChoices || parent == QualityChoices || parent == CompressFormats || parent == LongSideChoices || parent == UpscaleFormats)
            chip.Checked += (_, _) =>
            {
                RefreshImageSetup();
                if (!ActionButton.IsEnabled && estimateEnabled)
                {
                    estimateCancellation?.Cancel();
                    SizeEstimate.Text = "No size estimate";
                    SizeEstimate.ToolTip = null;
                }
                else
                    UpdateSizeEstimate();
            };
        // Click only comes from the user (mouse or keyboard), never from IsChecked set in code.
        if (parent == FormatChoices || parent == CompressFormats || parent == UpscaleFormats)
            chip.Click += (_, _) => formatPickedByUser = true;
        parent.Children.Add(chip);
        return chip;
    }

    private bool formatPickedByUser;

    // A short line under the options when the chosen output loses something: transparency or animation.
    private void RefreshFormatNote()
    {
        string? note = null;
        if (ToolPanel.IsVisible && !IsBatch && !IsVideoPanel && currentFile is string file && Converter.IsImage(file)
            && fileTraits.ContainsKey(file))
        {
            string? target = activeTool switch
            {
                ConvertTool => Selected<string>(FormatChoices),
                CompressTool => Selected<string>(CompressFormats),
                UpscaleTool => Selected<string>(UpscaleFormats),
                _ => null
            };
            var parts = new List<string>();
            if (target is "jpg" or "bmp" or "avif" && MayBeTransparent(file))
                parts.Add($"{target.ToUpperInvariant()} has no transparency: transparent areas become white.");
            if (IsAnimated(file) && activeTool is ConvertTool or UpscaleTool or BackgroundTool)
                parts.Add(Converter.KindOf(file) == "tiff" ? "Several pages: only the first one is kept." : "Animated image: only the first frame is kept.");
            if (parts.Count > 0)
                note = string.Join(" ", parts);
        }
        FormatNote.Text = note;
        FormatNote.Visibility = note is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private static string DefaultConvertTarget(bool transparent, IReadOnlyList<string> targets) =>
        transparent ? targets.FirstOrDefault(target => target is "png" or "webp") ?? targets[0] : targets[0];

    // An opaque PNG is usually a photo or a screenshot: WEBP shrinks it without the banding of a 256-color PNG.
    private string DefaultCompressTarget(string file, string kind) =>
        kind == "png" && fileTraits.TryGetValue(file, out var traits) && traits.Transparent == false ? "webp" : DefaultCompressTarget(kind);

    // The photo's details arrived after the panel opened: the suggested format follows them, unless the user already chose.
    private void ApplyTraitsToPanel()
    {
        if (currentFile is string file && !IsBatch && !formatPickedByUser && !IsVideoPanel)
        {
            string? preferred = activeTool switch
            {
                ConvertTool => DefaultConvertTarget(MayBeTransparent(file), FormatChoices.Children.OfType<RadioButton>().Select(chip => (string)chip.Tag).ToArray()),
                CompressTool => DefaultCompressTarget(file, Converter.KindOf(file)),
                _ => null
            };
            Panel? choices = activeTool == ConvertTool ? FormatChoices : activeTool == CompressTool ? CompressFormats : null;
            if (preferred is not null && choices?.Children.OfType<RadioButton>().FirstOrDefault(chip => Equals(chip.Tag, preferred)) is RadioButton chip)
                chip.IsChecked = true;
        }
        RefreshFormatNote();
    }

    private void RefreshImageSetup()
    {
        RefreshFormatNote();
        if (!ToolPanel.IsVisible || activeTool is not (CompressTool or ConvertTool or UpscaleTool) || IsVideoPanel)
            return;
        bool compress = activeTool == CompressTool;
        Panel choices = compress ? CompressFormats : activeTool == UpscaleTool ? UpscaleFormats : FormatChoices;
        string? target = Selected<string>(choices);
        bool needsFfmpeg = (target is "webp" or "avif" || target == "png" && compress) && !Converter.HasFfmpeg;
        string? setup = IsMixedBatch && compress ? Converter.VideoSetupMessage : null;
        ShowSetupNotice(setup ?? (needsFfmpeg ? Converter.FfmpegSetup : null));
        if (needsFfmpeg && SizeEstimate.IsVisible)
            SizeEstimate.Text = "No size estimate";
        bool validFactor = activeTool != UpscaleTool || FactorChoices.Children.OfType<RadioButton>().Any(chip => chip.IsEnabled);
        ActionButton.IsEnabled = setup is null && !needsFfmpeg && validFactor && !panelImageInvalid;
    }

    private static T? Selected<T>(Panel choices) where T : class =>
        choices.Children.OfType<RadioButton>().FirstOrDefault(choice => choice.IsChecked == true)?.Tag as T;

    private async void ShowConvertPanel()
    {
        if (converting)
        {
            Hint.Text = BusyWait;
            return;
        }
        if (currentFile is null)
        {
            Hint.Text = previewSource is null ? "Add a file to convert." : "Add a photo or video to convert instead of a link.";
            return;
        }
        if (Converter.IsVideo(currentFile))
        {
            ShowVideoPanel(ConvertTool);
            return;
        }
        var targets = IsPhotoBatch ? Converter.ImageTargets : Converter.TargetsFor(currentFile);

        string file = currentFile;
        UsePanelFor(ConvertTool);
        int revision = panelRevision;
        FormatChoices.Children.Clear();
        foreach (string target in targets)
        {
            var chip = Chip(target.ToUpperInvariant(), target, "ConvertFormat", FormatChoices);
            // All eight formats (SVG, groups) stay on one line instead of leaving ICO alone on a second one.
            if (targets.Count > 7)
                chip.Padding = new Thickness(10, 7, 10, 7);
        }
        // A transparent photo is offered a format that keeps transparency (PNG or WEBP), not JPG.
        string preferred = IsPhotoBatch && batchConvertTarget is string previous ? previous
            : DefaultConvertTarget(IsPhotoBatch ? batchFiles.Any(MayBeTransparent) : MayBeTransparent(file), targets);
        var initial = FormatChoices.Children.OfType<RadioButton>().FirstOrDefault(chip => Equals(chip.Tag, preferred))
            ?? (RadioButton)FormatChoices.Children[0];
        initial.IsChecked = true;
        SetSizeFields(null);
        ResultActions.Visibility = Visibility.Collapsed;
        InputActions.Visibility = Visibility.Collapsed;
        ShowOptionsPanel();
        initial.Focus();
        if (IsPhotoBatch)
        {
            PanelInfo.Text = $"{batchFiles.Length} photos · Original dimensions";
            PanelInfo.Visibility = Visibility.Visible;
            SizeRow.Visibility = Visibility.Collapsed;
            return;
        }

        PixelSize? measured = await MeasurePanelAsync(file);
        if (measured is PixelSize size && OutputWidth.Text.Length == 0 && OutputHeight.Text.Length == 0)
            SetSizeFields(size);
        if (measured is not null && revision == panelRevision && ToolPanel.IsVisible)
            EnableSizeEstimate();
        else if (revision == panelRevision && ToolPanel.IsVisible)
        {
            StopSizeEstimate();
            SizeEstimate.Text = "No size estimate";
        }
    }

    // ---- Compress photo ----

    private static readonly (string Label, ImageQuality Quality, string Note)[] Qualities =
    {
        ("High", ImageQuality.High, "High · Minimal quality loss (lossless PNG)"),
        ("Medium", ImageQuality.Medium, "Medium · Balanced quality and file size (256-color PNG)"),
        ("Low", ImageQuality.Low, "Low · Smallest file, with visible quality loss (64-color PNG)")
    };
    private static readonly int[] LongSides = { 3840, 2560, 1920, 1280 };

    // Suggested format: the original's if it compresses well, otherwise JPG for photos
    // (HEIC, RAW, BMP…) and WebP for what may have transparency (TIFF, PSD, TGA…).
    private static string DefaultCompressTarget(string kind) => kind switch
    {
        "jpg" or "png" or "webp" or "avif" => kind,
        "heic" or "bmp" or "dib" or "jxr" or "wdp" or "hdp" or "jp2" or "j2k" or "ppm" or "pgm" or "pbm" or "pnm" or "pcx" => "jpg",
        _ when Converter.IsRaw(kind) => "jpg",
        _ => "webp"
    };

    private async void ShowCompressPanel()
    {
        if (converting)
        {
            Hint.Text = BusyWait;
            return;
        }
        if (currentFile is null)
        {
            Hint.Text = previewSource is null ? "Add a file to compress." : "Add a photo or video to compress instead of a link.";
            return;
        }
        string file = IsMixedBatch ? batchFiles.First(Converter.IsImage) : currentFile;
        if (Converter.IsVideo(file))
        {
            ShowVideoPanel(CompressTool);
            return;
        }
        string kind = Converter.KindOf(file);
        if (!IsBatch && (!Converter.IsImage(file) || kind is "svg" or "gif" or "ico"))
        {
            Hint.Text = Converter.IsImage(file) ? "Use Convert for SVG, GIF, or ICO files." : "Add a photo to compress.";
            Shake(Hint);
            return;
        }

        UsePanelFor(CompressTool);
        QualityChoices.Children.Clear();
        foreach (var (label, quality, note) in Qualities)
        {
            var chip = Chip(label, quality, "Quality", QualityChoices);
            chip.ToolTip = note;
        }
        CompressFormats.Children.Clear();
        string preferred = IsBatch && batchCompressPreset is { } preset ? preset.Target : DefaultCompressTarget(file, kind);
        bool mayBeTransparent = MayBeTransparent(file);
        foreach (string target in Converter.CompressTargets)
        {
            var chip = Chip(target.ToUpperInvariant(), target, "CompressFormat", CompressFormats);
            if (target is "jpg" or "avif" && mayBeTransparent)
                chip.ToolTip = $"{target.ToUpperInvariant()} replaces transparency with white.";
            chip.IsChecked = target == preferred;
        }
        LongSideChoices.Children.Clear();
        Chip("Original", "0", "LongSide", LongSideChoices).IsChecked = true;
        foreach (int side in LongSides)
            Chip(side.ToString(), side.ToString(), "LongSide", LongSideChoices).Visibility = Visibility.Collapsed;
        // five sizes must fit on one row beside the label: tighter chips here, the row wraps only as a last resort
        foreach (var chip in LongSideChoices.Children.OfType<RadioButton>())
        {
            chip.Padding = new Thickness(9, 7, 9, 7);
            chip.Margin = new Thickness(3, 4, 3, 4);
        }
        ((RadioButton)QualityChoices.Children[1]).IsChecked = true;

        if (Converter.Weight(file) is not long weight)
        {
            ClosePanel();
            Hint.Text = "Photo missing. Add it again.";
            Shake(Hint);
            return;
        }
        PanelInfo.Text = $"{kind.ToUpperInvariant()} · {Converter.FormatBytes(weight)}";
        ResultActions.Visibility = Visibility.Collapsed;
        InputActions.Visibility = Visibility.Collapsed;
        ShowOptionsPanel();
        QualityChoices.Children[1].Focus();
        if (IsBatch)
        {
            int photoCount = batchFiles.Count(Converter.IsImage);
            PanelInfo.Text = $"{photoCount} photos · Skips SVG, GIF, and ICO";
            foreach (var chip in LongSideChoices.Children.OfType<RadioButton>())
            {
                chip.IsEnabled = true;
                chip.Visibility = Visibility.Visible;
                if (Equals(chip.Tag, batchCompressPreset?.LongSide.ToString()))
                    chip.IsChecked = true;
            }
            if (batchCompressPreset is { } previous)
                QualityChoices.Children.OfType<RadioButton>().First(chip => Equals(chip.Tag, previous.Quality)).IsChecked = true;
            if (IsMixedBatch)
            {
                PanelTitle.Text = "Compress photos and videos";
                int videoCount = batchFiles.Length - photoCount;
                PanelInfo.Text = $"{photoCount} {(photoCount == 1 ? "photo" : "photos")} and " +
                    $"{videoCount} {(videoCount == 1 ? "video" : "videos")} · One output folder";
                MixedVideoQualities.Children.Clear();
                Chip("High", VideoQuality.High, "MixedVideoQuality", MixedVideoQualities);
                Chip("Medium", VideoQuality.Medium, "MixedVideoQuality", MixedVideoQualities).IsChecked = true;
                Chip("Low", VideoQuality.Low, "MixedVideoQuality", MixedVideoQualities);
                MixedVideoFormats.Children.Clear();
                foreach (string target in Converter.VideoTargets)
                    Chip(target.ToUpperInvariant(), target, "MixedVideoFormat", MixedVideoFormats).IsChecked = target == "mp4";
                RefreshImageSetup();
            }
            return;
        }
        EnableSizeEstimate();

        if (await MeasurePanelAsync(file) is not PixelSize size)
            return;
        // Only shrinking is possible: only sides smaller than the original are shown (as in the website demo).
        int longSide = Math.Max(size.Width, size.Height);
        foreach (var chip in LongSideChoices.Children.OfType<RadioButton>().Skip(1))
        {
            bool smaller = int.Parse((string)chip.Tag) < longSide;
            chip.IsEnabled = smaller;
            chip.Visibility = smaller ? Visibility.Visible : Visibility.Collapsed;
        }
        // A small photo has nothing to choose: "Original" alone is not a choice, the row goes away.
        bool anySmaller = LongSideChoices.Children.OfType<RadioButton>().Skip(1).Any(chip => chip.IsEnabled);
        LongSideLabel.Visibility = LongSideChoices.Visibility = anySmaller ? Visibility.Visible : Visibility.Collapsed;
        PanelInfo.Text = $"{kind.ToUpperInvariant()} · {Converter.FormatBytes(weight)} · {size.Width} × {size.Height} px";
    }

    private void StartCompression(bool copy)
    {
        if (currentFile is not string source || Selected<ImageQuality>(QualityChoices) is not ImageQuality quality
            || Selected<string>(CompressFormats) is not string target)
            return;
        PixelSize? size = CompressionSize();
        string? destination = ChooseOutput(copy, source, target, "-min", "Save compressed photo");
        if (destination is null)
            return;
        ClosePanel();
        Buttons[CompressTool].Focus();
        var cancellation = new CancellationTokenSource();
        RunJob(copy, $"Compressing to {target.ToUpperInvariant()}", async () =>
        {
            var result = await Converter.CompressAsync(source, target, quality, size, destination, cancellation.Token);
            string summary = $"{System.IO.Path.GetFileName(result.Output)} · {Converter.FormatBytes(result.Before)} → {Converter.FormatBytes(result.After)}";
            if (result.Before > 0)
            {
                int saved = (int)Math.Round(100 * (1 - (double)result.After / result.Before));
                if (saved > 0)
                    summary += $" (−{saved}%)";
            }
            return (result.Output, summary);
        }, cancellation);
    }

    private PixelSize? CompressionSize()
    {
        if (sourceSize is not PixelSize original || !int.TryParse(Selected<string>(LongSideChoices), out int side))
            return null;
        return ResizeForCompression(original, side);
    }

    private static PixelSize? ResizeForCompression(PixelSize original, int side)
    {
        int longSide = Math.Max(original.Width, original.Height);
        if (side <= 0 || side >= longSide)
            return null;
        double scale = (double)side / longSide;
        return new PixelSize(Math.Max(1, (int)Math.Round(original.Width * scale)), Math.Max(1, (int)Math.Round(original.Height * scale)));
    }

    private void RunPanelAction(object sender, RoutedEventArgs e)
    {
        if (!ActionButton.IsEnabled || converting || copyingOutput)
            return;
        bool copy = sender == CopyActionButton;
        if (IsBatch && activeTool != DownloadTool)
        {
            if (!copy)
                StartBatch();
            return;
        }
        if (activeTool == DownloadTool)
            StartDownload(copy);
        else if (IsVideoPanel)
            StartVideoExport(copy);
        else if (activeTool == CompressTool)
            StartCompression(copy);
        else if (activeTool == UpscaleTool)
            StartUpscale(copy);
        else if (activeTool == BackgroundTool)
            StartBackgroundRemoval(copy);
        else
            StartConversion(copy);
    }

    private void StartBatch()
    {
        if (IsMixedBatch)
        {
            if (activeTool != CompressTool ||
                Selected<string>(CompressFormats) is not string photoTarget ||
                Selected<ImageQuality>(QualityChoices) is not ImageQuality photoQuality ||
                Selected<string>(MixedVideoFormats) is not string videoTarget ||
                Selected<VideoQuality>(MixedVideoQualities) is not VideoQuality videoQuality)
                return;
            int.TryParse(Selected<string>(LongSideChoices), out int longSide);
            batchCompressPreset = (photoTarget, photoQuality, longSide);
            StartBatchExport(photoTarget, "-min", "File", (source, destination, token) =>
                Converter.IsVideo(source)
                    ? Converter.ExportVideoAsync(source, videoTarget, videoQuality, true, destination, null, token, overwrite: false)
                    : CompressBatchPhoto(source, destination, photoTarget, photoQuality, longSide, token),
                SkipPhotoCompression, targetForSource: source => Converter.IsVideo(source) ? videoTarget : photoTarget);
        }
        else if (IsVideoPanel)
        {
            if (Selected<VideoQuality>(QualityChoices) is not VideoQuality quality ||
                Selected<string>(CompressFormats) is not string target)
                return;
            bool compress = activeTool == CompressTool;
            StartBatchExport(target, compress ? "-min" : "", "Video",
                async (source, destination, token) =>
                    await Converter.ExportVideoAsync(source, target, quality, compress, destination, null, token, overwrite: false));
        }
        else if (activeTool == BackgroundTool)
        {
            bool crop = cropToSubject;
            StartBatchExport("png", "-no-background", "Photo",
                async (source, destination, token) =>
                    await BackgroundRemover.RemoveAsync(source, crop, destination, null, token, overwrite: false),
                skip: source => !BackgroundRemover.Supports(source));
        }
        else if (activeTool == UpscaleTool)
        {
            if (Selected<string>(FactorChoices) is not string factorTag || Selected<string>(UpscaleFormats) is not string target)
                return;
            int factor = int.Parse(factorTag);
            var model = upscaleModel;
            StartBatchExport(target, $"-x{factor}", "Photo",
                async (source, destination, token) =>
                    await Upscaler.UpscaleAsync(source, factor, target, destination, model, null, token, overwrite: false),
                skip: source => !Upscaler.Supports(source));
        }
        else
            StartPhotoBatch();
    }

    private void StartPhotoBatch()
    {
        bool compress = activeTool == CompressTool;
        string? target = Selected<string>(compress ? CompressFormats : FormatChoices);
        if (target is null)
            return;
        var quality = Selected<ImageQuality>(QualityChoices) ?? ImageQuality.Medium;
        int.TryParse(Selected<string>(LongSideChoices), out int longSide);
        if (compress)
            batchCompressPreset = (target, quality, longSide);
        else
            batchConvertTarget = target;
        StartBatchExport(target, compress ? "-min" : "", "Photo", async (source, destination, token) =>
        {
            if (!compress)
            {
                await Converter.ConvertAsync(source, target, destination: destination, cancellationToken: token, overwrite: false);
                return;
            }
            await CompressBatchPhoto(source, destination, target, quality, longSide, token);
        }, source => compress ? SkipPhotoCompression(source) : Converter.KindOf(source) == target);
    }

    private static bool SkipPhotoCompression(string source) => Converter.KindOf(source) is "svg" or "gif" or "ico";

    private static async Task CompressBatchPhoto(string source, string destination, string target,
        ImageQuality quality, int longSide, CancellationToken token)
    {
        PixelSize? size = null;
        if (longSide > 0)
        {
            if (await Converter.MeasureAsync(source) is not PixelSize original)
                throw new ConversionException("Original dimensions are unavailable.");
            size = ResizeForCompression(original, longSide);
        }
        await Converter.CompressAsync(source, target, quality, size, destination, token, overwrite: false);
    }

    private string? AskOutputFolder()
    {
        var picker = new Microsoft.Win32.OpenFolderDialog { Title = "Choose an output folder" };
        return ShowPicker(picker) == true ? picker.FolderName : null;
    }

    private void StartBatchExport(string target, string suffix, string mediaLabel,
        Func<string, string, CancellationToken, Task> export, Predicate<string>? skip = null, Func<string, string>? targetForSource = null)
    {
        string[] sources = batchFiles;
        savedSources.Clear();
        var roots = sources.Where(folderOf.ContainsKey).ToDictionary(file => file, file => folderOf[file], StringComparer.OrdinalIgnoreCase);
        if (pickOutputFolder() is not string folder)
            return;

        ClosePanel();
        var cancellation = new CancellationTokenSource();
        RunJob(false, "Preparing files…", () => ExportBatch(sources, folder, target,
            suffix, mediaLabel, export, skip, cancellation.Token, targetForSource, roots), cancellation);
    }

    private async Task<(string Output, string Summary)> ExportBatch(string[] sources, string folder, string target,
        string suffix, string mediaLabel, Func<string, string, CancellationToken, Task> export,
        Predicate<string>? skip, CancellationToken cancellationToken, Func<string, string>? targetForSource = null,
        IReadOnlyDictionary<string, string>? roots = null)
    {
        // A folder comes out as a new folder next to the other results ("Holidays-min"), with the same subfolders and file names.
        var outputs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int saved = 0, skipped = 0, failed = 0, small = 0;
        string? firstError = null;
        for (int i = 0; i < sources.Length && !cancellationToken.IsCancellationRequested; i++)
        {
            string source = sources[i];
            string name = System.IO.Path.GetFileName(source);
            if (skip?.Invoke(source) == true)
            {
                skipped++;
                continue;
            }
            // Batch progress: files done out of the total; the countdown comes from the pace so far.
            ReportJob((double)i / sources.Length, $"{mediaLabel} {i + 1} of {sources.Length} · {name}");
            try
            {
                string candidate = System.IO.Path.Combine(folder, name), mark = suffix;
                if (roots?.TryGetValue(source, out string? root) == true)
                {
                    if (!outputs.TryGetValue(root, out string? copy))
                        outputs[root] = copy = MediaFolder.FreeFolder(folder, MediaFolder.NameOf(root) + (suffix.Length > 0 ? suffix : "-" + target));
                    candidate = System.IO.Path.Combine(copy, System.IO.Path.GetRelativePath(root, source));
                    Directory.CreateDirectory(System.IO.Path.GetDirectoryName(candidate)!);
                    mark = "";
                }
                string destination = Converter.FreeName(candidate, targetForSource?.Invoke(source) ?? target, mark);
                await export(source, destination, cancellationToken);
                saved++;
                savedSources.Add(source);
                RecordProcessed(source, destination);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
            catch (NoGainException) { small++; savedSources.Add(source); } // nothing left to do with it
            catch (Exception error) when (error is ConversionException or IOException or UnauthorizedAccessException)
            {
                failed++;
                firstError ??= $"{name}: {error.Message}";
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                // One bad file never costs the rest of the batch.
                App.LogError(error);
                failed++;
                firstError ??= $"{name}: {(error is OutOfMemoryException ? "Not enough memory for this file." : "Something went wrong. The details are in errors.log.")}";
            }
        }
        foreach (string output in outputs.Values)
            DeleteEmptyFolders(output);
        if (saved == 0 && cancellationToken.IsCancellationRequested)
            cancellationToken.ThrowIfCancellationRequested();
        string status = cancellationToken.IsCancellationRequested ? "Canceled · " : "";
        string detail = (small == 0 ? "" : $" · Already small: {small}") + (firstError is null ? "" : $" · {firstError}");
        string summary = $"{status}Saved: {saved} · Skipped: {skipped} · Failed: {failed}{detail}";
        if (saved == 0)
            throw new ConversionException(summary);
        // Everything came from one folder: "Show in folder" opens its results directly.
        return (outputs.Count == 1 && sources.All(source => roots!.ContainsKey(source)) ? outputs.Values.First() : folder, summary);
    }

    // Subfolders made for files that then failed. Only empty ones go: Delete refuses the others.
    private static void DeleteEmptyFolders(string folder)
    {
        try
        {
            foreach (string inside in Directory.GetDirectories(folder))
                DeleteEmptyFolders(inside);
            if (!Directory.EnumerateFileSystemEntries(folder).Any())
                Directory.Delete(folder);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private void ShowDownloadPanel()
    {
        if (converting)
        {
            Hint.Text = BusyWait;
            return;
        }

        string? selectedFormat = activeTool == DownloadTool ? Selected<string>(DownloadFormats) : null;
        UsePanelFor(DownloadTool);
        var link = previewSource;
        bool hasLink = LinkDownloader.IsWebLink(link);
        // same look as the other panels: the site under the title, then Link and Save as rows with small chips
        PanelInfo.Visibility = Visibility.Visible;
        DownloadAddress.Text = hasLink ? link!.AbsoluteUri : "";
        DownloadFormats.Children.Clear();
        var video = Chip("Video · MP4", "mp4", "DownloadFormat", DownloadFormats);
        var audio = Chip("Audio · MP3", "mp3", "DownloadFormat", DownloadFormats);
        video.ToolTip = "Best quality video";
        audio.ToolTip = "Audio only, 192 kbps";
        (selectedFormat == "mp3" ? audio : video).IsChecked = true;
        string? setup = LinkDownloader.SetupMessage;
        ShowSetupNotice(setup);
        UpdateDownloadField();
        ResultActions.Visibility = Visibility.Collapsed;
        InputActions.Visibility = Visibility.Collapsed;
        ShowOptionsPanel();
        if (hasLink)
            (selectedFormat == "mp3" ? audio : video).Focus();
        else
            DownloadAddress.Focus();
    }

    private void DownloadAddressChanged(object sender, TextChangedEventArgs e)
    {
        DownloadPlaceholder.Visibility = DownloadAddress.Text.Length == 0 ? Visibility.Visible : Visibility.Hidden;
        if (activeTool != DownloadTool || !ToolPanel.IsVisible)
            return;
        UpdateDownloadField();
    }

    // Empty field: Paste. Text that isn't the link in use yet: Use link. The link in use: a tick and its site.
    private void UpdateDownloadField()
    {
        string text = DownloadAddress.Text.Trim();
        bool ready = LinkDownloader.IsWebLink(previewSource) && text == previewSource!.AbsoluteUri;
        DownloadPlaceholder.Visibility = DownloadAddress.Text.Length == 0 ? Visibility.Visible : Visibility.Hidden;
        DownloadFieldButton.Content = text.Length == 0 ? "Paste" : "Use link";
        DownloadFieldButton.ToolTip = text.Length == 0 ? "Paste a link (Ctrl + V)" : "Use this link (Enter)";
        DownloadFieldButton.Visibility = ready ? Visibility.Collapsed : Visibility.Visible;
        DownloadLinkReady.Visibility = ready ? Visibility.Visible : Visibility.Collapsed;
        PanelInfo.Text = ready ? $"From {previewSource!.IdnHost} · MP4 or MP3"
            : "YouTube, Vimeo, Instagram, TikTok, X and more";
        ActionButton.IsEnabled = ready && SetupNotice.Visibility != Visibility.Visible;
    }

    private void UseDownloadAddress(object sender, RoutedEventArgs e) => SetDownloadLink(DownloadAddress.Text);

    private void DownloadFieldAction(object sender, RoutedEventArgs e)
    {
        if (DownloadAddress.Text.Trim().Length == 0)
            PasteLink();
        else
            SetDownloadLink(DownloadAddress.Text);
    }

    private void FocusDownloadAddress(object sender, MouseButtonEventArgs e)
    {
        if (DownloadAddress.IsKeyboardFocusWithin || e.OriginalSource is DependencyObject source && IsInside(source, DownloadFieldButton))
            return;
        DownloadAddress.Focus();
        DownloadAddress.CaretIndex = DownloadAddress.Text.Length;
    }

    private static bool IsInside(DependencyObject? element, DependencyObject container)
    {
        for (; element is not null; element = element is Visual or System.Windows.Media.Media3D.Visual3D
                 ? VisualTreeHelper.GetParent(element) : LogicalTreeHelper.GetParent(element))
            if (element == container)
                return true;
        return false;
    }

    private RadioButton ChoiceCard(string title, string detail, string icon, object tag, string group, Panel parent)
    {
        var content = new DockPanel { Margin = new Thickness(0, 0, 22, 0) };
        var glyph = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse(icon), Width = 24, Height = 22, Stretch = Stretch.Uniform, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 12, 0),
            StrokeThickness = 1.6, StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round
        };
        glyph.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "WheelInk");
        content.Children.Add(glyph);
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = title, FontSize = 15, FontWeight = FontWeights.SemiBold });
        text.Children.Add(new TextBlock { Text = detail, FontSize = 12.5, Opacity = 0.7, Margin = new Thickness(0, 1, 0, 0) });
        content.Children.Add(text);
        var card = new RadioButton { Style = (Style)FindResource("ChoiceCard"), Content = content, Tag = tag, GroupName = group };
        System.Windows.Automation.AutomationProperties.SetName(card, $"{title}, {detail}");
        parent.Children.Add(card);
        return card;
    }

    private void StartDownload(bool copy)
    {
        if (previewSource is not Uri link || !LinkDownloader.IsWebLink(link) ||
            Selected<string>(DownloadFormats) is not string format)
            return;
        string? destination = ChooseOutput(copy, LinkDownloader.SuggestedSource(link), format, "", "Save download");
        if (destination is null)
            return;

        ClosePanel();
        var cancellation = new CancellationTokenSource();
        var progress = new Progress<int>(percent =>
        {
            if (jobCancellation == cancellation && !cancellation.IsCancellationRequested)
                ReportJob(percent / 100.0, percent == 100 ? "Preparing file…" : null);
        });
        RunJob(copy, $"Downloading as {format.ToUpperInvariant()}…", async () =>
        {
            var status = new Progress<string>(step =>
            {
                if (jobCancellation == cancellation && !cancellation.IsCancellationRequested)
                    ReportJob(null, step);
            });
            string output = await LinkDownloader.DownloadAsync(link, format, destination, progress, cancellation.Token, status);
            return (output, System.IO.Path.GetFileName(output));
        }, cancellation);
    }

    // ---- Compress video and Convert video ----

    private async void ShowVideoPanel(int tool)
    {
        if (converting)
        {
            Hint.Text = BusyWait;
            return;
        }
        if (currentFile is not string file || !Converter.IsVideo(file))
        {
            Hint.Text = "Add a video.";
            Shake(Hint);
            return;
        }

        bool compress = tool == CompressTool;
        string kind = Converter.KindOf(file);
        UsePanelFor(tool);
        QualityChoices.Children.Clear();
        Chip("High", VideoQuality.High, "Quality", QualityChoices);
        var medium = Chip("Medium", VideoQuality.Medium, "Quality", QualityChoices);
        Chip("Low", VideoQuality.Low, "Quality", QualityChoices);
        medium.IsChecked = true;

        CompressFormats.Children.Clear();
        var targets = compress || IsBatch ? Converter.VideoTargets : Converter.TargetsFor(file);
        string preferred = compress && targets.Contains(kind) ? kind : targets[0];
        foreach (string target in targets)
            Chip(target.ToUpperInvariant(), target, "CompressFormat", CompressFormats).IsChecked = target == preferred;

        string details = kind.ToUpperInvariant();
        if (Converter.Weight(file) is long weight)
            details += $" · {Converter.FormatBytes(weight)}";
        PanelInfo.Text = details;
        ResultActions.Visibility = Visibility.Collapsed;
        ActionButton.IsEnabled = false;
        InputActions.Visibility = Visibility.Collapsed;
        ShowOptionsPanel();
        medium.Focus();
        if (Converter.VideoSetupMessage is string setup)
        {
            ShowSetupNotice(setup);
            SizeEstimate.Text = "No size estimate";
            return;
        }
        if (IsBatch)
        {
            PanelInfo.Text = $"{batchFiles.Length} videos · Shared settings";
            ActionButton.IsEnabled = true;
            return;
        }
        Hint.Text = "Reading video…";

        try
        {
            var info = await Converter.ProbeVideoAsync(file);
            if (!PanelStillOpen())
                return;
            PanelInfo.Text = $"{details} · {info.Size.Width} × {info.Size.Height} px";
            ActionButton.IsEnabled = true;
            Hint.Text = DefaultHint;
            EnableSizeEstimate(info);
        }
        catch (ConversionException error)
        {
            if (!PanelStillOpen())
                return;
            SizeEstimate.Text = "No size estimate";
            Hint.Text = error.Message;
            Shake(Hint);
        }

        bool PanelStillOpen() => ToolPanel.IsVisible && QualityChoices.Children.Contains(medium)
            && activeTool == tool && currentFile == file;
    }

    // "1.7–1.9 MB" instead of "1.7 MB–1.9 MB" when both ends share the unit.
    private static string ByteRange(long minimum, long maximum)
    {
        string low = Converter.FormatBytes(minimum), high = Converter.FormatBytes(maximum);
        int space = low.LastIndexOf(' ');
        return space > 0 && high.EndsWith(low[space..], StringComparison.Ordinal) ? $"{low[..space]}–{high}" : $"{low}–{high}";
    }

    private void EnableSizeEstimate(VideoInfo? videoInfo = null)
    {
        estimateVideoInfo = videoInfo;
        estimateEnabled = true;
        UpdateSizeEstimate();
    }

    private void StopSizeEstimate()
    {
        estimateEnabled = false;
        estimateVideoInfo = null;
        var previous = estimateCancellation;
        estimateCancellation = null;
        previous?.Cancel();
    }

    private async void UpdateSizeEstimate()
    {
        if (!estimateEnabled || !ActionButton.IsEnabled || currentFile is not string source)
            return;

        estimateCancellation?.Cancel();
        var cancellation = new CancellationTokenSource();
        estimateCancellation = cancellation;
        SizeEstimate.Text = "Estimating file size…";
        SizeEstimate.ToolTip = null;
        const string unavailable = "No size estimate";

        try
        {
            await Task.Delay(250, cancellation.Token);
            bool compress = activeTool == CompressTool;
            var video = estimateVideoInfo;
            string? target = Selected<string>(video is not null || compress ? CompressFormats : FormatChoices);
            var videoQuality = Selected<VideoQuality>(QualityChoices);
            var imageQuality = compress ? Selected<ImageQuality>(QualityChoices) : ImageQuality.Convert;
            PixelSize? size = null;
            if (video is null && target is not null)
            {
                if (compress)
                    size = CompressionSize();
                else if (!TryConversionSize(out size))
                    target = null;
            }

            await estimateSlot.WaitAsync(cancellation.Token);
            long? bytes = null;
            VideoSizeEstimate? videoSize = null;
            try
            {
                if (target is not null && video is VideoInfo info && videoQuality is not null)
                    videoSize = await Converter.EstimateVideoAsync(source, target, videoQuality, info, cancellation.Token, compress);
                else if (target is not null && video is null && imageQuality is not null)
                    bytes = await Converter.EstimateImageAsync(source, target, size, imageQuality, cancellation.Token);
            }
            finally
            {
                estimateSlot.Release();
            }
            if (estimateCancellation == cancellation)
            {
                SizeEstimate.ToolTip = videoSize is { Minimum: var minimum, Maximum: var maximum } && minimum != maximum
                    ? "The estimate uses three samples. Final file size may vary." : null;
                string label = unavailable;
                string gain = "";
                if ((videoSize?.Bytes ?? bytes) is long measured && measured > 0)
                {
                    label = $"Estimated size · ≈ {Converter.FormatBytes(measured)}";
                    if (videoSize is { } estimate && Converter.FormatBytes(estimate.Minimum) != Converter.FormatBytes(estimate.Maximum))
                        label += $" ({ByteRange(estimate.Minimum, estimate.Maximum)})";
                    if (Converter.Weight(source) is long original && original > 0)
                    {
                        if (compress && (videoSize?.Minimum ?? measured) >= original)
                            label += "\nThese settings are unlikely to reduce file size.";
                        else if (measured < original)
                            gain = $" −{Math.Round((1 - (double)measured / original) * 100)}%";
                    }
                }
                // As in the demo: the saving in the accent color next to the size.
                SizeEstimate.Inlines.Clear();
                SizeEstimate.Inlines.Add(new System.Windows.Documents.Run(label));
                if (gain.Length > 0)
                    SizeEstimate.Inlines.Add(new System.Windows.Documents.Run(gain) { Foreground = (Brush)FindResource("Accent"), FontWeight = FontWeights.SemiBold });
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        // Out of memory included: only the estimate is missing, the photo can still be exported.
        catch (Exception error)
        {
            System.Diagnostics.Debug.WriteLine(error);
            if (estimateCancellation == cancellation)
                SizeEstimate.Text = unavailable;
        }
        finally
        {
            if (estimateCancellation == cancellation)
                estimateCancellation = null;
            cancellation.Dispose();
        }
    }

    private void StartVideoExport(bool copy)
    {
        if (converting || !ActionButton.IsEnabled || currentFile is not string source
            || Selected<VideoQuality>(QualityChoices) is not VideoQuality quality
            || Selected<string>(CompressFormats) is not string target)
            return;

        bool compress = activeTool == CompressTool;
        string? destination = ChooseOutput(copy, source, target, compress ? "-min" : "",
            compress ? "Save compressed video" : "Save converted video");
        if (destination is null)
            return;

        ClosePanel();
        string operation = compress ? "Compressing" : "Converting";
        string busyText = $"{operation} to {target.ToUpperInvariant()}";
        var cancellation = new CancellationTokenSource();
        var progress = new Progress<int>(percent =>
        {
            if (jobCancellation != cancellation || cancellation.IsCancellationRequested)
                return;
            ReportJob(percent / 100.0);
        });
        RunJob(copy, $"{busyText}…", async () =>
        {
            var result = await Converter.ExportVideoAsync(source, target, quality, compress, destination,
                progress, cancellation.Token);
            string summary = System.IO.Path.GetFileName(result.Output);
            if (compress && result.Before > 0)
            {
                int saved = (int)Math.Round(100 * (1 - (double)result.After / result.Before));
                summary += $" · {Converter.FormatBytes(result.Before)} → {Converter.FormatBytes(result.After)}";
                if (saved > 0)
                    summary += $" (−{saved}%)";
            }
            return (result.Output, summary);
        }, cancellation);
    }

    internal bool Working => converting || copyingOutput;

    // Winky is closing: nothing may go on without it.
    internal void Abandon()
    {
        StopSizeEstimate();
        backgroundWarmup?.Cancel();
        upscaleWarmup?.Cancel();
        jobCancellation?.Cancel();
    }

    private void CancelJob(object sender, RoutedEventArgs e)
    {
        if (jobCancellation is null || jobCancellation.IsCancellationRequested)
            return;
        CancelJobButton.IsEnabled = false;
        JobDetail.Text = activeTool is BackgroundTool or UpscaleTool ? "Canceling after the current step…" : "Canceling…";
        backgroundWarmup?.Cancel();
        upscaleWarmup?.Cancel();
        jobCancellation.Cancel();
    }

    // ---- Upscaling ----

    // Detailed by default, but for large photos (over ~30 s of waiting) Fast is suggested.
    // When the user picks a model by hand, the choice is kept while the app is open.
    private UpscaleModel upscaleModel = UpscaleModel.Detailed;
    private bool upscaleModelPicked;
    private const int DetailedBudgetSeconds = 30;
    private static readonly (string Label, UpscaleModel Model, string Note)[] UpscaleModels =
    {
        ("Fast", UpscaleModel.Fast, "Fast · Shorter processing time, softer detail"),
        ("Detailed", UpscaleModel.Detailed, "Detailed · Sharper results, about five times slower")
    };

    private async void ShowUpscalePanel()
    {
        if (converting)
        {
            Hint.Text = BusyWait;
            return;
        }
        if (currentFile is null)
        {
            Hint.Text = previewSource is null ? "Add a photo to upscale." : "Add a photo to upscale instead of a link.";
            return;
        }
        string file = currentFile;
        if (!IsPhotoBatch && !Upscaler.Supports(file))
        {
            Hint.Text = Converter.IsImage(file) ? "SVGs scale without losing quality. Use Convert to export at a larger size."
                : "Upscaling works with photos only.";
            Shake(Hint);
            return;
        }

        UsePanelFor(UpscaleTool);
        string kind = Converter.KindOf(file);
        FactorChoices.Children.Clear();
        foreach (int factor in new[] { 2, 4 })
        {
            var chip = Chip($"×{factor}", factor.ToString(), "Factor", FactorChoices);
            chip.Checked += (_, _) => ShowUpscaleSize();
        }
        UpscaleFormats.Children.Clear();
        string preferred = Upscaler.Targets.Contains(kind) ? kind : "png";
        bool mayBeTransparent = kind is not ("jpg" or "heic") && !Converter.IsRaw(kind);
        foreach (string target in Upscaler.Targets)
        {
            var chip = Chip(target.ToUpperInvariant(), target, "UpscaleFormat", UpscaleFormats);
            if (target == "jpg" && mayBeTransparent)
                chip.ToolTip = "JPG replaces transparency with white.";
            chip.IsChecked = target == preferred;
        }
        ModelChoices.Children.Clear();
        foreach (var (label, model, note) in UpscaleModels)
        {
            var chip = Chip(label, model.ToString(), "UpscaleModel", ModelChoices);
            chip.Checked += (_, _) =>
            {
                upscaleModel = model;
                ShowUpscaleSize();
            };
            chip.ToolTip = note;
            chip.Click += (_, _) => upscaleModelPicked = true;
            chip.IsChecked = model == (upscaleModelPicked ? upscaleModel : UpscaleModel.Detailed);
        }
        ((RadioButton)FactorChoices.Children[1]).IsChecked = true;
        PanelInfo.Text = $"{kind.ToUpperInvariant()} · On-device AI";
        ResultActions.Visibility = Visibility.Collapsed;
        InputActions.Visibility = Visibility.Collapsed;
        ShowOptionsPanel();
        FactorChoices.Children[1].Focus();

        if (IsPhotoBatch)
        {
            PanelInfo.Text = $"{batchFiles.Length} photos · Shared scale";
            WarmUpUpscale(upscaleModel, null);
            return;
        }
        if (await MeasurePanelAsync(file) is not PixelSize size)
            return;
        // Factors that would exceed the limit stay disabled; if ×4 is too much, fall back to ×2.
        foreach (var chip in FactorChoices.Children.OfType<RadioButton>())
            chip.IsEnabled = Upscaler.Fits(size, int.Parse((string)chip.Tag));
        var chips = FactorChoices.Children.OfType<RadioButton>().ToList();
        if (!chips[1].IsEnabled && chips[0].IsEnabled)
            chips[0].IsChecked = true;
        if (!chips.Any(chip => chip.IsEnabled))
        {
            panelImageInvalid = true;
            ActionButton.IsEnabled = false;
            Hint.Text = "This photo is too large to upscale.";
        }
        if (!upscaleModelPicked && Selected<string>(FactorChoices) is string factorTag
            && UpscaleSeconds(size, int.Parse(factorTag), UpscaleModel.Detailed) > DetailedBudgetSeconds)
        {
            ((RadioButton)ModelChoices.Children[0]).IsChecked = true;
        }
        ShowUpscaleSize();
    }

    private async void WarmUpUpscale(UpscaleModel model, PixelSize? photo)
    {
        upscaleWarmup?.Cancel();
        using var cancellation = new CancellationTokenSource();
        upscaleWarmup = cancellation;
        try
        {
            await Upscaler.Warm(model, cancellation.Token, photo);
        }
        finally
        {
            if (upscaleWarmup == cancellation)
                upscaleWarmup = null;
        }
    }

    private void ShowUpscaleSize()
    {
        if (activeTool != UpscaleTool || sourceSize is not PixelSize size || Selected<string>(FactorChoices) is not string factorTag)
            return;
        int factor = int.Parse(factorTag);
        // The chosen model opens now, while the destination is picked.
        if (!converting)
            WarmUpUpscale(upscaleModel, sourceSize);
        int seconds = UpscaleSeconds(size, factor, upscaleModel);
        string time = seconds < 60 ? $"About {Math.Max(1, seconds)} s" : $"About {(int)Math.Round(seconds / 60.0)} min";
        // Same order as Remove background: type · size → result · time.
        string kind = currentFile is string file ? Converter.KindOf(file).ToUpperInvariant() + " · " : "";
        PanelInfo.Text = $"{kind}{size.Width} × {size.Height} → {size.Width * factor} × {size.Height * factor} px · {time}";
        foreach (var chip in UpscaleFormats.Children.OfType<RadioButton>().Where(chip => (string)chip.Tag == "webp"))
        {
            chip.IsEnabled = Upscaler.FitsFormat(size, factor, "webp");
            chip.ToolTip = chip.IsEnabled ? null : "Too large for WEBP. Use PNG or JPG.";
            ToolTipService.SetShowOnDisabled(chip, true);
            if (!chip.IsEnabled && chip.IsChecked == true)
                ((RadioButton)UpscaleFormats.Children[0]).IsChecked = true;
        }
        if (Animated && ToolPanel.IsVisible)
            PanelInfo.BeginAnimation(OpacityProperty, new DoubleAnimation(0.3, 1, TimeSpan.FromMilliseconds(160)));
    }

    private void StartUpscale(bool copy)
    {
        if (IsPhotoBatch || currentFile is not string source || Selected<string>(FactorChoices) is not string factorTag
            || Selected<string>(UpscaleFormats) is not string target)
            return;
        int factor = int.Parse(factorTag);
        var model = upscaleModel;
        if (sourceSize is PixelSize size && !Upscaler.Fits(size, factor))
        {
            Hint.Text = factor == 4 ? "Photo is too large for ×4. Try ×2." : "This photo is too large to upscale.";
            Shake(Hint);
            return;
        }
        string? destination = ChooseOutput(copy, source, target, $"-x{factor}", "Save upscaled photo");
        if (destination is null)
            return;
        ClosePanel();
        Buttons[UpscaleTool].Focus();
        string busy = $"Upscaling ×{factor} · {(model == UpscaleModel.Fast ? "Fast" : "Detailed")}";
        var cancellation = new CancellationTokenSource();
        string pace = UpscalePaceKey(model);
        int builtIn = sourceSize is PixelSize known ? Upscaler.EstimateSeconds(known, factor, model) : 0;
        RunJob(copy, busy, async () =>
        {
            var progress = new Progress<double>(share =>
            {
                if (jobCancellation != cancellation || cancellation.IsCancellationRequested)
                    return;
                ReportJob(share, share >= 1 ? "Saving upscaled photo…" : null);
            });
            var timer = System.Diagnostics.Stopwatch.StartNew();
            var result = await Upscaler.UpscaleAsync(source, factor, target, destination, model, progress, cancellation.Token);
            JobPace.Learn(pace, builtIn, timer.Elapsed.TotalSeconds);
            return (result.Output, $"{System.IO.Path.GetFileName(result.Output)} · {result.Size.Width} × {result.Size.Height} px · " +
                $"{FormatDuration(timer.Elapsed.TotalSeconds)}{DeviceNote(result.OnGpu, Upscaler.PreferCpu)}");
        }, cancellation, builtIn > 0 ? JobPace.Seconds(pace, builtIn) : null);
    }

    // ---- Remove background ----

    // The crop choice is kept while the app is open: people preparing logos or products usually always want it.
    private bool cropToSubject;
    private static readonly (string Label, bool Crop, string Note)[] CropModes =
    {
        ("Full image", false, "Full image · Keeps the original dimensions"),
        ("Subject only", true, "Subject only · Crops to the subject")
    };

    private async void ShowBackgroundPanel()
    {
        if (converting)
        {
            Hint.Text = BusyWait;
            return;
        }
        if (currentFile is null)
        {
            Hint.Text = previewSource is null ? "Add a photo to remove its background." : "Add a photo instead of a link.";
            return;
        }
        string file = currentFile;
        if (!IsPhotoBatch && !BackgroundRemover.Supports(file))
        {
            Hint.Text = Converter.IsImage(file) ? "Background removal does not support SVG files."
                : "Background removal works with photos only.";
            Shake(Hint);
            return;
        }

        UsePanelFor(BackgroundTool);
        string kind = Converter.KindOf(file);
        CropChoices.Children.Clear();
        foreach (var (label, crop, note) in CropModes)
        {
            var chip = Chip(label, crop.ToString(), "Crop", CropChoices);
            chip.Checked += (_, _) =>
            {
                cropToSubject = crop;
            };
            chip.ToolTip = note;
            chip.IsChecked = crop == cropToSubject;
        }
        PanelInfo.Text = $"{kind.ToUpperInvariant()} → Transparent PNG · On-device AI";
        ResultActions.Visibility = Visibility.Collapsed;
        InputActions.Visibility = Visibility.Collapsed;
        ShowOptionsPanel();
        CropChoices.Children[cropToSubject ? 1 : 0].Focus();

        if (IsPhotoBatch)
        {
            PanelInfo.Text = $"{batchFiles.Length} photos → Transparent PNGs";
            return;
        }
        if (await MeasurePanelAsync(file) is not PixelSize size)
            return;
        if (!BackgroundRemover.Fits(size))
        {
            panelImageInvalid = true;
            ActionButton.IsEnabled = false;
            Hint.Text = "Photo is too large. Reduce its long edge with Compress photo.";
        }
        RefreshBackground(size);
    }

    private void RefreshBackground(PixelSize size)
    {
        if (currentFile is not string file)
            return;
        string kind = Converter.KindOf(file);
        int seconds = JobPace.Seconds(BackgroundPaceKey, BackgroundRemover.EstimateSeconds(size));
        // The model starts right away, while options and destination are chosen: little is left after the click.
        if (BackgroundRemover.Fits(size))
            WarmUpBackground(file);
        PanelInfo.Text = $"{kind.ToUpperInvariant()} · {size.Width} × {size.Height} px → Transparent PNG · About {Math.Max(1, seconds)} s";
        if (Animated)
            PanelInfo.BeginAnimation(OpacityProperty, new DoubleAnimation(0.3, 1, TimeSpan.FromMilliseconds(160)));
    }

    private async void WarmUpBackground(string file)
    {
        backgroundWarmup?.Cancel();
        using var cancellation = new CancellationTokenSource();
        backgroundWarmup = cancellation;
        try
        {
            await BackgroundRemover.Prepare(file, cancellation.Token);
        }
        finally
        {
            if (backgroundWarmup == cancellation)
                backgroundWarmup = null;
        }
    }

    private void StartBackgroundRemoval(bool copy)
    {
        if (IsPhotoBatch || currentFile is not string source || !ActionButton.IsEnabled)
            return;
        bool crop = cropToSubject;
        DateTime sourceTime = File.GetLastWriteTimeUtc(source);
        string? destination = ChooseOutput(copy, source, "png", "-no-background", "Save photo with background removed");
        if (destination is null)
            return;
        ClosePanel(keepWarmup: true);
        Buttons[BackgroundTool].Focus();
        var cancellation = new CancellationTokenSource();
        string pace = BackgroundPaceKey;
        int builtIn = sourceSize is PixelSize known ? BackgroundRemover.EstimateSeconds(known) : 0;
        RunJob(copy, "Removing background…", async () =>
        {
            var progress = new Progress<string>(step =>
            {
                if (jobCancellation == cancellation && !cancellation.IsCancellationRequested)
                    ReportJob(null, step);
            });
            var timer = System.Diagnostics.Stopwatch.StartNew();
            var result = await BackgroundRemover.RemoveAsync(source, crop, destination, progress, cancellation.Token);
            JobPace.Learn(pace, builtIn, timer.Elapsed.TotalSeconds);
            lastPhotoshopTransfer = PhotoshopTransfer.FromCutout(source, sourceTime, result);
            (Application.Current as App)?.PhotoshopBridge?.Offer(lastPhotoshopTransfer);
            return (result.Output, $"{System.IO.Path.GetFileName(result.Output)} · {result.Size.Width} × {result.Size.Height} px · " +
                $"{FormatDuration(timer.Elapsed.TotalSeconds)}{DeviceNote(result.OnGpu, BackgroundRemover.PreferCpu)}");
        }, cancellation, builtIn > 0 ? JobPace.Seconds(pace, builtIn) : null, timedBar: true);
    }

    private static string UpscalePaceKey(UpscaleModel model) =>
        $"upscale-v2-{model}-{(Upscaler.PreferCpu ? "cpu" : UpscaleBackend.ActiveIdFor(model))}".ToLowerInvariant();

    private static string BackgroundPaceKey => BackgroundRemover.PreferCpu ? "background-cpu" : "background-v2-gpu";

    private static int UpscaleSeconds(PixelSize size, int factor, UpscaleModel model) =>
        JobPace.Seconds(UpscalePaceKey(model), Upscaler.EstimateSeconds(size, factor, model));

    private static string DeviceNote(bool onGpu, bool preferCpu) =>
        onGpu ? " · GPU" : preferCpu ? " · on the CPU" : " · GPU unavailable, used the CPU";

    // ---- Animations: short, subtle, and off if Windows has animations disabled ----

    private static bool Animated => SystemParameters.ClientAreaAnimation;
    private static readonly IEasingFunction SoftEase = new CubicEase { EasingMode = EasingMode.EaseOut };

    private static void FadeIn(UIElement element, double from, int milliseconds) =>
        element.BeginAnimation(OpacityProperty, new DoubleAnimation(from, 1, TimeSpan.FromMilliseconds(milliseconds))
        {
            EasingFunction = SoftEase,
            FillBehavior = FillBehavior.Stop
        });

    private void ShowOptionsPanel()
    {
        ToolPanel.Visibility = Visibility.Visible;
        RefreshFormatNote();
        if (!Animated)
            return;
        // Only a fade: sliding the controls would pull them out of the glass drawn around each one.
        FadeIn(ToolPanel, 0.4, 170);
    }

    private void RevealResult()
    {
        if (Animated)
            FadeIn(ResultCard, 0.35, 200);
    }

    private static void PlayConfirmation(FrameworkElement badge, Shape tick)
    {
        if (!Animated)
            return;
        FadeIn(badge, 0.45, 130);
        var scale = new ScaleTransform();
        badge.RenderTransform = scale;
        var pop = new DoubleAnimationUsingKeyFrames { FillBehavior = FillBehavior.Stop };
        pop.KeyFrames.Add(new LinearDoubleKeyFrame(0.62, TimeSpan.Zero));
        pop.KeyFrames.Add(new EasingDoubleKeyFrame(1.16, TimeSpan.FromMilliseconds(105), SoftEase));
        pop.KeyFrames.Add(new EasingDoubleKeyFrame(1, TimeSpan.FromMilliseconds(220), SoftEase));
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, pop);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, pop);
        const double dashLength = 10;
        tick.StrokeDashArray = new DoubleCollection { dashLength, dashLength };
        tick.BeginAnimation(Shape.StrokeDashOffsetProperty,
            new DoubleAnimation(dashLength, 0, TimeSpan.FromMilliseconds(185))
                { EasingFunction = SoftEase, FillBehavior = FillBehavior.Stop });
    }

    private static void Shake(FrameworkElement element)
    {
        if (!Animated)
            return;
        var shift = new TranslateTransform();
        element.RenderTransform = shift;
        var shake = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(320) };
        foreach (var (offset, time) in new[] { (-6.0, 50), (5.0, 110), (-3.0, 170), (2.0, 230), (0.0, 320) })
            shake.KeyFrames.Add(new EasingDoubleKeyFrame(offset, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(time))));
        shift.BeginAnimation(TranslateTransform.XProperty, shake);
    }

    private static void Pulse(FrameworkElement element, double peak = 1.06)
    {
        if (!Animated)
            return;
        var scale = new ScaleTransform();
        element.RenderTransformOrigin = new Point(0.5, 0.5);
        element.RenderTransform = scale;
        var pulse = new DoubleAnimation(1, peak, TimeSpan.FromMilliseconds(110)) { AutoReverse = true, EasingFunction = SoftEase };
        pulse.Completed += (_, _) =>
        {
            if (ReferenceEquals(element.RenderTransform, scale))
                element.ClearValue(RenderTransformProperty);
        };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, pulse);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, pulse);
    }

    private void ScaleHub(double to)
    {
        bool dragging = to > 1;
        if (dragging == hubDragActive)
            return;
        hubDragActive = dragging;
        UpdateDropCue();
        SetAuraOpacity();
        double previousFill = CompactDropFill.Opacity;
        double nextFill = dragging ? 0.20 : 0;
        CompactDropFill.Opacity = nextFill;
        CompactDropFill.BeginAnimation(OpacityProperty, compact && Animated
            ? new DoubleAnimation(previousFill, nextFill, TimeSpan.FromMilliseconds(145))
                { EasingFunction = SoftEase, FillBehavior = FillBehavior.Stop }
            : null);
        if (compact && Animated && dragging)
            FadeIn(CompactDropFeedback, 0.25, 125);
        if (!Animated)
            return;

        var grow = new DoubleAnimation(to, TimeSpan.FromMilliseconds(140)) { EasingFunction = SoftEase };
        HubScale.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
        HubScale.BeginAnimation(ScaleTransform.ScaleYProperty, grow);
    }

    // The tip on the file row gives the full name: useless when the name already fits.
    private void SkipFullNameTip(object sender, ToolTipEventArgs e)
    {
        var whole = new TextBlock { Text = CompactSourceTitle.Text, FontFamily = CompactSourceTitle.FontFamily,
            FontSize = CompactSourceTitle.FontSize, FontWeight = CompactSourceTitle.FontWeight };
        whole.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        e.Handled = whole.DesiredSize.Width <= CompactSourceTitle.ActualWidth + .5;
    }

    private static string Count(int number) => number.ToString("N0", System.Globalization.CultureInfo.InvariantCulture);

    private void UpdateDropCue()
    {
        bool waiting = toolWaitingForFile.HasValue;
        bool photoOnly = toolWaitingForFile is BackgroundTool or UpscaleTool;
        bool multiple = mediaFiles.Count > 1;
        CompactSourceTitle.Text = multiple ? "Add files" : waiting ? (photoOnly ? "Add a photo" : "Add a file")
            : previewSource is null ? "Drop files here"
            // The type is already on the line below ("PNG · 1.2 MB"): the extension would only push the name into "…".
            : previewSource.IsFile ? System.IO.Path.GetFileNameWithoutExtension(HubTitle.Text) : HubTitle.Text;
        CompactSourceHelp.Text = multiple ? (checkedFiles.Count == mediaFiles.Count ? $"{Count(mediaFiles.Count)} files"
                : $"{Count(checkedFiles.Count)} of {Count(mediaFiles.Count)}")
            : waiting || previewSource is null ? "Or browse" : HubHint.Text;
        // Outline only when it means something: a file is being dragged over, or a tool is waiting for one.
        bool showOutline = hubDragActive || waiting;
        CompactDropOutline.Visibility = showOutline ? Visibility.Visible : Visibility.Collapsed;
        CompactDropFeedback.Visibility = hubDragActive ? Visibility.Visible : Visibility.Collapsed;
        bool singlePreview = mediaFiles.Count == 1 && previewSource?.IsFile == true;
        InputReadyBadge.Visibility = singlePreview && !hubDragActive ? Visibility.Visible : Visibility.Collapsed;
        if (singlePreview)
        {
            InputReadyBadge.IsChecked = checkedFiles.Contains(mediaFiles[0]);
            SetPreviewCheckLabel(InputReadyBadge, mediaFiles[0]);
        }
        CompactSourceLabels.Opacity = hubDragActive ? 0 : 1;
        Hub.Tag = hubDragActive || waiting ? "DropCue" : null;
        RefreshToolHighlight();
    }

    private double AuraOpacity => glassEnabled
        ? (hubDragActive ? .35 : 0)
        : hubDragActive ? 1 : ToolPanel.IsVisible ? 0.30 : RestingAuraOpacity;

    private void SetAuraOpacity()
    {
        double opacity = AuraOpacity;
        double current = WheelAura.Opacity;
        WheelAura.BeginAnimation(OpacityProperty, null);
        WheelAura.Opacity = opacity;
        if (!Animated || !IsVisible || current == opacity)
            return;
        WheelAura.BeginAnimation(OpacityProperty, new DoubleAnimation(current, opacity, TimeSpan.FromMilliseconds(140))
        {
            EasingFunction = SoftEase,
            FillBehavior = FillBehavior.Stop
        });
    }

    private void ResetAura()
    {
        hubDragActive = false;
        CompactDropFill.BeginAnimation(OpacityProperty, null);
        CompactDropFill.Opacity = 0;
        HubScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        HubScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        WheelAura.BeginAnimation(OpacityProperty, null);
        WheelAura.Opacity = AuraOpacity;
        AuraRipple.BeginAnimation(OpacityProperty, null);
        AuraRippleScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        AuraRippleScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
    }

    private void PlayAuraRipple(double strength)
    {
        if (!Animated || !IsVisible)
            return;

        var duration = TimeSpan.FromMilliseconds(520);
        var expand = new DoubleAnimation(1, 1.13, duration)
        {
            EasingFunction = SoftEase,
            FillBehavior = FillBehavior.Stop
        };
        AuraRippleScale.BeginAnimation(ScaleTransform.ScaleXProperty, expand);
        AuraRippleScale.BeginAnimation(ScaleTransform.ScaleYProperty, expand);
        AuraRipple.BeginAnimation(OpacityProperty, new DoubleAnimation(strength, 0, duration)
        {
            EasingFunction = SoftEase,
            FillBehavior = FillBehavior.Stop
        });
        WheelAura.BeginAnimation(OpacityProperty, new DoubleAnimation(1, WheelAura.Opacity, duration)
        {
            EasingFunction = SoftEase,
            FillBehavior = FillBehavior.Stop
        });
    }

    // Ring around the center while converting: a spinning arc, then a full circle that fades out on success.
    private void StartProgress()
    {
        ProgressRing.BeginAnimation(OpacityProperty, null);
        ProgressRing.Opacity = 1;
        ProgressRing.StrokeDashArray = new DoubleCollection { 30, 160 };
        ProgressRing.Visibility = Visibility.Visible;
        if (Animated)
            ProgressSpin.BeginAnimation(RotateTransform.AngleProperty,
                new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(900)) { RepeatBehavior = RepeatBehavior.Forever });
    }

    private void StopProgress(bool succeeded)
    {
        ProgressSpin.BeginAnimation(RotateTransform.AngleProperty, null);
        if (!succeeded || !Animated)
        {
            ProgressRing.Visibility = Visibility.Collapsed;
            return;
        }
        ProgressRing.StrokeDashArray = null;
        PlayAuraRipple(0.54);
        var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(450)) { BeginTime = TimeSpan.FromMilliseconds(250), EasingFunction = SoftEase };
        fade.Completed += (_, _) =>
        {
            if (!converting)
                ProgressRing.Visibility = Visibility.Collapsed;
        };
        ProgressRing.BeginAnimation(OpacityProperty, fade);
    }

    private async System.Threading.Tasks.Task<PixelSize?> MeasurePanelAsync(string file)
    {
        int revision = panelRevision;
        PixelSize? size = await Converter.MeasureAsync(file);
        if (revision != panelRevision || currentFile != file || !ToolPanel.IsVisible)
            return null;
        sourceSize = size;
        if (size is null && !Converter.IsVideo(file))
        {
            // Broken or empty file: say so right away instead of failing after the click.
            panelImageInvalid = true;
            ActionButton.IsEnabled = false; // Copy follows Save through a binding
            SetSizeFields(null);
            Hint.Text = "Could not read this image. The file may be damaged.";
        }
        return size;
    }

    private void UpdateInputActions()
    {
        MediaPreviews.IsEnabled = !converting && !copyingOutput;
        InputReadyBadge.IsEnabled = MediaPreviews.IsEnabled;
        bool canClear = (previewSource is not null || mediaFiles.Count > 0) && !converting;
        CompactChooseFolder.Visibility = mediaFiles.Count == 1 || previewSource is not null && mediaFiles.Count == 0
            ? Visibility.Collapsed : Visibility.Visible;
        CompactChooseFolder.IsEnabled = MediaPreviews.IsEnabled;
        // Next to the bin it gets smaller and moves right, over the checks of the rows below.
        CompactChooseFolder.Width = CompactChooseFolder.Height = canClear && compact ? 26 : 32;
        CompactChooseFolder.Margin = new Thickness(0, 0, canClear && compact ? 0 : 10, 0);
        ClearInputButton.Visibility = canClear && !compact ? Visibility.Visible : Visibility.Collapsed;
        CompactClearInput.Visibility = canClear && compact ? Visibility.Visible : Visibility.Collapsed;
        string clearLabel = mediaFiles.Count > 1 ? "Clear all files" : "Remove file or link";
        CompactClearInput.ToolTip = clearLabel;
        AutomationProperties.SetName(CompactClearInput, clearLabel);
    }

    private void ClearInput(object sender, RoutedEventArgs e)
    {
        if (converting || copyingOutput)
            return;
        ResetWheel();
        (compact ? CompactSource : Hub).Focus();
    }

    private void ReturnToWheel(object sender, RoutedEventArgs e)
    {
        ClosePanel();
        if (lastOutput is string output && (File.Exists(output) || Directory.Exists(output)))
        {
            Hint.Text = DefaultHint;
            ShowResultActions();
        }
        else
            Buttons[activeTool].Focus();
    }

    private void ClosePanel(bool keepWarmup = false)
    {
        if (!keepWarmup)
        {
            backgroundWarmup?.Cancel();
            upscaleWarmup?.Cancel();
        }
        StopSizeEstimate();
        if (ToolPanel.Visibility != Visibility.Visible)
            return;
        panelRevision++;
        ToolPanel.Visibility = Visibility.Collapsed;
        InputActions.Visibility = Visibility.Visible;
        Hint.Text = DefaultHint;
    }

    private void SetSizeFields(PixelSize? size)
    {
        updatingSize = true;
        OutputWidth.Text = size?.Width.ToString() ?? "";
        OutputHeight.Text = size?.Height.ToString() ?? "";
        ShowPercent();
        updatingSize = false;
        UpdateSizeEstimate();
    }

    private void DigitsOnly(object sender, TextCompositionEventArgs e) => e.Handled = !e.Text.All(char.IsAsciiDigit);

    // The aspect ratio always stays the original's: changing one side updates the other.
    private void WidthChanged(object sender, TextChangedEventArgs e) => OutputSizeChanged(OutputWidth, OutputHeight, true);
    private void HeightChanged(object sender, TextChangedEventArgs e) => OutputSizeChanged(OutputHeight, OutputWidth, false);

    private void OutputSizeChanged(TextBox changed, TextBox other, bool changedIsWidth)
    {
        if (updatingSize)
            return;
        LinkSide(changed, other, changedIsWidth);
        UpdateSizeEstimate();
    }

    private void LinkSide(TextBox changed, TextBox other, bool changedIsWidth)
    {
        if (sourceSize is not PixelSize original || !int.TryParse(changed.Text, out int value) || value is <= 0 or > Converter.MaxSide)
            return;
        double ratio = changedIsWidth ? (double)original.Height / original.Width : (double)original.Width / original.Height;
        updatingSize = true;
        other.Text = Math.Max(1, (int)Math.Round(value * ratio)).ToString();
        ShowPercent();
        updatingSize = false;
    }

    private void PercentChanged(object sender, TextChangedEventArgs e)
    {
        if (updatingSize || sourceSize is not PixelSize original || !int.TryParse(OutputPercent.Text, out int percent) || percent <= 0)
            return;
        updatingSize = true;
        OutputWidth.Text = Math.Max(1, (int)Math.Round(original.Width * percent / 100.0)).ToString();
        OutputHeight.Text = Math.Max(1, (int)Math.Round(original.Height * percent / 100.0)).ToString();
        updatingSize = false;
        UpdateSizeEstimate();
    }

    private void StepPercent(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Up or Key.Down) || !int.TryParse(OutputPercent.Text, out int percent))
            return;
        OutputPercent.Text = Math.Clamp(percent + (e.Key == Key.Up ? 10 : -10), 10, 9999).ToString();
        OutputPercent.SelectAll();
        e.Handled = true;
    }

    // Call with updatingSize on: the field follows the pixels, it doesn't set them.
    private void ShowPercent() => OutputPercent.Text = sourceSize is PixelSize original && int.TryParse(OutputWidth.Text, out int width)
        ? Math.Max(1, (int)Math.Round(100.0 * width / original.Width)).ToString() : "";

    private void StartConversion(bool copy)
    {
        if (Selected<string>(FormatChoices) is not string target)
            return;
        if (!TryConversionSize(out PixelSize? size))
        {
            Hint.Text = $"Enter a width and height between 1 and {Converter.MaxSide} px.";
            OutputWidth.Focus();
            return;
        }
        if (currentFile is not string source)
            return;
        string? destination = ChooseOutput(copy, source, target, "", "Save converted file");
        if (destination is null)
            return;
        ClosePanel();
        Buttons[ConvertTool].Focus();
        string format = target.ToUpperInvariant();
        var cancellation = new CancellationTokenSource();
        RunJob(copy, $"Converting to {format}",
            async () =>
            {
                string output = await Converter.ConvertAsync(source, target, size, destination, cancellationToken: cancellation.Token);
                return (output, System.IO.Path.GetFileName(output));
            }, cancellation);
    }

    private bool TryConversionSize(out PixelSize? size)
    {
        size = null;
        if (OutputWidth.Text.Length == 0 && OutputHeight.Text.Length == 0)
            return true;
        if (!int.TryParse(OutputWidth.Text, out int width) || !int.TryParse(OutputHeight.Text, out int height)
            || width is < 1 or > Converter.MaxSide || height is < 1 or > Converter.MaxSide)
            return false;
        var requested = new PixelSize(width, height);
        if (sourceSize != requested)
            size = requested;
        return true;
    }

    private string? ChooseOutput(bool copy, string source, string target, string suffix, string title)
    {
        if (!copy)
            return AskDestination(source, target, suffix, title);
        try
        {
            return ClipboardExports.NewPath(source, target, suffix);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Hint.Text = "Could not prepare the file to copy.";
            return null;
        }
    }

    // "Save as" dialog suggesting a name next to the original; null if the user cancels.
    private string? AskDestination(string source, string target, string suffix, string title)
    {
        string suggested = SuggestedExportPath(source, target, suffix);
        var picker = new Microsoft.Win32.SaveFileDialog
        {
            Title = title,
            InitialDirectory = System.IO.Path.GetDirectoryName(suggested),
            FileName = System.IO.Path.GetFileName(suggested),
            DefaultExt = "." + target,
            Filter = $"{target.ToUpperInvariant()}|*.{target}",
            AddExtension = true,
            OverwritePrompt = true
        };
        if (ShowPicker(picker) != true)
            return null;
        // "photo.png" typed while saving a JPG would be a JPG with the wrong name, which some programs refuse to open.
        if (Converter.KindOf(picker.FileName) == target)
            return picker.FileName;
        Hint.Text = $"Use the .{target} extension for this format.";
        Shake(Hint);
        return null;
    }

    internal static string SuggestedExportPath(string source, string target, string suffix)
    {
        if (BrowserPhotoImport.IsImportedFile(source) || ClipboardExports.IsTemporaryResult(source))
        {
            string folder = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            if (!Directory.Exists(folder))
                folder = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            source = System.IO.Path.Combine(folder, System.IO.Path.GetFileName(source));
        }
        return Converter.FreeName(source, target, suffix);
    }

    private async void CopyOutput(object sender, RoutedEventArgs e)
    {
        if (lastOutput is string file && File.Exists(file) && !copyingOutput
            && await CopyResultAsync(file, sender == PhotoshopCopyButton) is string note)
            SetResultDetail(note);
    }

    private async System.Threading.Tasks.Task<string?> CopyResultAsync(string file, bool armPhotoshop = false)
    {
        copyingOutput = true;
        CopyButton.IsEnabled = false;
        try
        {
            if (!File.Exists(file))
                return "The result is no longer available to copy.";
            // The plugin receives the mask through its own channel. Illustrator prefers
            // plain text over image data, so never put the transfer URI on the clipboard.
            if (lastPhotoshopTransfer is PhotoshopTransfer transfer)
            {
                (Application.Current as App)?.PhotoshopBridge?.Offer(transfer);
                if (armPhotoshop)
                {
                    SetResultDetail("Preparing the Photoshop mask…");
                    string payload;
                    try { payload = await transfer.PrepareAsync(); }
                    catch (ConversionException error) { return error.Message; }
                    if (lastOutput != file)
                        return null;
                    if (Application.Current is App app && app.ArmPhotoshopShortcut(payload))
                    {
                        Hide();
                        return "Copied · Press Ctrl + V in Photoshop";
                    }
                    return "Open the Winky panel in Photoshop and try again.";
                }
            }

            var data = new DataObject();
            // A huge picture as raw pixels would take gigabytes on the clipboard: it is copied as a file only.
            bool asFile = Converter.IsImage(file) && await Converter.MeasureAsync(file) is PixelSize big
                && (long)big.Width * big.Height > ClipboardExports.MaxPixels;
            if (Converter.IsImage(file) && !asFile)
            {
                var image = await ClipboardExports.ReadImageAsync(file);
                if (image is null)
                    return "Could not copy the image. Try saving it to disk.";
                image.AddTo(data);
            }
            // Keep Explorer paste without WPF also advertising FileName and FileNameW.
            data.SetData(DataFormats.FileDrop, new[] { file }, false);
            if (lastOutput != file)
                return null;
            // Another program may hold the clipboard for a moment: retry before giving up.
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    Clipboard.SetDataObject(data, true);
                    break;
                }
                catch (System.Runtime.InteropServices.COMException) when (attempt < 6)
                {
                    await System.Threading.Tasks.Task.Delay(60 * attempt);
                }
            }
            CopyButton.Content = "✓ Copied";
            Pulse(CopyButton);
            copyReset.Stop();
            copyReset.Start();

            return asFile ? "Copied as a file · Paste it in a folder" : "Copied · Press Ctrl + V to paste";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException
            or System.Runtime.InteropServices.COMException or OutOfMemoryException)
        {
            if (lastOutput != file)
                return null;
            Shake(ResultDetail);
            return "Could not copy. Try Ctrl + C again.";
        }
        finally
        {
            copyingOutput = false;
            CopyButton.IsEnabled = true;
        }
    }

    private async void SaveCopiedOutput(object sender, RoutedEventArgs e)
    {
        if (lastOutput is not string output || !lastOutputIsTemporary || !SaveCopiedButton.IsEnabled || copyingOutput)
            return;
        string source = lastOutputSource ?? output;
        string suggested = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(source)!, System.IO.Path.GetFileName(output));
        string? destination = AskDestination(suggested, Converter.KindOf(output), "", "Save result");
        if (destination is null)
            return;
        if (string.Equals(System.IO.Path.GetFullPath(destination), System.IO.Path.GetFullPath(source), StringComparison.OrdinalIgnoreCase))
        {
            Hint.Text = "Choose a different name from the original.";
            return;
        }
        SaveCopiedButton.IsEnabled = false;
        try
        {
            await ClipboardExports.SaveAsync(output, destination);
            if (recentResult?.File == output)
                recentResult = recentResult with { File = destination, Temporary = false };
            if (lastOutput == output)
            {
                lastOutput = destination;
                lastOutputIsTemporary = false;
                SetResultDetail("Saved to disk");
                bool link = LinkDownloader.IsWebLink(previewSource);
                savedSources.Clear();
                if (!link && currentFile == source && !IsBatch)
                    savedSources.Add(source);
                ShowResultActions(celebrate: true);
                if (!converting)
                    ClearSaved(link && lastOutputSource == source && LinkDownloader.SuggestedSource(previewSource!) == source);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (lastOutput == output)
                Hint.Text = "Could not save the result to this folder.";
        }
        finally
        {
            SaveCopiedButton.IsEnabled = true;
        }
    }
    private async void CompareResult(object sender, RoutedEventArgs e)
    {
        if (lastOutput is not string output || lastOutputSource is not string source)
            return;
        CompareResultButton.IsEnabled = false;
        try
        {
            var preview = await ResultPreview.OpenAsync(source, output, lastPhotoshopTransfer, lastUpscaled, this);
            if (!IsVisible || lastOutput != output)
                return;
            inDialog = true;
            try { preview.Owner = this; preview.ShowDialog(); }
            finally { inDialog = false; }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException
            or ArgumentException or FileFormatException or System.Runtime.InteropServices.COMException or ConversionException
            or InvalidOperationException or OutOfMemoryException)
        {
            if (lastOutput == output)
                Hint.Text = "Preview unavailable for this file.";
        }
        finally
        {
            CompareResultButton.IsEnabled = true;
        }
    }

    private void OpenOutputFolder(object sender, RoutedEventArgs e)
    {
        if (lastOutput is not string file)
            return;
        Hide();
        RevealOutput(file);
    }

    // Work in progress (Convert or Compress): ring around the center, then Copy / Open folder or the error that shakes.
    // ---- Job card: what is happening, how far along, how long is left ----

    private readonly System.Diagnostics.Stopwatch jobTimer = new();
    private readonly System.Windows.Threading.DispatcherTimer jobTick = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private double? jobFraction;          // real progress reported by the engine (0..1), null if unknown
    private double? jobEstimate;          // seconds expected for the whole job, from the panel's estimate
    private double? jobRemaining;         // smoothed, so the countdown doesn't jump around
    private (double Seconds, double Fraction)? jobFirstReport; // pace is measured from here: model loading doesn't count
    private bool jobTimedBar;             // no real progress from the engine: the bar follows the estimate
    private bool jobTicking;
    private bool statusSeen;

    private void BeginJobCard(string title, double? estimateSeconds, bool timedBar)
    {
        if (!jobTicking)
        {
            jobTicking = true;
            jobTick.Tick += (_, _) => RefreshJobCard();
        }
        jobFraction = null;
        jobRemaining = null;
        jobFirstReport = null;
        jobTimedBar = timedBar;
        jobEstimate = estimateSeconds is > 0 ? estimateSeconds : null;
        JobTitle.Text = title.TrimEnd('…', '.');
        JobDetail.Text = "Starting…";
        JobPercent.Text = "";
        JobBar.Width = 0;
        JobCard.Visibility = Visibility.Visible;
        jobTimer.Restart();
        jobTick.Start();
        RefreshJobCard();
        if (Animated && IsVisible)
            FadeIn(JobCard, 0.35, 180);
    }

    private void ReportJob(double? fraction, string? title = null)
    {
        if (title is not null)
            JobTitle.Text = title.TrimEnd('…', '.');
        if (fraction is double value)
        {
            jobFraction = Math.Clamp(value, 0, 1);
            jobFirstReport ??= (jobTimer.Elapsed.TotalSeconds, jobFraction.Value);
        }
        RefreshJobCard();
    }

    private void EndJobCard()
    {
        jobTick.Stop();
        jobTimer.Stop();
        JobSweepShift.BeginAnimation(TranslateTransform.XProperty, null);
        JobSweep.Visibility = Visibility.Collapsed;
        JobCard.Visibility = Visibility.Collapsed;
    }

    private void RefreshJobCard()
    {
        if (JobCard.Visibility != Visibility.Visible)
            return;
        double elapsed = jobTimer.Elapsed.TotalSeconds;
        double? shown = jobFraction;
        double? remaining = null;
        if (jobFraction is double done && jobFirstReport is var (since, from)
            && done - from >= 0.03 && elapsed - since >= 0.8)
            remaining = (elapsed - since) * (1 - done) / (done - from);
        else if (jobEstimate is double total && jobFraction is null)
        {
            // Past the estimate there is nothing honest to count down: show the time spent instead.
            remaining = elapsed < total + 2 ? total - elapsed : null;
            if (remaining is null)
                jobRemaining = null;
            // No real progress from the engine (Remove background): the bar follows the estimate, never reaching the end.
            if (jobTimedBar)
                shown = Math.Min(0.92, elapsed / total);
        }
        if (remaining is double next)
            jobRemaining = jobRemaining is double before && jobFraction is not null ? before * 0.6 + next * 0.4 : next;

        bool known = shown is not null;
        double width = JobTrack.ActualWidth;
        JobBar.Width = known && width > 0 ? Math.Max(6, width * shown!.Value) : 0;
        JobPercent.Text = jobFraction is double real && real < 1 ? $"{(int)(real * 100)}%" : "";
        if (!known && JobSweep.Visibility != Visibility.Visible && width > 0 && Animated)
        {
            JobSweep.Visibility = Visibility.Visible;
            JobSweepShift.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(-JobSweep.Width, width, TimeSpan.FromMilliseconds(1100)) { RepeatBehavior = RepeatBehavior.Forever });
        }
        else if (known && JobSweep.Visibility == Visibility.Visible)
        {
            JobSweepShift.BeginAnimation(TranslateTransform.XProperty, null);
            JobSweep.Visibility = Visibility.Collapsed;
        }

        if (jobCancellation?.IsCancellationRequested == true)
            return; // keeps "Canceling…"
        string spent = FormatDuration(elapsed);
        JobDetail.Text = jobFraction >= 1 ? "Almost done"
            : jobRemaining is double left ? (left < 1.5 ? "Almost done" : $"About {FormatDuration(left)} left")
            : elapsed < 1 ? "Starting…" : $"{spent} elapsed";
    }

    private static string FormatDuration(double seconds)
    {
        int total = Math.Max(1, (int)Math.Round(seconds));
        return total < 60 ? $"{total} s" : $"{total / 60} min {total % 60:00} s";
    }

    // The summary is "name · details": the name is already the card's title, the rest goes on the line below.
    private void SetResultDetail(string? summary)
    {
        string? name = System.IO.Path.GetFileName(lastOutput);
        string? detail = summary;
        if (summary is not null && name is { Length: > 0 })
            detail = summary == name ? null : summary.StartsWith(name + " · ", StringComparison.Ordinal) ? summary[(name.Length + 3)..] : summary;
        ResultDetail.Text = detail;
        ResultDetail.Visibility = string.IsNullOrEmpty(detail) ? Visibility.Collapsed : Visibility.Visible;
    }

    // The status under the palette belongs to the moment it was produced: when Winky opens again it starts clean.
    // Files stay; the result is still one click away in the tray ("Last result").
    private void ClearFinishedStatus()
    {
        if (converting || copyingOutput)
            return;
        ResultActions.Visibility = Visibility.Collapsed;
        lastOutput = null;
        lastOutputIsTemporary = false;
        lastPhotoshopTransfer = null;
        copyReset.Stop();
        CopyButton.Content = "Copy";
        if (!ToolPanel.IsVisible)
            Hint.Text = DefaultHint;
    }

    // X on the result card: same as reopening Winky, the result stays in the tray ("Last result").
    private void DismissResult(object sender, RoutedEventArgs e) => ClearFinishedStatus();

    // Messages under the palette close with their X, or by themselves after a few seconds.
    private readonly System.Windows.Threading.DispatcherTimer hintTimeout = new() { Interval = TimeSpan.FromSeconds(6) };
    private void DismissHint(object sender, RoutedEventArgs e)
    {
        hintTimeout.Stop();
        Hint.Text = DefaultHint;
    }

    // Anonymous community count (when enabled, see LivePresence): the tool and the type of file, never its name.
    private void RecordProcessed(string? source, string output)
    {
        string tool = jobTool switch
        {
            CompressTool => "compress",
            DownloadTool => "download",
            BackgroundTool => "background",
            UpscaleTool => "upscale",
            _ => "convert"
        };
        string kind = jobTool == DownloadTool
            ? (System.IO.Path.GetExtension(output).Equals(".mp3", StringComparison.OrdinalIgnoreCase) ? "audio" : "video")
            : source is not null && Converter.IsVideo(source) ? "video" : "photo";
        LivePresence.Record(tool, kind);
    }

    private async void RunJob(bool copy, string busyText, Func<System.Threading.Tasks.Task<(string Output, string Summary)>> work,
        CancellationTokenSource? cancellation = null, double? estimateSeconds = null, bool timedBar = false)
    {
        if (converting || (currentFile is null && !LinkDownloader.IsWebLink(previewSource)))
        {
            cancellation?.Dispose();
            return;
        }
        converting = true;
        jobTool = activeTool;
        UpdateInputActions();
        string? jobSource = currentFile ?? (LinkDownloader.IsWebLink(previewSource) ? LinkDownloader.SuggestedSource(previewSource!) : null);
        jobCancellation = cancellation;
        ResultActions.Visibility = Visibility.Collapsed;
        var previousResult = (lastOutput, lastOutputIsTemporary, lastOutputSource, lastPhotoshopTransfer, lastUpscaled);
        lastOutput = null;
        lastOutputIsTemporary = false;
        lastPhotoshopTransfer = null;
        Hint.Text = DefaultHint;
        BeginJobCard(busyText, estimateSeconds, timedBar);
        if (cancellation is not null)
        {
            CancelJobButton.IsEnabled = true;
            CancelJobButton.Visibility = Visibility.Visible;
            CancelJobButton.Focus();
        }
        string message;
        InputActions.Visibility = Visibility.Collapsed;
        StartProgress();
        try
        {
            var (output, summary) = await work();
            // A batch reports each saved file itself (ExportBatch); a single job counts here, once.
            if (!Directory.Exists(output))
                RecordProcessed(jobSource, output);
            lastOutput = output;
            lastOutputIsTemporary = copy;
            lastOutputSource = jobSource;
            lastUpscaled = jobTool == UpscaleTool;
            recentResult = new RecentResult(output, copy, jobSource, lastPhotoshopTransfer, lastUpscaled);
            jobCancellation = null;
            CancelJobButton.Visibility = Visibility.Collapsed;
            message = copy ? $"Ready: {summary}" : Directory.Exists(output) ? summary : $"Saved: {summary}";
            CopyButton.Content = "Copy";
            SetResultDetail(summary);
            if (copy)
            {
                // A large image takes a moment to go on the clipboard: the card keeps saying so until it's there.
                ReportJob(1, "Copying to the clipboard");
                // The stats stay on the card; a plain copy only adds "Copied", other notes (Photoshop, errors) replace them.
                string? copied = await CopyResultAsync(output);
                if (copied is not null)
                {
                    message = copied;
                    if (copied == "Copied · Press Ctrl + V to paste" && ResultDetail.Visibility == Visibility.Visible)
                        ResultDetail.Text += " · Copied";
                    else
                        SetResultDetail(copied);
                }
            }
            EndJobCard();
            StopProgress(true);
            ShowResultActions(celebrate: true);
        }
        catch (ConversionException error)
        {
            message = error.Message;
            converting = false;
            EndJobCard();
            StopProgress(false);
            Hint.Text = message;
            Shake(Hint);
        }
        catch (OperationCanceledException) when (cancellation?.IsCancellationRequested == true)
        {
            message = "Processing canceled";
            EndJobCard();
            StopProgress(false);
            Hint.Text = message;
        }
        catch (Exception error)
        {
            // Safety net: an error no engine expected still ends with a message here, and the previous result comes back.
            App.LogError(error);
            message = error switch
            {
                OutOfMemoryException => "Not enough memory for this file.",
                IOException or UnauthorizedAccessException => "Could not read or write the file. Close it in other programs and try again.",
                _ => "Something went wrong. The details are in errors.log."
            };
            EndJobCard();
            StopProgress(false);
            Hint.Text = message;
            Shake(Hint);
        }
        finally
        {
            // First of all: if drawing fails below (graphics lost), Winky must still know the job is over.
            converting = false;
            jobCancellation = null;
            EndJobCard();
            if (cancellation is not null)
            {
                cancellation.Dispose();
                if (IsActive && lastOutput is null)
                    Buttons[activeTool].Focus();
                CancelJobButton.Visibility = Visibility.Collapsed;
            }
            InputActions.Visibility = Visibility.Visible;
            UpdateInputActions();
        }
        bool succeeded = lastOutput is not null;
        if (succeeded && !copy)
        {
            bool link = currentFile is null;
            if (!IsBatch && !link)
            {
                savedSources.Clear();
                savedSources.Add(currentFile!);
            }
            ClearSaved(link);
        }
        if (!succeeded && previousResult.lastOutput is string previous && (File.Exists(previous) || Directory.Exists(previous)))
        {
            (lastOutput, lastOutputIsTemporary, lastOutputSource, lastPhotoshopTransfer, lastUpscaled) = previousResult;
            ShowResultActions(previous: true);
        }
        if (!IsVisible)
            statusSeen = false;
        if (!IsVisible && Application.Current is App app)
            app.Notify(message, succeeded ? lastOutput : null);
    }

    internal static void RevealOutput(string file)
    {
        if (Directory.Exists(file))
            System.Diagnostics.Process.Start("explorer.exe", $"\"{file}\"");
        else if (File.Exists(file))
            System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{file}\"");
    }

    private void PasteLink()
    {
        string text;
        try
        {
            var data = Clipboard.GetDataObject();
            if (data?.GetData(DataFormats.FileDrop) is string[] paths && paths.Any(Directory.Exists))
            {
                SetFiles(paths);
                return;
            }
            if (TryImportBrowserPhoto(data))
                return;
            text = Clipboard.GetText();
        }
        catch (Exception error) when (error is UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            Hint.Text = "Clipboard unavailable. Try again.";
            return;
        }
        SetDownloadLink(text);
    }

    internal void SetDownloadLink(string text)
    {
        text = text.Trim();
        // "youtube.com/watch?v=…" or "www.tiktok.com/…" as typed: the https:// is implied.
        if (!text.Contains("://", StringComparison.Ordinal) && Regex.IsMatch(text, @"\A[\w-]+(\.[\w-]+)+(:\d+)?([/?#]\S*)?\z"))
            text = "https://" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var link) || !LinkDownloader.IsWebLink(link))
        {
            Hint.Text = "Enter a valid URL starting with https:// or http://.";
            return;
        }
        if (converting || copyingOutput)
        {
            Hint.Text = BusyWait;
            return;
        }
        if (link.IdnHost is "photos.google.com" or "photos.app.goo.gl")
        {
            Hint.Text = "Open the image in Google Photos and drag it here, or copy it and press Ctrl + V.";
            return;
        }

        browserImport?.Cancel();
        ClosePanel();
        inspectRevision++;
        mediaFiles.Clear();
        checkedFiles.Clear();
        folderOf.Clear();
        fileTraits.Clear();
        previewThumbs.Clear();
        RenderMediaPreviews();
        ResultActions.Visibility = Visibility.Collapsed;
        currentFile = null;
        batchFiles = Array.Empty<string>();
        UpdateMediaSectors();
        lastOutput = null;
        lastOutputIsTemporary = false;
        lastPhotoshopTransfer = null;
        Hint.Text = DefaultHint;
        toolWaitingForFile = null;
        HubTitle.Text = link.Host;
        ShowMedia(link, link.Host);
        HubHint.Text = "Link pasted";
        UpdateDropCue();
        UpdateInputActions();
        ShowDownloadPanel();
    }

    private MediaElement? videoPreview;

    private MediaElement EnsureVideoPreview()
    {
        if (videoPreview is not null)
            return videoPreview;
        var player = new MediaElement
        {
            LoadedBehavior = MediaState.Manual,
            UnloadedBehavior = MediaState.Close,
            IsMuted = true,
            Stretch = Stretch.UniformToFill
        };
        player.MediaOpened += VideoOpened;
        player.MediaFailed += VideoFailed;
        player.MediaEnded += LoopVideo;
        PreviewSurface.Children.Insert(1, player);
        videoPreview = player;
        return player;
    }

    private void ClearPreview()
    {
        previewPaused = false;
        TogglePreviewButton.Visibility = Visibility.Collapsed;
        TogglePreviewButton.Content = "Pause preview";
        pendingImage = null;
        previewSource = null;
        if (videoPreview is not null)
        {
            videoPreview.Close();
            videoPreview.Source = null;
        }
        PhotoPreview.Source = null;
        HubPrompt.Visibility = Visibility.Visible;
        PreviewSurface.Visibility = Visibility.Collapsed;
    }

    private void ShowMedia(Uri source, string label)
    {
        ClearPreview();
        previewSource = source;
        PreviewLabel.Text = label;
        string extension = System.IO.Path.GetExtension(source.IsFile ? source.LocalPath : source.AbsolutePath).ToLowerInvariant();
        if (source.IsFile && VideoExtensions.Contains(extension))
        {
            var player = EnsureVideoPreview();
            player.Source = source;
            player.Play();
            return;
        }

        // SVGs are often logos: they are shown whole instead of cropped to fill the circle.
        PhotoPreview.Stretch = extension == ".svg" ? Stretch.Uniform : Stretch.UniformToFill;
        if (extension == ".svg" && source.IsFile)
        {
            try
            {
                PhotoPreview.Source = Converter.RenderSvg(source.LocalPath, null, 512);
                RevealPreview();
            }
            catch (Exception error) when (error is ConversionException or System.Xml.XmlException or IOException or ArgumentException)
            {
                RestorePrompt();
            }
            return;
        }

        Uri? thumbnail = YouTubeThumbnail(source);
        if (thumbnail is null && (!source.IsFile || !ImageExtensions.Contains(extension) || extension == ".svg"))
            return;

        try
        {
            if (source.IsFile)
            {
                // Upright, as phones mean it to be seen, and the largest picture of an icon.
                ShowPhoto(ResultPreview.Load(source.LocalPath, null, 768));
                return;
            }
            var image = new BitmapImage();
            pendingImage = image;
            image.DownloadCompleted += (_, _) =>
            {
                if (pendingImage == image && previewSource == source)
                    ShowPhoto(image);
            };
            image.DownloadFailed += (_, _) => PreviewFailed(image);
            image.DecodeFailed += (_, _) => PreviewFailed(image);
            image.BeginInit();
            image.DecodePixelWidth = 512;
            image.CacheOption = BitmapCacheOption.OnDemand;
            image.UriSource = thumbnail;
            image.EndInit();
            if (!image.IsDownloading && pendingImage == image)
                ShowPhoto(image);
        }
        // A damaged photo raises FileFormatException, which is not an IOException; InspectFiles then says "Can't read".
        catch (Exception error) when (error is IOException or NotSupportedException or ArgumentException
            or FileFormatException or OverflowException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException
            or InvalidOperationException or OutOfMemoryException)
        {
            pendingImage = null;
        }
    }

    private static Uri? YouTubeThumbnail(Uri link)
    {
        if (link.IsFile)
            return null;
        string? id = link.IdnHost.ToLowerInvariant() switch
        {
            "youtu.be" => link.AbsolutePath.Trim('/'),
            "youtube.com" or "www.youtube.com" or "m.youtube.com" when link.AbsolutePath == "/watch" =>
                Regex.Match(link.Query, @"(?:[?&])v=([^&]+)").Groups[1].Value,
            "youtube.com" or "www.youtube.com" or "m.youtube.com" when link.AbsolutePath.StartsWith("/shorts/", StringComparison.Ordinal) =>
                link.AbsolutePath[8..].Trim('/'),
            _ => null
        };
        return id is not null && Regex.IsMatch(id, @"\A[A-Za-z0-9_-]{11}\z")
            ? new Uri($"https://i.ytimg.com/vi/{id}/hqdefault.jpg") : null;
    }

    private void ShowPhoto(BitmapSource image)
    {
        PhotoPreview.Source = image;
        RevealPreview();
    }

    private void RevealPreview()
    {
        HubPrompt.Visibility = Visibility.Hidden;
        PreviewSurface.Visibility = Visibility.Visible;
        if (SystemParameters.ClientAreaAnimation)
            PreviewSurface.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)));
    }

    private void PreviewFailed(BitmapImage image)
    {
        if (pendingImage != image)
            return;
        pendingImage = null;
        RestorePrompt();
    }

    private void VideoOpened(object sender, RoutedEventArgs e)
    {
        if (videoPreview?.Source is null)
            return;
        RevealPreview();
        // In the palette the preview is a round thumbnail: the "Pause preview" button ended up outside the glass,
        // detached from everything. It isn't shown there; with Windows "reduce animations" the thumbnail stays still.
        TogglePreviewButton.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        if (compact && !Animated && !previewPaused)
            ToggleVideoPreview(this, e);
    }

    private void ToggleVideoPreview(object sender, RoutedEventArgs e)
    {
        if (videoPreview?.Source is null)
            return;
        previewPaused = !previewPaused;
        if (previewPaused)
            videoPreview.Pause();
        else
            videoPreview.Play();
        TogglePreviewButton.Content = previewPaused ? "Play preview" : "Pause preview";
    }

    private void VideoFailed(object? sender, ExceptionRoutedEventArgs e)
    {
        if (videoPreview?.Source is not null)
            RestorePrompt();
    }

    private void RestorePrompt()
    {
        TogglePreviewButton.Visibility = Visibility.Collapsed;
        PreviewSurface.Visibility = Visibility.Collapsed;
        HubPrompt.Visibility = Visibility.Visible;
        if (!ToolPanel.IsVisible && !converting)
            Hint.Text = "Preview unavailable";
    }

    private void LoopVideo(object sender, RoutedEventArgs e)
    {
        if (videoPreview is null)
            return;
        videoPreview.Position = TimeSpan.Zero;
        if (IsVisible && !previewPaused)
            videoPreview.Play();
    }

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int width, int height, uint flags);
}





