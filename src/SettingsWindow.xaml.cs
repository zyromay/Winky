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
    private (Color Background, Color Accent)? chromeColors;
    private readonly Func<WheelTheme, string?> saveSettings;
    private OpeningShortcut shortcut;
    private Color background;
    private Color accent;
    private bool editingAccent = true;
    private bool updatingHex;
    private bool validHex = true;
    private bool capturing;
    private bool upscaleOnCpu;
    private double hue;
    private double saturation;
    private double value;
    private readonly List<SavedStyle> styles;
    private readonly List<(Button Card, SavedStyle Style, Path Check)> styleCards = new();
    private SavedStyle? preferredStyle;
    private BitmapSource? darkBackdrop;
    private BitmapSource? lightBackdrop;
    private bool lightPreview;

    internal SettingsWindow(WheelTheme theme, Func<WheelTheme, string?> saveSettings, LivePresence? presence = null)
    {
        this.saveSettings = saveSettings;
        shortcut = theme.EffectiveShortcut;
        WheelTheme.TryColor(theme.Background, out background);
        WheelTheme.TryColor(theme.Accent, out accent);
        styles = (theme.Styles ?? Array.Empty<SavedStyle>())
            .Where(style => WheelTheme.TryColor(style.Background, out _) && WheelTheme.TryColor(style.Accent, out _))
            .Take(WheelTheme.MaxStyles).ToList();
        InitializeComponent();
        Resources.MergedDictionaries.Add(new ResourceDictionary());
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        StartupSwitch.IsChecked = Startup.IsEnabled;
        PresenceSwitch.IsChecked = theme.SharePresence;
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
                if (presence.Online is int online)
                    CountTo(PresenceStatus, online, LivePresence.OnlineText, pulse: true);
                else
                {
                    counts.Remove(PresenceStatus);
                    PresenceStatus.Text = presence.Status;
                }

                long? photos = presence.Photos?.GetValueOrDefault(period);
                ProcessedBlock.Visibility = photos is null ? Visibility.Collapsed : Visibility.Visible;
                if (photos is long value)
                {
                    long before = counts.TryGetValue(ProcessedStatus, out var old) ? old : value;
                    CountTo(ProcessedStatus, value, n => n.ToString("N0", System.Globalization.CultureInfo.GetCultureInfo("en-US")), pulse: !periodChanged);
                    // A new arrival (not a switch of period) shows how many photos just came in.
                    if (!periodChanged && value > before)
                        ShowDelta(value - before);
                }
            }
            foreach (var period in periods)
                period.Checked += (_, _) => ShowPresence();
            BreatheLiveDot();
            ShowPresence();
            presence.Changed += ShowPresence;
            Closed += (_, _) => presence.Changed -= ShowPresence;
        }
        var version = typeof(SettingsWindow).Assembly.GetName().Version;
        VersionText.Text = AboutVersion.Text = $"Version {version?.ToString(3) ?? "1.0.0"}";
        AboutVersion.Text += " · Photo and video tools for Windows";
        RenderCredits();
        LoadColor();
        RenderStyles();
        RenderShortcut();
        upscaleOnCpu = theme.UpscaleOnCpu;
        RenderUpscaleDevice();
        glassStrength = Math.Clamp(theme.GlassStrength, 0, 1);
        darkBackdrop = GlassSampleScene(light: false);
        GlassSample.Source = darkBackdrop;
        GlassPreviewScene.SetDesktop(GlassSample.Source as BitmapSource);
        GlassPreviewScene.SetStrength(glassStrength);
        GlassSlider.Value = Math.Round(glassStrength * 100);
        GlassValue.Text = $"{GlassSlider.Value}%";
        prismStrength = Math.Clamp(theme.PrismStrength, 0, 1);
        GlassPreviewScene.SetPrism(prismStrength);
        PrismSlider.Value = Math.Round(prismStrength * 100);
        PrismValue.Text = $"{PrismSlider.Value}%";
        GlassPreviewScene.Refracted += UpdateGlassPreviewTint;
        GlassPreview.LayoutUpdated += (_, _) => UpdateGlassPreviewGeometry();
        UpdateGlassPreviewTint();
    }

    private double glassStrength;
    private double prismStrength;

    private void PrismChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        prismStrength = e.NewValue / 100;
        GlassPreviewScene?.SetPrism(prismStrength);
        if (PrismValue is not null)
            PrismValue.Text = $"{Math.Round(prismStrength * 100)}%";
    }

    private void GlassChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        glassStrength = e.NewValue / 100;
        if (GlassValue is not null)
            GlassValue.Text = $"{e.NewValue}%";
        GlassPreviewScene?.SetStrength(glassStrength);
        UpdateGlassPreviewTint();
    }

    // Glass preview: a fake colorful scene behind a box with the same tint and the same engine as the palette.
    private void UpdateGlassPreviewTint()
    {
        if (GlassValue is null || GlassPreviewScene is null)
            return;
        var tint = WheelTheme.GlassTint(background, glassStrength, GlassPreviewScene.PickerLight);
        if (GlassPreviewTint.Background is not SolidColorBrush existing || existing.Color != tint)
            GlassPreviewTint.Background = new SolidColorBrush(tint);
    }

    private void UpdateGlassPreviewColors()
    {
        UpdateGlassPreviewTint();
        var ink = WheelTheme.Ink(background);
        var edge = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
        edge.GradientStops.Add(new GradientStop(Color.FromArgb(224, 255, 255, 255), 0));
        edge.GradientStops.Add(new GradientStop(Color.FromArgb(78, 255, 255, 255), .42));
        edge.GradientStops.Add(new GradientStop(Color.FromArgb(173, accent.R, accent.G, accent.B), 1));
        GlassPreviewTint.BorderBrush = edge;
        GlassPreviewLabel.Foreground = new SolidColorBrush(ink);
    }

    private void UpdateGlassPreviewGeometry()
    {
        if (!GlassPreviewTint.IsVisible || !GlassPreviewTint.IsArrangeValid || GlassPreviewTint.ActualWidth <= 0)
            return;
        var bounds = GlassPreviewTint.TransformToAncestor(GlassPreview).TransformBounds(new Rect(GlassPreviewTint.RenderSize));
        var surface = new OverlayGlass.Surface(bounds, GlassPreviewTint.CornerRadius.TopLeft);
        GlassPreviewScene.Update(surface, new OverlayGlass.Surface(Rect.Empty, 0));
    }

    private void ResizeGlassPreview(object sender, SizeChangedEventArgs e)
    {
        GlassPreview.Clip = new RectangleGeometry(new Rect(e.NewSize), 8, 8);
        GlassPreviewTint.Width = Math.Min(172, Math.Max(0, e.NewSize.Width - 20));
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
        const int width = 400, height = 172;
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var backdrop = new LinearGradientBrush(light ? Color.FromRgb(238, 222, 209) : Color.FromRgb(22, 16, 36),
                light ? Color.FromRgb(255, 246, 232) : Color.FromRgb(55, 33, 75), 33);
            dc.DrawRectangle(backdrop, null, new Rect(0, 0, width, height));
            var curve = new SolidColorBrush(light ? Color.FromRgb(188, 145, 161) : Color.FromRgb(125, 86, 175));
            for (int i = -4; i < 13; i++)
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

    private void Navigate(object sender, RoutedEventArgs e)
    {
        if (AppearancePage is null)
            return;
        AppearancePage.Visibility = sender == NavAppearance ? Visibility.Visible : Visibility.Collapsed;
        GeneralPage.Visibility = sender == NavGeneral ? Visibility.Visible : Visibility.Collapsed;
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
        var selected = preferredStyle is not null && Matches(preferredStyle) ? preferredStyle
            : styleCards.Select(tile => tile.Style).FirstOrDefault(Matches);
        foreach (var (card, style, check) in styleCards)
        {
            bool current = ReferenceEquals(style, selected);
            if (current == (check.Visibility == Visibility.Visible))
                continue;
            SetChoiceAppearance(card, current);
            check.Visibility = current ? Visibility.Visible : Visibility.Hidden;
            AutomationProperties.SetItemStatus(card, current ? "Selected" : "");
        }
        CurrentStyleLabel.Text = selected is null ? "Custom colors" : $"Previewing {selected.Name}";
    }

    // Credits: models, libraries, external programs and typefaces used by Winky (full texts in THIRD-PARTY-NOTICES.md).
    private static readonly (string Name, string What, string License, string Url)[] Credits =
    {
        ("BiRefNet (lite)", "Remove background model · © 2024 Zheng Peng et al.", "MIT", "https://github.com/ZhengPeng7/BiRefNet"),
        ("WinkyUpscaler", "Upscaling models (Fast and Detailed), made by the Winky team. Built on the PLKSR architecture by Dongheon Lee et al.", "Winky", "https://github.com/dslisleedh/PLKSR"),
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

    private void CountTo(TextBlock target, long to, Func<long, string> format, bool pulse)
    {
        long from = counts.TryGetValue(target, out var shown) ? shown : to;
        counts[target] = to;
        if (counting.Remove(target, out var running))
            System.Windows.Media.CompositionTarget.Rendering -= running;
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
            back.Completed += (_, _) => target.SetResourceReference(TextBlock.ForegroundProperty, "Ink");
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

    // The green dot breathes slowly, like a live indicator; still when animations are off.
    private void BreatheLiveDot()
    {
        if (!Animated)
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
        editingAccent = false;
        LoadColor();
        BackgroundChoice.Focus();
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
        StyleGallery.Visibility = CreateStyleButton.Visibility = open ? Visibility.Collapsed : Visibility.Visible;
        AppearanceTitle.Text = open ? "Create a style" : "Appearance";
        StyleMessage.Text = "";
        Pages.ScrollToTop();
    }

    private void StyleNameChanged(object sender, TextChangedEventArgs e)
    {
        if (SaveStyleButton is null)
            return;
        string name = StyleName.Text.Trim();
        SaveStyleButton.Content = styles.Any(style => string.Equals(style.Name, name, StringComparison.OrdinalIgnoreCase))
            ? "Update style" : "Save style";
        StyleMessage.Text = "";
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

    private void SaveStyle(object sender, RoutedEventArgs e)
    {
        string name = StyleName.Text.Trim();
        if (!validHex)
        {
            Hex.Focus();
            return;
        }
        if (name.Length == 0)
        {
            StyleMessage.Text = "Give your style a name.";
            StyleName.Focus();
            return;
        }
        int existing = styles.FindIndex(style => string.Equals(style.Name, name, StringComparison.OrdinalIgnoreCase));
        if (existing < 0 && styles.Count >= WheelTheme.MaxStyles)
        {
            StyleMessage.Text = $"You can keep up to {WheelTheme.MaxStyles} styles. Delete one from Your styles first.";
            return;
        }
        var saved = new SavedStyle(name, FormatHex(background), FormatHex(accent));
        if (existing >= 0)
            styles[existing] = saved;
        else
            styles.Add(saved);
        preferredStyle = saved;
        StyleName.Clear();
        RenderStyles();
        ShowStyleEditor(false);
        styleCards.First(tile => ReferenceEquals(tile.Style, saved)).Card.Focus();
        ReportStatus($"“{name}” is ready. Click Apply to keep it.");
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

    private void SelectUpscaleDevice(object sender, RoutedEventArgs e)
    {
        upscaleOnCpu = sender == CpuChoice;
        RenderUpscaleDevice();
    }

    private void RenderUpscaleDevice()
    {
        SetChoiceAppearance(GpuChoice, !upscaleOnCpu);
        SetChoiceAppearance(CpuChoice, upscaleOnCpu);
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
        WheelTheme.TryColor(style.Background, out background);
        WheelTheme.TryColor(style.Accent, out accent);
        StyleName.Clear();
        LoadColor();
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

    private void RenderColors()
    {
        UpdateChrome();
        BackgroundSwatch.Background = new SolidColorBrush(background);
        AccentSwatch.Background = new SolidColorBrush(accent);
        BackgroundHex.Text = FormatHex(background);
        AccentHex.Text = FormatHex(accent);
        PreviewTool.Background = AccentSwatch.Background;

        // The icon changes gradient with the colors, in the preview and at the top of the window.
        var icon = GlossIcon.Create(accent, background);
        PreviewIcon.Source = icon;
        HeaderIcon.Source = icon;
        AboutIcon.Source = icon;
        Icon = GlossIcon.Render(icon, 32);
        PreviewToolText.Foreground = PreviewKey.Foreground = new SolidColorBrush(WheelTheme.Ink(accent));
        UpdateStyleSelection();
        UpdateGlassPreviewColors();
        UpdatePickerMarkers();
    }

    // Windows 11 (22H2+) blurs what's behind the window live, on the GPU, at no cost to the app:
    // the Settings get the same glass feel as the palette. Older Windows keeps the solid colors.
    private bool acrylic;

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr window, ref Margins margins);
    private struct Margins { public int Left, Right, Top, Bottom; }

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
        if (SystemParameters.HighContrast || Environment.OSVersion.Version.Build < 22621)
            return;
        var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        var source = System.Windows.Interop.HwndSource.FromHwnd(handle);
        if (source?.CompositionTarget is null)
            return;
        int dark = WheelTheme.Ink(background) == Colors.White ? 1 : 0;
        DwmSetWindowAttribute(handle, 20, ref dark, sizeof(int)); // title bar in the theme's light or dark
        var margins = new Margins { Left = -1, Right = -1, Top = -1, Bottom = -1 };
        int backdrop = 3; // acrylic
        if (DwmExtendFrameIntoClientArea(handle, ref margins) != 0 || DwmSetWindowAttribute(handle, 38, ref backdrop, sizeof(int)) != 0)
            return;
        source.CompositionTarget.BackgroundColor = Colors.Transparent;
        acrylic = true;
        chromeColors = default;
        UpdateChrome();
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

    private void CloseWindow(object sender, RoutedEventArgs e) => Close();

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
        if (chromeColors == (background, accent))
            return;

        var ink = WheelTheme.Ink(background);
        bool light = ink == Colors.Black;
        var canvas = Mix(background, light ? Colors.White : Colors.Black, .26);
        var sidebar = Mix(canvas, Colors.Black, light ? .045 : .25);
        var panel = Mix(canvas, ink, .055);
        var raised = Mix(canvas, ink, .085);
        var hover = Mix(raised, accent, .08);
        var selection = Mix(panel, accent, .13);
        var mark = TowardInk(accent, 4.5, panel, selection, hover);
        var action = TowardInk(accent, 3, canvas, panel);

        // With the Windows 11 glass behind the window, the large surfaces let it show through.
        byte A(double opacity) => acrylic ? (byte)Math.Round(255 * opacity) : (byte)255;
        Resources.MergedDictionaries[0] = new ResourceDictionary
        {
            ["Canvas"] = new SolidColorBrush(Color.FromArgb(A(.30), canvas.R, canvas.G, canvas.B)),
            ["Sidebar"] = new SolidColorBrush(Color.FromArgb(A(.16), sidebar.R, sidebar.G, sidebar.B)),
            ["Panel"] = new SolidColorBrush(Color.FromArgb(A(.46), panel.R, panel.G, panel.B)),
            ["Raised"] = new SolidColorBrush(raised),
            ["Hover"] = new SolidColorBrush(hover),
            ["Selection"] = new SolidColorBrush(selection),
            ["Line"] = new SolidColorBrush(Mix(canvas, ink, .22)),
            ["Ink"] = new SolidColorBrush(ink),
            ["Muted"] = new SolidColorBrush(TowardInk(Mix(ink, canvas, .30), 4.5, canvas, sidebar, panel, selection)),
            ["AccentMark"] = new SolidColorBrush(mark),
            ["Action"] = new SolidColorBrush(action),
            ["ActionInk"] = new SolidColorBrush(WheelTheme.Ink(action)),
            ["ErrorInk"] = new SolidColorBrush(TowardInk(
                light ? Color.FromRgb(157, 36, 61) : Color.FromRgb(255, 190, 208), 4.5, canvas, panel))
        };
        chromeColors = (background, accent);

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
        Canvas.SetLeft(PlaneMarker, saturation * Math.Max(0, ColorPlane.ActualWidth - PlaneMarker.Width));
        Canvas.SetTop(PlaneMarker, (1 - value) * Math.Max(0, ColorPlane.ActualHeight - PlaneMarker.Height));
        Canvas.SetTop(HueMarker, hue / 360 * Math.Max(0, HueStrip.ActualHeight - HueMarker.Height));
    }

    private void PickStart(object sender, MouseButtonEventArgs e)
    {
        var surface = (Grid)sender;
        surface.Focus();
        surface.CaptureMouse();
        Pick(surface, e.GetPosition(surface));
    }

    private void PickEnd(object sender, MouseButtonEventArgs e) => ((Grid)sender).ReleaseMouseCapture();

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
            hue = vertical * 360;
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

    private void BeginCapture(object sender, RoutedEventArgs e)
    {
        capturing = !capturing;
        RenderShortcut();
        UpdateStatus();
    }

    private void CaptureShortcut(object sender, KeyEventArgs e)
    {
        if (!capturing)
            return;
        e.Handled = true;
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Escape)
            capturing = false;
        else
        {
            var modifiers = Keyboard.Modifiers;
            if (!OpeningShortcut.MainKeyAllowed(key) || modifiers == ModifierKeys.None || modifiers.HasFlag(ModifierKeys.Windows))
                return;
            shortcut = new OpeningShortcut((uint)modifiers, (uint)KeyInterop.VirtualKeyFromKey(key));
            capturing = false;
        }
        RenderShortcut();
        UpdateStatus();
    }

    private void RenderShortcut()
    {
        ChangeShortcut.Content = capturing ? "Cancel" : "Change";
        Keycaps.Children.Clear();
        foreach (var label in shortcut.Labels())
        {
            var keycap = new Border
            {
                Margin = new Thickness(5, 0, 0, 0), Padding = new Thickness(8, 4, 8, 4),
                CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1),
                Child = new TextBlock { Text = label }
            };
            keycap.SetResourceReference(Border.BorderBrushProperty, "Line");
            Keycaps.Children.Add(keycap);
        }
    }

    private void UpdateStatus()
    {
        SaveButton.IsEnabled = validHex && !capturing;
        ReportStatus(capturing ? "Press Ctrl, Shift, or Alt with another key. Press Esc to cancel."
            : validHex ? "" : "Enter a HEX color in #RRGGBB format.", error: !validHex);
    }

    private void ReportStatus(string message, bool error = false)
    {
        Status.SetResourceReference(TextBlock.ForegroundProperty, error ? "ErrorInk" : "Muted");
        Status.Text = message;
    }

    private void Save(object sender, RoutedEventArgs e)
    {
        if (!validHex || capturing)
            return;
        if (!Startup.Set(StartupSwitch.IsChecked == true))
        {
            ReportStatus("Windows did not allow changing Start with Windows.", error: true);
            return;
        }
        string? error = saveSettings(new WheelTheme(FormatHex(background), FormatHex(accent), shortcut, upscaleOnCpu,
            styles.Count > 0 ? styles.ToArray() : null, glassStrength, prismStrength, PresenceSwitch.IsChecked == true, paletteSize));
        if (error is null)
            DialogResult = true;
        else
            ReportStatus(error, error: true);
    }
}

