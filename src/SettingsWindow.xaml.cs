using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace Winky;

public partial class SettingsWindow : Window
{
    private (Color Background, Color Accent, double Gradient)? chromeColors;
    private double Gradient => GradientSlider.Value / 100;
    private readonly Func<WheelTheme, string?> saveSettings;
    private OpeningShortcut shortcut;
    private OpeningShortcut screenshot;
    private bool forScreenshot;
    private Color background;
    private Color accent;
    private bool editingAccent = true;
    private bool updatingHex;
    private bool validHex = true;
    private bool capturing;
    private bool upscaleOnCpu;
    private bool cutoutOnCpu;
    private double hue;
    private double saturation;
    private double value;
    private readonly List<SavedStyle> styles;
    private readonly List<(Button Card, SavedStyle Style, Path Check)> styleCards = new();
    private SavedStyle? preferredStyle;
    private BitmapSource? darkBackdrop;
    private BitmapSource? lightBackdrop;
    private bool lightPreview;
    private bool appearanceBuilt;

    internal SettingsWindow(WheelTheme theme, Func<WheelTheme, string?> saveSettings, LivePresence? presence = null)
    {
        this.saveSettings = saveSettings;
        shortcut = theme.EffectiveShortcut;
        screenshot = theme.EffectiveScreenshot;
        WheelTheme.TryColor(theme.Background, out background);
        WheelTheme.TryColor(theme.Accent, out accent);
        styles = (theme.Styles ?? Array.Empty<SavedStyle>())
            .Where(style => WheelTheme.TryColor(style.Background, out _) && WheelTheme.TryColor(style.Accent, out _))
            .Take(WheelTheme.MaxStyles).ToList();
        InitializeComponent();
        Resources.MergedDictionaries.Add(new ResourceDictionary());
        // the global shortcut is only paused while this window records one
        Closed += (_, _) =>
        {
            Capturing = false;
            StopLiveDot();
            foreach (var running in counting.Values)
                System.Windows.Media.CompositionTarget.Rendering -= running;
            counting.Clear();
            WindowGlass.SetDesktop(null);
            GlassPreviewScene.SetDesktop(null);
            GlassSample.Source = null;
            darkBackdrop = null;
            lightBackdrop = null;
            OverlayGlass.ReleaseCaptureResources();
            ScreenBehind.Release();
        };
        Deactivated += (_, _) =>
        {
            if (!Capturing)
                return;
            Capturing = false;
            RenderShortcut();
            UpdateStatus();
        };
        foreach (var button in new[] { ChangeShortcut, ChangeScreenshot })
            button.LostKeyboardFocus += (_, _) =>
            {
                if (!Capturing) return;
                Capturing = false;
                RenderShortcut();
                UpdateStatus();
            };
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        StartupSwitch.IsChecked = Startup.IsEnabled;
        HideOnBlurSwitch.IsChecked = theme.HideOnBlur;
        AutoClearSwitch.IsChecked = theme.AutoClear;
        PointerImageSwitch.IsChecked = theme.PointerImage;
        LargeTextSwitch.IsChecked = theme.LargeText;
        SpeakSwitch.IsChecked = theme.Speak;
        if (theme.LargeText)
        {
            double zoom = Math.Clamp(SystemParameters.WorkArea.Width / 900, 1, 1.25);
            Width = Math.Min(900 * zoom, SystemParameters.WorkArea.Width);
            Height = Math.Min(720 * zoom, SystemParameters.WorkArea.Height);
            ((Grid)Content).LayoutTransform = new ScaleTransform(zoom, zoom);
        }
        SpeechFeedback.Attach(this, () => SpeakSwitch.IsChecked == true);
        SpeakSwitch.Checked += (_, _) => SpeechFeedback.Say("Spoken feedback on");
        SpeakSwitch.Unchecked += (_, _) => SpeechFeedback.Stop();
        PresenceSwitch.IsChecked = theme.MayShare;
        paletteSize = theme.PaletteSize;
        foreach (RadioButton choice in SizeChoices.Children)
            choice.IsChecked = Math.Abs(double.Parse((string)choice.Tag, System.Globalization.CultureInfo.InvariantCulture) - paletteSize) < .01;
        Loaded += (_, _) => ShowPaletteSizeHelp();
        PresenceSwitch.IsEnabled = presence?.IsConfigured == true;
        if (presence is not null)
        {
            var periods = new[] { PeriodHour, PeriodDay, PeriodMonth, PeriodAll };
            string shownPeriod = "all";
            void ShowPresence()
            {
                string period = (string)(periods.FirstOrDefault(p => p.IsChecked == true) ?? PeriodAll).Tag;
                bool periodChanged = period != shownPeriod;
                shownPeriod = period;

                LiveDot.Visibility = presence.Online is null ? Visibility.Collapsed : Visibility.Visible;
                // A live count is shown big, like the photos; a status message stays at reading size.
                if (presence.Online is int online)
                {
                    PresenceStatus.FontSize = 44;
                    PresenceUnit.Visibility = Visibility.Visible;
                    PresenceUnit.Text = online == 1 ? "person using Winky" : "people using Winky";
                    CountTo(PresenceStatus, online, n => n.ToString("N0", System.Globalization.CultureInfo.GetCultureInfo("en-US")), pulse: true);
                }
                else
                {
                    StopCount(PresenceStatus);
                    counts.Remove(PresenceStatus);
                    PresenceStatus.FontSize = 15;
                    PresenceUnit.Visibility = Visibility.Collapsed;
                    PresenceStatus.Text = presence.Status;
                }

                long? files = presence.Files?.GetValueOrDefault(period);
                ProcessedBlock.Visibility = files is null ? Visibility.Collapsed : Visibility.Visible;
                if (files is long value)
                {
                    long before = counts.TryGetValue(ProcessedStatus, out var old) ? old : value;
                    CountTo(ProcessedStatus, value, n => n.ToString("N0", System.Globalization.CultureInfo.GetCultureInfo("en-US")), pulse: !periodChanged);
                    // A new arrival (not a switch of period) shows how many files just came in.
                    if (!periodChanged && value > before)
                        ShowDelta(value - before);
                }
            }
            foreach (var period in periods)
                period.Checked += (_, _) => ShowPresence();
            LiveDot.IsVisibleChanged += (_, _) => { if (LiveDot.IsVisible) BreatheLiveDot(); else StopLiveDot(); };
            if (LiveDot.IsVisible)
                BreatheLiveDot();
            ShowPresence();
            presence.Changed += ShowPresence;
            Closed += (_, _) => presence.Changed -= ShowPresence;
        }
        var version = typeof(SettingsWindow).Assembly.GetName().Version;
        VersionText.Text = AboutVersion.Text = $"Version {version?.ToString(3) ?? "1.0.0"}";
        AboutVersion.Text += " · Photo and video tools for Windows";
        RenderCredits();
        GradientSlider.Value = Math.Round(Math.Clamp(theme.Gradient, 0, 1) * 100); // before the window takes its colors
        LoadColor();
        RenderShortcut();
        upscaleOnCpu = theme.UpscaleOnCpu;
        cutoutOnCpu = theme.EffectiveCutoutOnCpu;
        RenderDevices();
        GlassSlider.Value = Math.Round(Math.Clamp(theme.GlassStrength, 0, 1) * 100);
        TintSlider.Value = Math.Round(Math.Clamp(theme.Tint, 0, 1) * 100);
        EdgeSlider.Value = Math.Round(Math.Clamp(theme.EdgeLight, 0, 1) * 100);
        ShadowSlider.Value = Math.Round(Math.Clamp(theme.Shadow, 0, 1) * 100);
        CornersSlider.Value = Math.Round(Math.Clamp(theme.Corners, 0, 1) * 100);
        lookReady = true;
        ReadLook();
        Loaded += (_, _) => WatchChanges();
        StyleEditor.IsVisibleChanged += (_, _) => ShowSaveLabel();
        GlassPreview.SizeChanged += (_, _) => UpdateGlassPreviewGeometry();
        GlassPreviewTint.SizeChanged += (_, _) => UpdateGlassPreviewGeometry();
        GlassPreviewTint.IsVisibleChanged += (_, _) => UpdateGlassPreviewGeometry();
    }

    // Defer building the Appearance preview bitmap, style cards and quick colors until the user opens that tab.
    private void EnsureAppearanceBuilt()
    {
        if (appearanceBuilt)
            return;
        appearanceBuilt = true;
        RenderQuickColors();
        RenderStyles();
        darkBackdrop = GlassSampleScene(light: false);
        GlassSample.Source = darkBackdrop;
        GlassPreviewScene.SetDesktop(darkBackdrop);
        BuildPreviewTools();
        UpdateGlassPreviewColors();
        UpdateStyleSelection();
        UpdateGlassPreviewGeometry();
    }

    private double glassStrength;
    private bool lookReady;

    private void LookChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!lookReady)
            return;
        ReadLook();
        if (sender == GradientSlider)
        {
            UpdateChrome();
            UpdateGlassPreviewColors();
        }
        GlassPreviewTint.UpdateLayout(); // new corners leave it unarranged, and its glass would keep the old ones
        UpdateGlassPreviewGeometry();
        glassTune.Stop();
        glassTune.Start();
        UpdateWindowTint();
        UpdateStyleSelection();
    }

    private StyleLook CurrentLook => new(GlassSlider.Value / 100, TintSlider.Value / 100, Gradient, EdgeSlider.Value / 100,
        ShadowSlider.Value / 100, CornersSlider.Value / 100);

    private static StyleLook LookOf(SavedStyle style) => style.Look ?? Factory.Look;

    // Colors and sliders together: a style never keeps the glass or the corners of the one before.
    private void ShowStyle(string backgroundHex, string accentHex, StyleLook look)
    {
        static double Percent(double value) => Math.Round(Math.Clamp(value, 0, 1) * 100);
        lookReady = false; // one refresh at the end instead of one for each slider
        GlassSlider.Value = Percent(look.Glass);
        TintSlider.Value = Percent(look.Tint);
        EdgeSlider.Value = Percent(look.EdgeLight);
        GradientSlider.Value = Percent(look.Gradient);
        ShadowSlider.Value = Percent(look.Shadow);
        CornersSlider.Value = Percent(look.Corners);
        lookReady = true;
        WheelTheme.TryColor(backgroundHex, out background);
        WheelTheme.TryColor(accentHex, out accent);
        LoadColor();
        LookChanged(this, new RoutedPropertyChangedEventArgs<double>(0, 0));
    }

    private void PercentFocus(object sender, KeyboardFocusChangedEventArgs e) => ((TextBox)sender).SelectAll();

    // The first click selects the number, so typing replaces it; the next ones place the caret.
    private void PercentClick(object sender, MouseButtonEventArgs e)
    {
        var box = (TextBox)sender;
        if (box.IsKeyboardFocusWithin)
            return;
        box.Focus();
        e.Handled = true;
    }

    private void PercentLeave(object sender, KeyboardFocusChangedEventArgs e) => CommitPercent((TextBox)sender);

    // Enter keeps the number and Esc puts the old one back: neither presses Apply or Cancel.
    private void PercentKey(object sender, KeyEventArgs e)
    {
        var box = (TextBox)sender;
        if (e.Key is Key.Up or Key.Down && box.Tag is Slider slider)
            slider.Value += e.Key == Key.Up ? 1 : -1;
        else if (e.Key == Key.Enter)
            CommitPercent(box);
        else if (e.Key == Key.Escape)
            ShowPercents();
        else
            return;
        box.SelectAll();
        e.Handled = true;
    }

    private void CommitPercent(TextBox box)
    {
        if (box.Tag is Slider slider && int.TryParse(box.Text.Trim().TrimEnd('%').Trim(), out int value))
            slider.Value = Math.Clamp(value, 0, 100);
        ShowPercents();
    }

    private void ReadLook()
    {
        glassStrength = GlassSlider.Value / 100;
        ShowPercents();
        TintSlider.IsEnabled = EdgeSlider.IsEnabled = TintValue.IsEnabled = EdgeValue.IsEnabled = glassStrength > 0; // nothing to tint or light without glass
        TintSlider.Opacity = TintValue.Opacity = EdgeSlider.Opacity = EdgeValue.Opacity = glassStrength > 0 ? 1 : .4;
        UpdateGlassPreviewTint();
        UpdateResetLook();
    }

    private void ShowPercents()
    {
        GlassValue.Text = GlassSlider.Value == 0 ? "Off" : $"{GlassSlider.Value:0}%";
        TintValue.Text = $"{TintSlider.Value:0}%";
        GradientValue.Text = $"{GradientSlider.Value:0}%";
        EdgeValue.Text = $"{EdgeSlider.Value:0}%";
        ShadowValue.Text = $"{ShadowSlider.Value:0}%";
        CornersValue.Text = $"{CornersSlider.Value:0}%";
    }

    private static readonly WheelTheme Factory = WheelTheme.Default;

    private void UpdateResetLook() => ResetLookButton.IsEnabled = FormatHex(background) != Factory.Background || FormatHex(accent) != Factory.Accent
        || GlassSlider.Value != Math.Round(Factory.GlassStrength * 100) || TintSlider.Value != Math.Round(Factory.Tint * 100)
        || GradientSlider.Value != Math.Round(Factory.Gradient * 100) || EdgeSlider.Value != Math.Round(Factory.EdgeLight * 100) || ShadowSlider.Value != Math.Round(Factory.Shadow * 100)
        || CornersSlider.Value != Math.Round(Factory.Corners * 100);

    // Factory look, in the preview: like any other change it only counts after Apply.
    private void ResetLook(object sender, RoutedEventArgs e)
    {
        preferredStyle = null;
        ShowStyle(Factory.Background, Factory.Accent, Factory.Look);
        ReportStatus("Factory look restored.");
    }

    // Glass preview: a fake colorful scene behind a box with the same tint and the same engine as the palette.
    private void UpdateGlassPreviewTint()
    {
        if (!lookReady || !appearanceBuilt)
            return;
        // The palette's glass mixes the tint in itself, under its highlights.
        var color = background;
        double strength = glassStrength, tint = TintSlider.Value / 100, shadow = ShadowSlider.Value / 100;
        bool glass = strength > 0;
        GlassPreviewScene.Visibility = glass ? Visibility.Visible : Visibility.Hidden;
        double corners = WheelTheme.CornerScale(CornersSlider.Value / 100);
        GlassPreviewTint.CornerRadius = new CornerRadius(19 * corners);
        PreviewDropRow.CornerRadius = new CornerRadius(10 * corners);
        foreach (Border tool in PreviewTools.Children)
            tool.CornerRadius = PreviewDropRow.CornerRadius;
        GlassPreviewTint.Background = glass ? Brushes.Transparent : WheelTheme.Sweep(WheelTheme.Shades(color, Gradient));
        GlassPreviewTint.BorderBrush = glass ? Brushes.Transparent : new SolidColorBrush(Mix(color, WheelTheme.Ink(color), .33));
        GlassPreviewTint.Effect = glass || shadow == 0 ? null
            : new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 20, ShadowDepth = 5, Direction = 270, Opacity = .6 * shadow };
        GlassPreviewScene.Tint = light => WheelTheme.GlassTint(color, strength, light, tint);
        GlassPreviewScene.Edge = EdgeSlider.Value / 100;
        GlassPreviewScene.Shadow = shadow;
        GlassPreviewScene.Gradient = Gradient;
        GlassPreviewScene.SetStrength(strength);
        GlassPreviewScene.Retint();
    }

    private void UpdateGlassPreviewColors()
    {
        UpdateGlassPreviewTint();
        var ink = WheelTheme.Ink(background);
        GlassPreviewTint.Resources["PreviewInk"] = FrozenBrush(ink);
        GlassPreviewTint.Resources["PreviewAccentInk"] = FrozenBrush(WheelTheme.Ink(accent));
        PreviewDropRow.Background = FrozenBrush(Color.FromArgb(20, ink.R, ink.G, ink.B));
        PreviewDropRow.BorderBrush = FrozenBrush(Color.FromArgb(60, ink.R, ink.G, ink.B));
        if (PreviewTools.Children.Count > 0)
            ((Border)PreviewTools.Children[0]).Background = WheelTheme.Sweep(WheelTheme.AccentShades(accent, Gradient));
    }

    private void BuildPreviewTools()
    {
        foreach (var (label, icon) in Overlay.ToolList)
        {
            string ink = PreviewTools.Children.Count == 0 ? "PreviewAccentInk" : "PreviewInk"; // the first one is shown selected
            var glyph = new Path { Data = Geometry.Parse(icon), Width = 15, Height = 15, Stretch = Stretch.Uniform, StrokeThickness = 1.8, Margin = new Thickness(10, 0, 11, 0) };
            glyph.SetResourceReference(Shape.StrokeProperty, ink);
            var name = new TextBlock { Text = label, FontSize = 13, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
            name.SetResourceReference(TextBlock.ForegroundProperty, ink);
            var row = new DockPanel();
            row.Children.Add(glyph);
            row.Children.Add(name);
            PreviewTools.Children.Add(new Border { Height = 29, Margin = new Thickness(0, 1, 0, 1), Child = row });
        }
        UpdateGlassPreviewColors();
    }

    private void UpdateGlassPreviewGeometry()
    {
        if (!GlassPreviewTint.IsVisible || !GlassPreviewTint.IsArrangeValid || GlassPreviewTint.ActualWidth <= 0)
            return;
        var bounds = GlassPreviewTint.TransformToAncestor(GlassPreview).TransformBounds(new Rect(GlassPreviewTint.RenderSize));
        var surface = new OverlayGlass.Surface(bounds, GlassPreviewTint.CornerRadius.TopLeft * PreviewZoom.ScaleX);
        GlassPreviewScene.Update(surface, new OverlayGlass.Surface(Rect.Empty, 0));
    }

    private void ResizeGlassPreview(object sender, SizeChangedEventArgs e)
    {
        GlassPreview.Clip = new RectangleGeometry(new Rect(e.NewSize), 8, 8);
        PreviewZoom.ScaleX = PreviewZoom.ScaleY = Math.Clamp((e.NewSize.Width - 20) / GlassPreviewTint.Width, .3, .8);
    }

    private void ResizeAppearance(object sender, SizeChangedEventArgs e)
    {
        double width = e.NewSize.Width;
        Presets.Columns = CustomStyles.Columns = width >= 480 ? 4 : width >= 345 ? 3 : 2;
    }

    private void ChangePreviewBackdrop(object sender, RoutedEventArgs e)
    {
        lightPreview = !lightPreview;
        var sample = lightPreview ? lightBackdrop ??= GlassSampleScene(light: true) : darkBackdrop!;
        GlassSample.Source = sample;
        GlassPreviewScene.Refresh(sample);
        PreviewBackdropButton.Content = lightPreview ? "Dark backdrop" : "Light backdrop";
    }

    private static BitmapSource GlassSampleScene(bool light)
    {
        const int width = 400, height = 236;
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var backdrop = new LinearGradientBrush(light ? Color.FromRgb(238, 222, 209) : Color.FromRgb(22, 16, 36),
                light ? Color.FromRgb(255, 246, 232) : Color.FromRgb(55, 33, 75), 33);
            dc.DrawRectangle(backdrop, null, new Rect(0, 0, width, height));
            var curve = new SolidColorBrush(light ? Color.FromRgb(188, 145, 161) : Color.FromRgb(125, 86, 175));
            for (int i = -4; i < 17; i++)
            {
                double offset = i * 19;
                var contour = new StreamGeometry();
                using (var path = contour.Open())
                {
                    path.BeginFigure(new Point(-20, offset + 72), false, false);
                    path.BezierTo(new Point(111, offset - 30), new Point(119, offset + 171), new Point(253, offset + 102), true, false);
                    path.BezierTo(new Point(305, offset + 73), new Point(331, offset + 4), new Point(420, offset + 41), true, false);
                }
                dc.DrawGeometry(null, new Pen(curve, i % 3 == 0 ? 2 : 1), contour);
            }
        }
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    // Opens the window on a page, for example the tray's "Winky community".
    private void ShowNews(object sender, RoutedEventArgs e) => new WhatsNew(Candidate()) { Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner }.ShowDialog();

    internal void ShowPage(string page) =>
        (page switch { "community" => NavCommunity, "appearance" => NavAppearance, "about" => NavAbout, _ => NavGeneral }).IsChecked = true;

    private void Navigate(object sender, RoutedEventArgs e)
    {
        if (AppearancePage is null)
            return;
        if (sender == NavAppearance)
            EnsureAppearanceBuilt();
        AppearancePage.Visibility = sender == NavAppearance ? Visibility.Visible : Visibility.Collapsed;
        GeneralPage.Visibility = sender == NavGeneral ? Visibility.Visible : Visibility.Collapsed;
        CommunityPage.Visibility = sender == NavCommunity ? Visibility.Visible : Visibility.Collapsed;
        AboutPage.Visibility = sender == NavAbout ? Visibility.Visible : Visibility.Collapsed;
        Pages.ScrollToTop();
    }

    private void RenderStyles()
    {
        Presets.Children.Clear();
        CustomStyles.Children.Clear();
        styleCards.Clear();
        foreach (var style in WheelTheme.Presets)
            Presets.Children.Add(StyleCard(style, removable: false));
        foreach (var style in styles)
            CustomStyles.Children.Add(StyleCard(style, removable: true));
        EmptyStyles.Visibility = styles.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateStyleSelection();
    }

    private Grid StyleCard(SavedStyle style, bool removable)
    {
        WheelTheme.TryColor(style.Background, out var bg);
        WheelTheme.TryColor(style.Accent, out var ac);
        var tint = WheelTheme.Ink(bg) == Colors.Black ? Colors.Black : Colors.White;
        var preview = new Border
        {
            Height = 50, CornerRadius = new CornerRadius(7), ClipToBounds = true,
            Background = new LinearGradientBrush(bg, Color.FromRgb(
                (byte)(.85 * bg.R + .15 * tint.R), (byte)(.85 * bg.G + .15 * tint.G), (byte)(.85 * bg.B + .15 * tint.B)), 22)
        };
        var swatches = new Grid { ClipToBounds = true };
        swatches.Children.Add(new Border
        {
            Width = 36, Height = 64, Background = new SolidColorBrush(ac), CornerRadius = new CornerRadius(7),
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, -4, 0), RenderTransform = new RotateTransform(22),
            RenderTransformOrigin = new Point(.5, .5)
        });
        swatches.Children.Add(new Image
        {
            Source = GlossIcon.Create(ac, bg), Width = 31, Height = 31, Margin = new Thickness(10, 0, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center
        });
        preview.Child = swatches;

        var check = new Path
        {
            Data = Geometry.Parse("M 1,5 L 4,8 10,2"),
            StrokeThickness = 1.7, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(5, 0, 0, 0), Visibility = Visibility.Hidden
        };
        check.SetResourceReference(Shape.StrokeProperty, "AccentMark");
        DockPanel.SetDock(check, Dock.Right);
        var caption = new DockPanel { Margin = new Thickness(4, 5, 4, 1) };
        caption.Children.Add(check);
        caption.Children.Add(new TextBlock
        {
            Text = style.Name, FontSize = 13, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis
        });
        var content = new StackPanel();
        content.Children.Add(preview);
        content.Children.Add(caption);

        var card = new Button { Style = (Style)FindResource("StyleTile"), Tag = style, Content = content, ToolTip = style.Name };
        SetChoiceAppearance(card, false);
        AutomationProperties.SetName(card, style.Name);
        card.Click += ChooseStyle;

        var tile = new Grid { Margin = new Thickness(4, 0, 4, 8) };
        tile.Children.Add(card);
        styleCards.Add((card, style, check));
        if (removable)
        {
            var cross = new Path { Data = Geometry.Parse("M 1,1 L 9,9 M 1,9 L 9,1"), StrokeThickness = 1.35 };
            cross.SetResourceReference(Shape.StrokeProperty, "Ink");
            var remove = new Button
            {
                Content = cross,
                Width = 26, Height = 26, Padding = new Thickness(0), HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 8, 8, 0), ToolTip = $"Delete {style.Name}", Tag = style
            };
            AutomationProperties.SetName(remove, $"Delete {style.Name}");
            remove.Click += RemoveStyle;
            tile.Children.Add(remove);
        }
        return tile;
    }

    private void UpdateStyleSelection()
    {
        string bg = FormatHex(background), ac = FormatHex(accent);
        bool Matches(SavedStyle style) => string.Equals(style.Background, bg, StringComparison.OrdinalIgnoreCase)
            && string.Equals(style.Accent, ac, StringComparison.OrdinalIgnoreCase);
        var look = CurrentLook;
        var selected = preferredStyle is not null && Matches(preferredStyle) ? preferredStyle
            : styleCards.Select(tile => tile.Style).Where(Matches).OrderByDescending(style => LookOf(style).Same(look)).FirstOrDefault();
        bool changed = selected is null || !LookOf(selected).Same(look);
        chosenStyle = selected;
        lookSaved = !changed;
        if (!changed)
            preferredStyle = selected; // changed from here on, it is still this one, even if a preset has the same colors
        foreach (var (card, style, check) in styleCards)
        {
            bool current = ReferenceEquals(style, selected);
            if (current == (check.Visibility == Visibility.Visible))
                continue;
            SetChoiceAppearance(card, current);
            check.Visibility = current ? Visibility.Visible : Visibility.Hidden;
            AutomationProperties.SetItemStatus(card, current ? "Selected" : "");
        }
        CurrentStyleLabel.Text = selected is null ? "Your own look, not saved as a style yet" : changed ? $"{selected.Name}, with your changes" : selected.Name;
        // What was changed can become a style from here, without looking for where.
        CreateStyleText.Text = changed ? "Save as style" : "Create style";
        AutomationProperties.SetName(CreateStyleButton, CreateStyleText.Text);
    }

    // Credits: models, libraries, external programs and typefaces used by Winky (full texts in THIRD-PARTY-NOTICES.md).
    private static readonly (string Name, string What, string License, string Url)[] Credits =
    {
        ("BiRefNet Lite (General)", "Remove background model · © 2024 Zheng Peng et al.", "MIT", "https://github.com/ZhengPeng7/BiRefNet"),
        ("WinkyUpscaler V2", "Upscaling models (Fast and Detailed), WinkyNet architecture made by the Winky team", "Apache 2.0", "https://github.com/zyromay/Winky"),
        ("ONNX Runtime", "Runs the AI models on the CPU and GPU · © Microsoft Corporation", "MIT", "https://github.com/microsoft/onnxruntime"),
        ("DirectML", "GPU acceleration on any DirectX 12 graphics card · © Microsoft Corporation", "Microsoft DirectML license", "https://github.com/microsoft/DirectML"),
        ("SharpVectors", "Reads SVG files in Convert · © Elinam LLC", "BSD 3-Clause", "https://github.com/ElinamLLC/SharpVectors"),
        (".NET, WPF and Windows Forms", "App framework · © .NET Foundation and contributors", "MIT", "https://github.com/dotnet/wpf"),
        ("FFmpeg", "Video, WebP, AVIF and PNG encoding. Separate program, downloaded by the setup from the gyan.dev essentials build · © the FFmpeg developers", "GPL 3", "https://www.gyan.dev/ffmpeg/builds/"),
        ("yt-dlp", "Download from link. Separate program, downloaded by the setup from the official release", "The Unlicense", "https://github.com/yt-dlp/yt-dlp"),
        ("Space Grotesk", "Typeface of the Winky wordmark · © Florian Karsten", "SIL Open Font License 1.1", "https://github.com/floriankarsten/space-grotesk"),
    };

    // ---- community numbers: a changed number counts up to its new value instead of jumping ----
    private readonly Dictionary<TextBlock, long> counts = new();
    private readonly Dictionary<TextBlock, EventHandler> counting = new();
    private static bool Animated => SystemParameters.ClientAreaAnimation;

    private void StopCount(TextBlock target)
    {
        if (counting.Remove(target, out var running))
            System.Windows.Media.CompositionTarget.Rendering -= running;
    }

    private void CountTo(TextBlock target, long to, Func<long, string> format, bool pulse)
    {
        long from = counts.TryGetValue(target, out var shown) ? shown : to;
        counts[target] = to;
        StopCount(target);
        if (from == to || !Animated)
        {
            target.Text = format(to);
            return;
        }

        // Bigger jumps run a little longer, never more than 0.9 s.
        double ms = Math.Min(900, 420 + 120 * Math.Log10(Math.Abs(to - from) + 1));
        var started = DateTime.UtcNow;
        EventHandler tick = null!;
        tick = (_, _) =>
        {
            double t = Math.Min(1, (DateTime.UtcNow - started).TotalMilliseconds / ms);
            double eased = 1 - Math.Pow(1 - t, 3);
            target.Text = format((long)Math.Round(from + (to - from) * eased));
            if (t >= 1)
            {
                System.Windows.Media.CompositionTarget.Rendering -= tick;
                counting.Remove(target);
            }
        };
        counting[target] = tick;
        System.Windows.Media.CompositionTarget.Rendering += tick;
        if (pulse)
            Pulse(target, to > from);
    }

    // A short swell of the number, tinted with the accent while it grows.
    private void Pulse(TextBlock target, bool up)
    {
        if (target.RenderTransform is not ScaleTransform scale)
            return;
        var swell = new System.Windows.Media.Animation.DoubleAnimation(1, up ? 1.08 : 0.96, TimeSpan.FromMilliseconds(140))
        {
            AutoReverse = true,
            EasingFunction = new System.Windows.Media.Animation.QuadraticEase()
        };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, swell);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, swell);
        if (up && TryFindResource("AccentMark") is SolidColorBrush accentBrush && TryFindResource("Ink") is SolidColorBrush inkBrush)
        {
            var brush = new SolidColorBrush(accentBrush.Color);
            target.Foreground = brush;
            var back = new System.Windows.Media.Animation.ColorAnimation(inkBrush.Color, TimeSpan.FromMilliseconds(700))
            {
                BeginTime = TimeSpan.FromMilliseconds(250)
            };
            back.Completed += (_, _) =>
            {
                if (ReferenceEquals(target.Foreground, brush))
                    target.SetResourceReference(TextBlock.ForegroundProperty, "Ink");
            };
            brush.BeginAnimation(SolidColorBrush.ColorProperty, back);
        }
    }

    // "+N" next to the photos number: it rises a few pixels and fades out.
    private void ShowDelta(long added)
    {
        if (!Animated || ProcessedDelta.RenderTransform is not TranslateTransform move)
            return;
        ProcessedDelta.Text = $"+{added.ToString("N0", System.Globalization.CultureInfo.GetCultureInfo("en-US"))}";
        var fade = new System.Windows.Media.Animation.DoubleAnimationUsingKeyFrames();
        fade.KeyFrames.Add(new System.Windows.Media.Animation.LinearDoubleKeyFrame(1, TimeSpan.FromMilliseconds(120)));
        fade.KeyFrames.Add(new System.Windows.Media.Animation.LinearDoubleKeyFrame(1, TimeSpan.FromMilliseconds(900)));
        fade.KeyFrames.Add(new System.Windows.Media.Animation.LinearDoubleKeyFrame(0, TimeSpan.FromMilliseconds(1500)));
        var rise = new System.Windows.Media.Animation.DoubleAnimation(6, -10, TimeSpan.FromMilliseconds(1500))
        {
            EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
        };
        ProcessedDelta.BeginAnimation(OpacityProperty, fade);
        move.BeginAnimation(TranslateTransform.YProperty, rise);
    }

    // The green dot breathes slowly, like a live indicator; still when animations are off or hidden.
    private void BreatheLiveDot()
    {
        if (!Animated || !LiveDot.IsVisible)
            return;
        var grow = new System.Windows.Media.Animation.DoubleAnimation(1, 2.2, TimeSpan.FromMilliseconds(1600))
        {
            RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever,
            EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
        };
        var fade = new System.Windows.Media.Animation.DoubleAnimation(0.45, 0, TimeSpan.FromMilliseconds(1600))
        {
            RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever
        };
        LiveHaloScale.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
        LiveHaloScale.BeginAnimation(ScaleTransform.ScaleYProperty, grow);
        LiveHalo.BeginAnimation(OpacityProperty, fade);
    }

    private void StopLiveDot()
    {
        LiveHaloScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        LiveHaloScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        LiveHalo.BeginAnimation(OpacityProperty, null);
    }

    private void RenderCredits()
    {
        foreach (var (name, what, license, url) in Credits)
        {
            var row = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(0, 10, 0, 10) };
            row.SetResourceReference(Border.BorderBrushProperty, "Line");
            var dock = new DockPanel();
            var licenseText = new TextBlock { Text = license, FontSize = 11.5 };
            licenseText.SetResourceReference(TextBlock.ForegroundProperty, "AccentMark");
            var badge = new Border
            {
                CornerRadius = new CornerRadius(6), Padding = new Thickness(8, 3, 8, 3), Margin = new Thickness(12, 2, 0, 0), VerticalAlignment = VerticalAlignment.Top,
                Child = licenseText
            };
            badge.SetResourceReference(Border.BackgroundProperty, "Selection");
            DockPanel.SetDock(badge, Dock.Right);
            dock.Children.Add(badge);
            var text = new StackPanel();
            var link = new System.Windows.Documents.Hyperlink(new System.Windows.Documents.Run(name)) { NavigateUri = new Uri(url), TextDecorations = null };
            link.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "Ink");
            link.RequestNavigate += (_, e) =>
            {
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true }); }
                catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException) { }
                e.Handled = true;
            };
            link.ToolTip = url;
            text.Children.Add(new TextBlock(link) { FontWeight = FontWeights.SemiBold });
            var description = new TextBlock { Text = what, FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) };
            description.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            text.Children.Add(description);
            dock.Children.Add(text);
            row.Child = dock;
            CreditList.Children.Add(row);
        }
    }

    private void OpenStyleEditor(object sender, RoutedEventArgs e)
    {
        ShowStyleEditor(true);
        // A name is already there, so saving is one click. Your own style, changed, keeps its name and is updated.
        StyleName.Text = suggestedName = !lookSaved && chosenStyle is not null && styles.Contains(chosenStyle) ? chosenStyle.Name : FreeName();
        editingAccent = false;
        LoadColor();
        BackgroundChoice.Focus();
    }

    private SavedStyle? chosenStyle; // the card marked in the gallery
    private bool lookSaved;          // the preview is exactly that style, sliders included
    private string suggestedName = "";

    private string FreeName()
    {
        for (int number = 1; ; number++)
            if (!styles.Any(style => string.Equals(style.Name, $"My style {number}", StringComparison.OrdinalIgnoreCase)))
                return $"My style {number}";
    }

    private void BackToStyles(object sender, RoutedEventArgs e)
    {
        if (!validHex)
            LoadColor();
        ShowStyleEditor(false);
        CreateStyleButton.Focus();
    }

    private void ShowStyleEditor(bool open)
    {
        StyleEditor.Visibility = BackToStylesButton.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        StyleGallery.Visibility = CreateStyleButton.Visibility = ResetLookButton.Visibility = open ? Visibility.Collapsed : Visibility.Visible;
        AppearanceTitle.Text = open ? "Create a style" : "Appearance";
        Pages.ScrollToTop();
    }

    private void StyleNameChanged(object sender, TextChangedEventArgs e)
    {
        ShowSaveLabel();
    }

    // One main button: while a style is being created it saves the style, everywhere else it applies the settings.
    private void ShowSaveLabel()
    {
        if (SaveButton is null)
            return;
        string name = StyleName.Text.Trim();
        SaveButton.Content = !StyleEditor.IsVisible ? "Apply"
            : styles.Any(style => string.Equals(style.Name, name, StringComparison.OrdinalIgnoreCase)) ? "Update style" : "Save style";
    }

    private void StyleNameKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;
        e.Handled = true;
        SaveStyle(sender, e);
    }

    private void HexKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;
        e.Handled = true;
        if (validHex)
            StyleName.Focus();
    }

    private long styleSavedAt = -1000;

    // Saved at once, and in use: no Apply to remember. The other settings on the page still wait for Apply.
    private void SaveStyle(object sender, RoutedEventArgs e)
    {
        if (KeepStyle() is not { } saved)
            return;
        styleSavedAt = Environment.TickCount64;
        ShowStyleEditor(false);
        styleCards.First(tile => ReferenceEquals(tile.Style, saved)).Card.Focus();
        var stored = (opened ?? Candidate()) with
        {
            Background = saved.Background, Accent = saved.Accent, GlassStrength = saved.Look!.Glass, Tint = saved.Look.Tint, Gradient = saved.Look.Gradient,
            EdgeLight = saved.Look.EdgeLight, Shadow = saved.Look.Shadow, Corners = saved.Look.Corners, Styles = styles.ToArray()
        };
        if (saveSettings(stored) is { } error)
        {
            ReportStatus(error, error: true);
            return;
        }
        opened = stored;
        ReportStatus($"“{saved.Name}” is saved and in use.");
    }

    // Adds the preview to Your styles, or updates the one with that name. Null when something is missing, and says what.
    private SavedStyle? KeepStyle()
    {
        string name = StyleName.Text.Trim();
        if (!validHex)
        {
            Hex.Focus();
            return null;
        }
        if (name.Length == 0)
        {
            ReportStatus("Give your style a name.", error: true);
            StyleName.Focus();
            return null;
        }
        int existing = styles.FindIndex(style => string.Equals(style.Name, name, StringComparison.OrdinalIgnoreCase));
        if (existing < 0 && styles.Count >= WheelTheme.MaxStyles)
        {
            ReportStatus($"You can keep up to {WheelTheme.MaxStyles} styles. Delete one from Your styles first.", error: true);
            return null;
        }
        var saved = new SavedStyle(name, FormatHex(background), FormatHex(accent), CurrentLook);
        if (existing >= 0)
            styles[existing] = saved;
        else
            styles.Add(saved);
        preferredStyle = saved;
        StyleName.Clear();
        RenderStyles();
        return saved;
    }

    private void RemoveStyle(object sender, RoutedEventArgs e)
    {
        var style = (SavedStyle)((Button)sender).Tag;
        styles.Remove(style);
        if (ReferenceEquals(preferredStyle, style))
            preferredStyle = null;
        RenderStyles();
        CreateStyleButton.Focus();
        ReportStatus($"“{style.Name}” removed. Click Apply to confirm.");
    }

    private void SelectDevice(object sender, RoutedEventArgs e)
    {
        if (sender == CutoutCpuChoice || sender == CutoutGpuChoice)
            cutoutOnCpu = sender == CutoutCpuChoice;
        else
            upscaleOnCpu = sender == CpuChoice;
        RenderDevices();
    }

    private void RenderDevices()
    {
        SetChoiceAppearance(GpuChoice, !upscaleOnCpu);
        SetChoiceAppearance(CpuChoice, upscaleOnCpu);
        SetChoiceAppearance(CutoutGpuChoice, !cutoutOnCpu);
        SetChoiceAppearance(CutoutCpuChoice, cutoutOnCpu);
    }

    private static void SetChoiceAppearance(Button button, bool selected)
    {
        button.SetResourceReference(Control.BackgroundProperty, selected ? "Selection" : "Panel");
        button.SetResourceReference(Control.BorderBrushProperty, selected ? "AccentMark" : "Line");
    }

    private void ChooseStyle(object sender, RoutedEventArgs e)
    {
        var style = (SavedStyle)((Button)sender).Tag;
        preferredStyle = style;
        StyleName.Clear();
        ShowStyle(style.Background, style.Accent, LookOf(style));
    }

    private void SelectColor(object sender, RoutedEventArgs e)
    {
        editingAccent = sender == AccentChoice;
        LoadColor();
    }

    private void LoadColor()
    {
        (hue, saturation, value) = ToHsv(editingAccent ? accent : background);
        WriteHex(editingAccent ? accent : background);
        EditingColorLabel.Text = editingAccent ? "Accent" : "Background";
        SetChoiceAppearance(AccentChoice, editingAccent);
        SetChoiceAppearance(BackgroundChoice, !editingAccent);
        AutomationProperties.SetItemStatus(AccentChoice, editingAccent ? "Editing" : "");
        AutomationProperties.SetItemStatus(BackgroundChoice, editingAccent ? "" : "Editing");
        RenderColors();
    }

    private void WriteHex(Color color)
    {
        updatingHex = true;
        Hex.Text = FormatHex(color);
        updatingHex = false;
        validHex = true;
        UpdateStatus();
    }

    private static string FormatHex(Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";

    private void HexChanged(object sender, TextChangedEventArgs e)
    {
        if (updatingHex || SaveButton is null)
            return;
        validHex = WheelTheme.TryColor(Hex.Text, out var color);
        if (validHex)
        {
            (hue, saturation, value) = ToHsv(color);
            SetColor(color);
        }
        UpdateStatus();
    }

    private void SetColor(Color color)
    {
        if (editingAccent)
            accent = color;
        else
            background = color;
        RenderColors();
    }

    private bool pickingColor;

    private void RenderColors()
    {
        UpdateChrome();
        var backgroundBrush = FrozenBrush(background);
        var accentBrush = FrozenBrush(accent);
        BackgroundSwatch.Background = backgroundBrush;
        AccentSwatch.Background = accentBrush;
        BackgroundHex.Text = FormatHex(background);
        AccentHex.Text = FormatHex(accent);

        // The icon changes gradient with the colors, in the preview and at the top of the window.
        var icon = GlossIcon.Create(accent, background);
        PreviewIcon.Source = icon;
        HeaderIcon.Source = icon;
        AboutIcon.Source = icon;
        if (!pickingColor)
            Icon = GlossIcon.Render(icon, 32);
        UpdateStyleSelection();
        UpdateResetLook();
        UpdateGlassPreviewColors();
        UpdatePickerMarkers();
    }

    private static SolidColorBrush FrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    // The Settings wear the palette's own glass (OverlayGlass): what's behind the window, captured with the
    // window left out, blurred and bent at the edges, tuned by the same Glass slider.
    // Windows' acrylic was tried first: it only shows on the active window and can't follow those sliders.
    // Without capture exclusion (old Windows) or in high contrast the window keeps solid colors.
    // It stops at frosted: Settings are pages of text, unreadable on clear glass.
    private double WindowStrength => Math.Min(glassStrength, OverlayGlass.Frosted);

    private bool glassOn;
    private bool glassBusy, sceneStale = true;
    private long glassPrint;
    private int glassQuiet;
    private DateTime movedAt;
    private readonly System.Windows.Threading.DispatcherTimer glassTimer = new() { Interval = GlassBusyInterval };
    private readonly System.Windows.Threading.DispatcherTimer glassTune = new() { Interval = TimeSpan.FromMilliseconds(110) };
    private static readonly TimeSpan GlassBusyInterval = TimeSpan.FromMilliseconds(100),
        GlassQuietInterval = TimeSpan.FromMilliseconds(400),
        GlassStillInterval = TimeSpan.FromMilliseconds(1000);
    internal TimeSpan LastGlassTime { get; private set; } // test bench: cost of a full refraction of the window
    internal TimeSpan LastTuneTime { get; private set; } // test bench: cost of a slider change

    private void StartGlass()
    {
        if (SystemParameters.HighContrast)
        {
            Reveal();
            return;
        }
        LocationChanged += (_, _) => { sceneStale = true; movedAt = DateTime.UtcNow; };
        WindowGlass.SizeChanged += (_, _) => sceneStale = true;
        WindowGlass.Refracted += UpdateWindowTint;
        glassTimer.Tick += (_, _) => RefreshWindowGlass();
        // Sliders re-refract the already-captured backdrop in place (zero screen capture / zero buffer churn)
        // when the window glass is already active; only re-capture when turning glass back on from 0%.
        glassTune.Tick += (_, _) =>
        {
            glassTune.Stop();
            if (glassOn && glassStrength > 0 && !sceneStale && WindowGlass.HasScene)
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                WindowGlass.SetLook(WindowStrength, EdgeSlider.Value / 100);
                UpdateWindowTint();
                LastTuneTime = clock.Elapsed;
                return;
            }
            sceneStale = true;
            RefreshWindowGlass();
        };
        Closed += (_, _) => { glassTimer.Stop(); glassTune.Stop(); };
        glassTimer.Start();
        RefreshWindowGlass();
    }

    private System.Drawing.Rectangle GlassBounds()
    {
        var corner = WindowGlass.PointToScreen(new Point(0, 0));
        var dpi = VisualTreeHelper.GetDpi(WindowGlass);
        return new System.Drawing.Rectangle((int)Math.Round(corner.X), (int)Math.Round(corner.Y),
            (int)Math.Ceiling(WindowGlass.ActualWidth * dpi.DpiScaleX), (int)Math.Ceiling(WindowGlass.ActualHeight * dpi.DpiScaleY));
    }

    // Win11 windows have 8 px corners: the lens bends the edge on the same curve.
    private OverlayGlass.Surface WholeWindow() => new(new Rect(0, 0, WindowGlass.ActualWidth, WindowGlass.ActualHeight), 8);

    // Still: only what changed behind the window is refreshed, often while it changes, rarely when it doesn't.
    // Moved: once it settles, the whole scene is captured again at the new place.
    private async void RefreshWindowGlass()
    {
        if (glassBusy || !IsVisible || WindowState == WindowState.Minimized
            || WindowGlass.ActualWidth <= 0 || WindowGlass.ActualHeight <= 0
            || (DateTime.UtcNow - movedAt).TotalMilliseconds < 140)
            return;
        if (glassStrength <= 0)
        {
            if (glassOn)
            {
                glassOn = false;
                WindowGlass.SetDesktop(null);
                chromeColors = default;
                UpdateChrome();
            }
            sceneStale = true; // the slider may bring the glass back
            Reveal();
            return;
        }
        var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        glassBusy = true;
        try
        {
            if (sceneStale || WindowGlass.PatchArea(0) is not Int32Rect area)
            {
                sceneStale = false;
                var captureBounds = GlassBounds();
                // While cloaked (initial open), DWM already excludes the window from composition, so GDI capture
                // gets a clean backdrop with zero Magnifier allocation and zero blink.
                OverlayGlass.RawCapture? wholeShot = cloaked
                    ? await System.Threading.Tasks.Task.Run(() => OverlayGlass.CaptureDesktopRaw(captureBounds))
                    : await OverlayGlass.CaptureBehindRawAsync(handle, captureBounds);
                if (wholeShot is null)
                {
                    glassTimer.Stop(); // this Windows can't leave the window out of a capture: solid colors
                    Reveal();
                    return;
                }
                if (!IsVisible)
                {
                    OverlayGlass.Release(wholeShot);
                    return;
                }
                glassPrint = wholeShot.Fingerprint;
                var clock = System.Diagnostics.Stopwatch.StartNew();
                WindowGlass.Edge = EdgeSlider.Value / 100;
                WindowGlass.RefreshRaw(wholeShot, WindowStrength);
                WindowGlass.Update(WholeWindow(), new OverlayGlass.Surface(Rect.Empty, 0));
                LastGlassTime = clock.Elapsed;
                if (!glassOn)
                {
                    glassOn = true;
                    chromeColors = default;
                    UpdateChrome();
                }
                RevealWhenDrawn();
                return;
            }
            var bounds = GlassBounds();
            var shot = await OverlayGlass.CaptureBehindRawAsync(handle,
                new System.Drawing.Rectangle(bounds.X + area.X, bounds.Y + area.Y, area.Width, area.Height));
            if (shot is null)
                return;
            if (shot.Fingerprint == glassPrint || sceneStale || !IsVisible)
            {
                OverlayGlass.Release(shot);
                glassQuiet++;
                if (glassQuiet == 6)
                    glassTimer.Interval = GlassQuietInterval;
                else if (glassQuiet == 12)
                    glassTimer.Interval = GlassStillInterval;
                return;
            }
            glassPrint = shot.Fingerprint;
            glassQuiet = 0;
            glassTimer.Interval = GlassBusyInterval;
            await WindowGlass.PatchAsync(shot, area);
        }
        finally
        {
            glassBusy = false;
        }
    }

    // Like the palette: the style's background tints the glass, a little more over bright or busy backdrops.
    // Settings carry more text than the palette, so the tint never goes below ~60% cover.
    private void UpdateWindowTint()
    {
        if (!glassOn || Resources.MergedDictionaries.Count == 0)
            return;
        var canvas = CanvasColor();
        var tint = WheelTheme.GlassTint(canvas, WindowStrength, WindowGlass.PickerLight);
        tint.A = Math.Max(tint.A, (byte)105);
        var dictionary = Resources.MergedDictionaries[0];
        if (dictionary["Canvas"] is Brush current && current != Brushes.Transparent && windowTint == (tint, Gradient))
            return;
        windowTint = (tint, Gradient);
        dictionary["Canvas"] = WheelTheme.Sweep(WheelTheme.GlassShades(tint, Gradient), tint.A);
    }

    private (Color, double) windowTint;

    private Color CanvasColor() => Mix(background, WheelTheme.Ink(background) == Colors.Black ? Colors.White : Colors.Black, .14);

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr window, int index);
    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr window, int index, IntPtr value);

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        // Without the system menu Windows stops drawing its own caption buttons behind the glass;
        // the window's buttons are ours. Minimize from the taskbar keeps working (WS_MINIMIZEBOX stays).
        var window = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        const int GwlStyle = -16;
        const long WsSysMenu = 0x80000;
        SetWindowLongPtr(window, GwlStyle, new IntPtr(GetWindowLongPtr(window, GwlStyle).ToInt64() & ~WsSysMenu));
        int round = 2; // DWMWCP_ROUND: rounded corners like every Windows 11 window, also without a title bar
        DwmSetWindowAttribute(window, 33, ref round, sizeof(int));
        int dark = WheelTheme.Ink(background) == Colors.White ? 1 : 0;
        DwmSetWindowAttribute(window, 20, ref dark, sizeof(int)); // frame in the theme's light or dark
        // Opening used to flash: an empty gray frame, then solid colors, then a glass made from a capture that
        // still held the window itself (Windows' open animation ignores the capture exclusion), then the real
        // glass. Now the window stays cloaked until its first glass is ready (the capture behind it is clean,
        // since a cloaked window isn't drawn), and appears once, already finished.
        int cloak = 1;
        cloaked = DwmSetWindowAttribute(window, 13, ref cloak, sizeof(int)) == 0;
        if (cloaked)
        {
            var safety = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
            safety.Tick += (_, _) => { safety.Stop(); Reveal(); };
            safety.Start();
        }
        ContentRendered += (_, _) => StartGlass();
    }

    private bool cloaked;

    private void Reveal()
    {
        if (!cloaked)
            return;
        cloaked = false;
        int cloak = 0;
        DwmSetWindowAttribute(new System.Windows.Interop.WindowInteropHelper(this).Handle, 13, ref cloak, sizeof(int));
    }

    // after the glass and the new colors have been drawn at least once
    private async void RevealWhenDrawn()
    {
        if (!cloaked)
            return;
        await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
        await System.Threading.Tasks.Task.Delay(40);
        Reveal();
    }

    // No Windows title bar: the top strip of the window moves it, like the palette's header.
    private void DragFromTop(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed && e.GetPosition(this).Y < 64)
        {
            try { DragMove(); } catch (InvalidOperationException) { }
        }
    }

    private void MinimizeWindow(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    // The preview already shows the change, so closing here could look like keeping it: say it once first. Cancel closes right away.
    private void CloseWindow(object sender, RoutedEventArgs e)
    {
        if (HasChanges && !closeWarned)
        {
            closeWarned = true;
            ReportStatus("Press Apply to keep your changes, or close again to discard them.");
            return;
        }
        Close();
    }

    private WheelTheme? opened;
    private bool openedStartup, closeWarned;

    private bool HasChanges
    {
        get
        {
            if (opened is null)
                return false;
            var now = Candidate();
            return openedStartup != (StartupSwitch.IsChecked == true) || now with { Styles = null } != opened with { Styles = null }
                || !(now.Styles ?? []).SequenceEqual(opened.Styles ?? []);
        }
    }

    // One look at the whole form four times a second, instead of a hook on every control.
    private void WatchChanges()
    {
        opened = Candidate();
        openedStartup = StartupSwitch.IsChecked == true;
        var watch = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        watch.Tick += (_, _) =>
        {
            bool changed = HasChanges;
            UnsavedNote.Visibility = changed ? Visibility.Visible : Visibility.Collapsed;
            if (!changed)
                closeWarned = false;
        };
        Closed += (_, _) => watch.Stop();
        watch.Start();
    }

    // 0 = Auto (from the monitor), otherwise a fixed zoom of the palette.
    private double paletteSize;

    private void PaletteSizeChanged(object sender, RoutedEventArgs e)
    {
        paletteSize = double.Parse((string)((FrameworkElement)sender).Tag, System.Globalization.CultureInfo.InvariantCulture);
        ShowPaletteSizeHelp();
    }

    private void ShowPaletteSizeHelp()
    {
        if (!IsLoaded)
            return;
        var screen = System.Windows.Forms.Screen.FromHandle(new System.Windows.Interop.WindowInteropHelper(this).Handle);
        double auto = Overlay.AutoPaletteScale(screen, VisualTreeHelper.GetDpi(this).DpiScaleX);
        PaletteSizeHelp.Text = paletteSize > 0 ? "Same size on every screen"
            : $"Bigger on small screens · {auto * 100:0}% on this one";
    }

    private void UpdateChrome()
    {
        if (chromeColors == (background, accent, Gradient))
            return;

        var ink = WheelTheme.Ink(background);
        bool light = ink == Colors.Black;
        var canvas = CanvasColor();
        var sidebar = Mix(canvas, Colors.Black, light ? .045 : .25);
        var panel = Mix(canvas, ink, .055);
        var raised = Mix(canvas, ink, .085);
        var hover = Mix(raised, accent, .08);
        var selection = Mix(panel, accent, .13);
        var mark = TowardInk(accent, 4.5, panel, selection, hover);
        var action = TowardInk(accent, 3, canvas, panel);

        // Over the glass the canvas is the adaptive tint (UpdateWindowTint); sidebar and cards are thin
        // layers on top of it, so the glass shows through all of them.
        var edge = new LinearGradientBrush(Color.FromArgb(light ? (byte)56 : (byte)96, ink.R, ink.G, ink.B), Color.FromArgb(light ? (byte)40 : (byte)48, ink.R, ink.G, ink.B), 45);
        edge.GradientStops.Add(new GradientStop(Color.FromArgb(20, ink.R, ink.G, ink.B), .5));
        edge.Freeze();
        byte A(double opacity) => glassOn ? (byte)Math.Round(255 * opacity) : (byte)255;
        Resources.MergedDictionaries[0] = new ResourceDictionary
        {
            ["Base"] = WheelTheme.Sweep(WheelTheme.Shades(canvas, Gradient)),
            ["Canvas"] = glassOn ? Brushes.Transparent : WheelTheme.Sweep(WheelTheme.Shades(canvas, Gradient)),
            ["Sidebar"] = FrozenBrush(Color.FromArgb(A(.22), sidebar.R, sidebar.G, sidebar.B)),
            ["Panel"] = FrozenBrush(Color.FromArgb(A(.28), panel.R, panel.G, panel.B)),
            ["Raised"] = FrozenBrush(raised),
            // Buttons are clearer than the cards they sit on, with the light on their edge.
            ["ButtonGlass"] = glassOn ? FrozenBrush(Color.FromArgb(light ? (byte)90 : (byte)20, 255, 255, 255)) : FrozenBrush(raised),
            ["ButtonEdge"] = glassOn ? edge : Brushes.Transparent,
            ["ActionGlass"] = WheelTheme.Sweep(WheelTheme.AccentShades(action, Gradient), A(.84)),
            ["Hover"] = FrozenBrush(hover),
            ["Selection"] = FrozenBrush(selection),
            ["Line"] = FrozenBrush(Mix(canvas, ink, .22)),
            ["Ink"] = FrozenBrush(ink),
            ["Muted"] = FrozenBrush(TowardInk(Mix(ink, canvas, .30), 4.5, canvas, sidebar, panel, selection)),
            ["AccentMark"] = FrozenBrush(mark),
            ["Action"] = FrozenBrush(action),
            ["ActionInk"] = FrozenBrush(WheelTheme.Ink(action)),
            ["ErrorInk"] = FrozenBrush(TowardInk(
                light ? Color.FromRgb(157, 36, 61) : Color.FromRgb(255, 190, 208), 4.5, canvas, panel))
        };
        if (!SystemParameters.HighContrast)
            Resources.MergedDictionaries[0][typeof(ToolTip)] = Tips.Create(raised, ink, glassOn);
        chromeColors = (background, accent, Gradient);
        UpdateWindowTint();

        Color TowardInk(Color color, double minimum, params Color[] surfaces)
        {
            double[] levels = surfaces.Select(WheelTheme.Luminance).ToArray();
            for (int step = 0; step < 10; step++)
            {
                var candidate = Mix(color, ink, step / 10.0);
                double luminance = WheelTheme.Luminance(candidate);
                if (levels.All(level => (Math.Max(luminance, level) + .05) / (Math.Min(luminance, level) + .05) >= minimum))
                    return candidate;
            }
            return ink;
        }
    }

    private static Color Mix(Color from, Color to, double amount) => Color.FromRgb(
        (byte)Math.Round(from.R + (to.R - from.R) * amount),
        (byte)Math.Round(from.G + (to.G - from.G) * amount),
        (byte)Math.Round(from.B + (to.B - from.B) * amount));

    private void ResizePicker(object sender, SizeChangedEventArgs e) => UpdatePickerMarkers();

    private void UpdatePickerMarkers()
    {
        if (PlaneMarker is null || HueMarker is null)
            return;
        PlaneHue.Color = FromHsv(hue, 1, 1);
        // the markers wear the color they point at
        PlaneMarker.Fill = new SolidColorBrush(FromHsv(hue, saturation, value));
        HueMarker.Fill = new SolidColorBrush(PlaneHue.Color);
        Canvas.SetLeft(PlaneMarker, saturation * Math.Max(0, ColorPlane.ActualWidth - PlaneMarker.Width));
        Canvas.SetTop(PlaneMarker, (1 - value) * Math.Max(0, ColorPlane.ActualHeight - PlaneMarker.Height));
        Canvas.SetLeft(HueMarker, hue / 360 * Math.Max(0, HueStrip.ActualWidth - HueMarker.Width));
    }

    private static readonly string[] QuickColorValues =
        { "#190D26", "#111214", "#F7F3FB", "#C77BFF", "#7444D0", "#38BDF8", "#4ADE80", "#CBFA43", "#FFB347", "#FF6B6B", "#F472B6" };

    private void RenderQuickColors()
    {
        foreach (var hex in QuickColorValues)
        {
            WheelTheme.TryColor(hex, out var color);
            var dot = new System.Windows.Shapes.Ellipse
            {
                Width = 24, Height = 24, Fill = new SolidColorBrush(color),
                Stroke = new SolidColorBrush(Color.FromArgb(70, 255, 255, 255)), StrokeThickness = 1
            };
            var button = new Button { Content = dot, Padding = new Thickness(4), Margin = new Thickness(0, 0, 2, 2), ToolTip = hex };
            button.SetResourceReference(StyleProperty, "Quiet");
            button.Padding = new Thickness(4);
            AutomationProperties.SetName(button, $"Use {hex}");
            button.Click += (_, _) =>
            {
                (hue, saturation, value) = ToHsv(color);
                SetColor(color);
                WriteHex(color);
            };
            QuickColors.Children.Add(button);
        }
    }

    private void PickStart(object sender, MouseButtonEventArgs e)
    {
        var surface = (Grid)sender;
        pickingColor = true;
        surface.Focus();
        surface.CaptureMouse();
        Pick(surface, e.GetPosition(surface));
    }

    private void PickEnd(object sender, MouseButtonEventArgs e)
    {
        ((Grid)sender).ReleaseMouseCapture();
        if (pickingColor)
        {
            pickingColor = false;
            Icon = GlossIcon.Render(GlossIcon.Create(accent, background), 32);
        }
    }

    private void PickMove(object sender, MouseEventArgs e)
    {
        var surface = (Grid)sender;
        if (surface.IsMouseCaptured && e.LeftButton == MouseButtonState.Pressed)
            Pick(surface, e.GetPosition(surface));
    }

    private void PickKey(object sender, KeyEventArgs e)
    {
        int horizontal = e.Key == Key.Right ? 1 : e.Key == Key.Left ? -1 : 0;
        int vertical = e.Key == Key.Down ? 1 : e.Key == Key.Up ? -1 : 0;
        if (horizontal == 0 && vertical == 0)
            return;
        e.Handled = true;
        if (sender == HueStrip)
            hue = (hue + 360 + (horizontal + vertical) * 3) % 360;
        else
        {
            saturation = Math.Clamp(saturation + horizontal * .02, 0, 1);
            value = Math.Clamp(value - vertical * .02, 0, 1);
        }
        ApplyPickerColor();
    }

    private void Pick(Grid surface, Point point)
    {
        double vertical = Math.Clamp(point.Y / surface.ActualHeight, 0, 1);
        if (surface == HueStrip)
            hue = Math.Clamp(point.X / surface.ActualWidth, 0, 1) * 359.9;
        else
        {
            saturation = Math.Clamp(point.X / surface.ActualWidth, 0, 1);
            value = 1 - vertical;
        }

        ApplyPickerColor();
    }

    private void ApplyPickerColor()
    {
        Color color = FromHsv(hue, saturation, value);
        SetColor(color);
        WriteHex(color);
    }

    private static (double Hue, double Saturation, double Value) ToHsv(Color color)
    {
        double max = Math.Max(color.R, Math.Max(color.G, color.B));
        double min = Math.Min(color.R, Math.Min(color.G, color.B));
        double delta = max - min;
        double hue = delta == 0 ? 0 : max == color.R ? (color.G - color.B) / delta
            : max == color.G ? 2 + (color.B - color.R) / delta : 4 + (color.R - color.G) / delta;
        return ((hue * 60 + 360) % 360, max == 0 ? 0 : delta / max, max / 255);
    }

    private static Color FromHsv(double hue, double saturation, double value)
    {
        double chroma = value * saturation;
        double step = (hue % 360) / 60;
        double x = chroma * (1 - Math.Abs(step % 2 - 1));
        (double r, double g, double b) = (int)step switch
        {
            0 => (chroma, x, 0d), 1 => (x, chroma, 0d), 2 => (0d, chroma, x),
            3 => (0d, x, chroma), 4 => (x, 0d, chroma), _ => (chroma, 0d, x)
        };
        double baseValue = value - chroma;
        byte Channel(double component) => (byte)Math.Round((baseValue + component) * 255);
        return Color.FromRgb(Channel(r), Channel(g), Channel(b));
    }

    // Set by the app: true while a new shortcut is being recorded. A registered global shortcut is swallowed by
    // Windows before any window sees it, so recording the current one (or pressing it again) needs it paused.
    internal Action<bool>? PauseShortcut { get; set; }

    private bool Capturing
    {
        get => capturing;
        set
        {
            if (capturing == value)
                return;
            capturing = value;
            PauseShortcut?.Invoke(value);
        }
    }

    private void BeginCapture(object sender, RoutedEventArgs e)
    {
        ((Button)sender).Focus();
        forScreenshot = sender == ChangeScreenshot;
        Capturing = !Capturing;
        RenderShortcut();
        UpdateStatus();
    }

    private void CaptureShortcut(object sender, KeyEventArgs e)
    {
        if (!capturing)
            return;
        e.Handled = true;
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (e.IsRepeat) return;
        if (key == Key.Escape)
            Capturing = false;
        else
        {
            var modifiers = Keyboard.Modifiers;
            if (!OpeningShortcut.MainKeyAllowed(key) || modifiers.HasFlag(ModifierKeys.Windows) || modifiers == ModifierKeys.None && !forScreenshot)
                return;
            var pressed = OpeningShortcut.Capture(key, modifiers, Keyboard.IsKeyDown(Key.RightAlt));
            if (forScreenshot && !pressed.IsPaletteKey || pressed.SameBinding(forScreenshot ? shortcut : screenshot))
            {
                ReportStatus($"{pressed} can't be used here. Try another key.", error: true);
                return;
            }
            if (forScreenshot) screenshot = pressed;
            else shortcut = pressed;
            Capturing = false;
        }
        RenderShortcut();
        UpdateStatus();
    }

    private void RenderShortcut()
    {
        DrawKeys(ChangeShortcut, Keycaps, shortcut, capturing && !forScreenshot);
        DrawKeys(ChangeScreenshot, ScreenshotKeycaps, screenshot, capturing && forScreenshot);
        string? warning = shortcut.TypingWarning;
        ShortcutHelp.Text = warning ?? "Opens the palette from any app";
        ShortcutHelp.SetResourceReference(TextBlock.ForegroundProperty, warning is null ? "Muted" : "ErrorInk");
    }

    private static void DrawKeys(Button change, StackPanel keycaps, OpeningShortcut keys, bool recording)
    {
        change.Content = recording ? "Cancel" : "Change";
        keycaps.Children.Clear();
        // Keys like the installer's: light caps with an accent edge underneath, so they read as keys to press.
        // While a new shortcut is being recorded they dim and pulse nothing: the status line says what to do.
        foreach (var label in keys.Labels())
        {
            var text = new TextBlock { Text = label, FontWeight = FontWeights.SemiBold, FontSize = 13 };
            text.SetResourceReference(TextBlock.ForegroundProperty, "Base");
            var keycap = new Border
            {
                Margin = new Thickness(6, 0, 0, 0), Padding = new Thickness(11, 4, 11, 5), MinWidth = 34,
                CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(0, 0, 0, 3),
                Opacity = recording ? .4 : 1, Child = text
            };
            text.HorizontalAlignment = HorizontalAlignment.Center;
            keycap.SetResourceReference(Border.BackgroundProperty, "Ink");
            keycap.SetResourceReference(Border.BorderBrushProperty, "AccentMark");
            keycaps.Children.Add(keycap);
        }
    }

    private void UpdateStatus()
    {
        SaveButton.IsEnabled = validHex && !capturing;
        ReportStatus(capturing && forScreenshot ? "Press a function key, or Ctrl or Alt with another key. Press Esc to cancel."
            : capturing ? "Press Ctrl, Shift, or Alt with another key. Press Esc to cancel."
            : validHex ? "" : "Enter a HEX color in #RRGGBB format.", error: !validHex);
    }

    private void ReportStatus(string message, bool error = false)
    {
        Status.SetResourceReference(TextBlock.ForegroundProperty, error ? "ErrorInk" : "Muted");
        Status.Text = message;
    }

    private void OpenPrivacy(object sender, RoutedEventArgs e)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("https://getwinky.me/privacy.html") { UseShellExecute = true }); }
        catch (System.ComponentModel.Win32Exception) { ReportStatus("Visit getwinky.me/privacy.html", error: true); }
    }

    private void OpenSupport(object sender, RoutedEventArgs e) => OpenLink(Links.Support);

    private void OpenDiscord(object sender, RoutedEventArgs e) => OpenLink(Links.Discord);

    private void OpenLink(string address)
    {
        if (!Links.Open(address))
            ReportStatus($"Visit {address["https://".Length..]}", error: true);
    }

    private WheelTheme Candidate() => new(FormatHex(background), FormatHex(accent), shortcut, upscaleOnCpu,
            styles.Count > 0 ? styles.ToArray() : null, glassStrength, PresenceSwitch.IsChecked == true, paletteSize, cutoutOnCpu,
            HideOnBlurSwitch.IsChecked == true, PointerImageSwitch.IsChecked == true, LargeTextSwitch.IsChecked == true, SpeakSwitch.IsChecked == true,
            Screenshot: screenshot, Tint: TintSlider.Value / 100, Gradient: Gradient, EdgeLight: EdgeSlider.Value / 100,
            Shadow: ShadowSlider.Value / 100, Corners: CornersSlider.Value / 100,
            AutoClear: AutoClearSwitch.IsChecked == true);

    private void Save(object sender, RoutedEventArgs e)
    {
        // The button that saved a style turns back into Apply, which closes the window: the second click of a double click stops here.
        if (!validHex || capturing || !StyleEditor.IsVisible && Environment.TickCount64 - styleSavedAt < 700)
            return;
        if (StyleEditor.IsVisible)
        {
            SaveStyle(sender, e);
            return;
        }
        // Applied from another page with the style still open: it is kept too, unless it is one that is already there.
        if (StyleEditor.Visibility == Visibility.Visible && (!lookSaved || StyleName.Text.Trim() != suggestedName) && KeepStyle() is null)
            return;
        bool wantStartup = StartupSwitch.IsChecked == true;
        string? error = saveSettings(Candidate());
        if (error is not null)
        {
            ReportStatus(error, error: true);
            return;
        }
        if (!Startup.Set(wantStartup))
        {
            ReportStatus("Settings saved, but Windows did not allow changing Start with Windows.", error: true);
            return;
        }
        DialogResult = true;
    }
}

