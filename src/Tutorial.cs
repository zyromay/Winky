using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Winky;

// Signals the palette sends to the tour.
internal enum TutorialMoment { Shown, Hidden, FilesAdded, ToolOpened, ResultReady }

// First-run tour: a bubble next to the real palette that moves on when the user does the right thing.
// Starts from the last setup page (--tutorial) or from "Quick tour" in the tray.
internal sealed class Tutorial
{
    private sealed record Step(string Title, string Body, string Action, TutorialMoment? AdvanceOn);

    private const int SmartImportStep = 5;
    private readonly Func<bool> smartImportOn;
    private readonly Func<string?> turnOnSmartImport;
    private readonly Overlay overlay;
    private readonly Step[] steps;
    private readonly Border card = new();
    private readonly TextBlock counter = new(), title = new(), body = new();
    private readonly WrapPanel keys = new();
    private readonly Button primary = new(), skip = new();
    private int index = -1;
    private bool hiddenOnShortcutStep;
    private bool stopped;
    private Rect lastPalette;
    private Size lastScreen;
    private int lastMeasuredStep = -1;

    internal event Action? Finished;

    // turnOnSmartImport returns an error message, or null when it worked.
    internal Tutorial(Overlay overlay, string shortcut, Func<bool> smartImportOn, Func<string?> turnOnSmartImport)
    {
        this.overlay = overlay;
        this.smartImportOn = smartImportOn;
        this.turnOnSmartImport = turnOnSmartImport;
        steps = new Step[]
        {
            new("Hi, I'm Winky", "Let’s try the palette with a sample photo. It takes about 30 seconds.", "Start", null),
            new("Your shortcut", $"Press {shortcut} to hide me. Press it again and I pop up next to your cursor, on top of any app.", "Next", null),
            new("Add a file", "Drag photos or videos onto me, or click the top row to browse. No file handy? Use a sample.", "Use a sample photo", TutorialMoment.FilesAdded),
            new("Pick a tool", "Click a tool or press 1 to 5 on your keyboard. Try 1, Compress.", "Next", TutorialMoment.ToolOpened),
            new("Choose and save", "Set the options, then Save to disk or Copy. Enter saves, Ctrl + C copies, Esc goes back.", "Next", TutorialMoment.ResultReady),
            new("Skip the dragging", $"Point at a picture in your browser or a file on your desktop, press {shortcut}, and it lands here. Winky only looks when you press the shortcut.", "Next", null),
            new("You're all set", "I live in the system tray. Right-click the Winky icon for Settings, styles and this tour. Everything runs on your PC.", "Finish", null),
        };
        Build(shortcut);
    }

    internal void Start()
    {
        overlay.TutorialMoment += OnMoment;
        overlay.LayoutUpdated += Place;
        overlay.CoachHost.Children.Add(card);
        Show(0);
    }

    internal void Stop()
    {
        if (stopped)
            return;
        stopped = true;
        overlay.TutorialMoment -= OnMoment;
        overlay.LayoutUpdated -= Place;
        overlay.CoachHost.Children.Remove(card);
        Finished?.Invoke();
    }

    private static bool Animated => SystemParameters.ClientAreaAnimation;

    private void Build(string shortcut)
    {
        card.Width = 308;
        card.CornerRadius = new CornerRadius(19);
        card.Padding = new Thickness(18, 16, 18, 16);
        card.BorderThickness = new Thickness(1);
        card.SetResourceReference(Border.BackgroundProperty, "PanelSurface");
        card.SetResourceReference(Border.BorderBrushProperty, "GlassEdge");
        if (SystemParameters.HighContrast) // otherwise the glass behind the card draws its own shadow
            card.Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 24, ShadowDepth = 6, Opacity = .35 };
        AutomationProperties(card);

        counter.FontSize = 11.5;
        counter.FontWeight = FontWeights.SemiBold;
        counter.Opacity = .82;
        counter.Margin = new Thickness(0, 0, 0, 6);
        title.FontSize = 21;
        title.FontWeight = FontWeights.SemiBold;
        title.Margin = new Thickness(0, 0, 0, 6);
        body.FontSize = 13.5;
        body.TextWrapping = TextWrapping.Wrap;
        body.LineHeight = 19;
        foreach (var text in new[] { counter, title, body })
            text.SetResourceReference(TextBlock.ForegroundProperty, "WheelInk");

        keys.Margin = new Thickness(0, 12, 0, 0);
        foreach (string part in shortcut.Split(" + "))
        {
            var cap = new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(9, 4, 9, 5),
                Margin = new Thickness(0, 0, 6, 0),
                BorderThickness = new Thickness(1),
                Child = new TextBlock { Text = part, FontSize = 12.5, FontWeight = FontWeights.SemiBold }
            };
            cap.SetResourceReference(Border.BackgroundProperty, "ChipBackground");
            cap.SetResourceReference(Border.BorderBrushProperty, "WheelBorder");
            ((TextBlock)cap.Child).SetResourceReference(TextBlock.ForegroundProperty, "WheelInk");
            keys.Children.Add(cap);
        }

        primary.Padding = new Thickness(14, 7, 14, 7);
        primary.FontWeight = FontWeights.SemiBold;
        primary.Cursor = Cursors.Hand;
        primary.Template = ButtonTemplate("AccentGlass", "AccentInk");
        OverlayGlass.SetIsButton(primary, true);
        primary.Click += (_, _) => Primary();
        skip.Content = "Skip tour";
        skip.Padding = new Thickness(4, 7, 4, 7);
        skip.Cursor = Cursors.Hand;
        skip.Template = ButtonTemplate(null, "WheelInk");
        skip.Opacity = .75;
        skip.Click += (_, _) =>
        {
            if (OffersSmartImport)
                Next();
            else
                Stop();
        };

        var buttons = new DockPanel { Margin = new Thickness(0, 16, 0, 0), LastChildFill = false };
        DockPanel.SetDock(primary, Dock.Right);
        DockPanel.SetDock(skip, Dock.Left);
        buttons.Children.Add(primary);
        buttons.Children.Add(skip);

        var stack = new StackPanel();
        stack.Children.Add(counter);
        stack.Children.Add(title);
        stack.Children.Add(body);
        stack.Children.Add(keys);
        stack.Children.Add(buttons);
        card.Child = stack;
        card.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && !primary.IsKeyboardFocused && !skip.IsKeyboardFocused)
            {
                Primary();
                e.Handled = true;
            }
        };
    }

    private static void AutomationProperties(Border element) =>
        System.Windows.Automation.AutomationProperties.SetName(element, "Winky quick tour");

    private static ControlTemplate ButtonTemplate(string? background, string foreground)
    {
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetResourceReference(Border.CornerRadiusProperty, "ButtonCorners");
        border.SetValue(Border.BorderThicknessProperty, new Thickness(1.2));
        if (background is not null)
            border.SetResourceReference(Border.BorderBrushProperty, "ButtonEdge");
        border.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));
        if (background is not null)
            border.SetResourceReference(Border.BackgroundProperty, background);
        else
            border.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        var content = new FrameworkElementFactory(typeof(ContentPresenter));
        content.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        content.SetResourceReference(TextElement.ForegroundProperty, foreground);
        border.AppendChild(content);
        var template = new ControlTemplate(typeof(Button)) { VisualTree = border };
        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(UIElement.OpacityProperty, .86));
        template.Triggers.Add(hover);
        return template;
    }

    private bool OffersSmartImport => index == SmartImportStep && !smartImportOn();

    private void Show(int step)
    {
        index = step;
        var current = steps[step];
        counter.Text = step == 0 || step == steps.Length - 1 ? "QUICK TOUR" : $"STEP {step} OF {steps.Length - 2}";
        title.Text = current.Title;
        body.Text = current.Body;
        keys.Visibility = step is 1 or SmartImportStep ? Visibility.Visible : Visibility.Collapsed;
        primary.Content = step == 2 && overlay.HasFiles ? "Next" : OffersSmartImport ? "Turn on Smart import" : current.Action;
        skip.Content = OffersSmartImport ? "Not now" : "Skip tour";
        skip.Visibility = step == steps.Length - 1 ? Visibility.Collapsed : Visibility.Visible;
        hiddenOnShortcutStep = false;
        Place(null, EventArgs.Empty);
        if (Animated)
        {
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            card.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)) { EasingFunction = ease });
            var shift = new TranslateTransform();
            card.Child.RenderTransform = shift;
            shift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(8, 0, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
        }
        card.Dispatcher.BeginInvoke(() => { if (!stopped) primary.Focus(); }, System.Windows.Threading.DispatcherPriority.Input);
    }

    private void Primary()
    {
        if (stopped)
            return;
        if (index == 2 && !overlay.HasFiles)
        {
            if (SamplePhoto() is string sample)
                overlay.AddFiles(new[] { sample });
            else
                body.Text = "The sample photo is missing. Drag any photo onto me instead.";
            return;
        }
        if (OffersSmartImport && turnOnSmartImport() is string error)
        {
            body.Text = error;
            return;
        }
        Next();
    }

    private void Next()
    {
        if (stopped)
            return;
        if (index >= steps.Length - 1)
            Stop();
        else
            Show(index + 1);
    }

    private void OnMoment(TutorialMoment moment)
    {
        if (stopped)
            return;
        if (index == 1)
        {
            if (moment == TutorialMoment.Hidden)
                hiddenOnShortcutStep = true;
            else if (moment == TutorialMoment.Shown && hiddenOnShortcutStep)
                Next();
            return;
        }
        if (moment == TutorialMoment.Shown)
            return;
        if (steps[index].AdvanceOn == moment)
        {
            int expected = index;
            card.Dispatcher.BeginInvoke(() =>
            {
                if (!stopped && index == expected)
                    Next();
            }, System.Windows.Threading.DispatcherPriority.Background);
        }
    }

    // The sample photo (Baita Segantini, CC0) is copied to temp, so results don't end up in the program folder.
    private static string? SamplePhoto()
    {
        string source = Path.Combine(AppContext.BaseDirectory, "Assets", "sample-photo.jpg");
        if (!File.Exists(source))
            return null;
        try
        {
            string folder = Path.Combine(AppPaths.Temp, "Tour");
            Directory.CreateDirectory(folder);
            string copy = Path.Combine(folder, "Winky sample photo.jpg");
            File.Copy(source, copy, overwrite: true);
            return copy;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // The bubble sits to the right of the palette (or the left if there's no room), aligned with its top edge.
    private void Place(object? sender, EventArgs e)
    {
        if (stopped || overlay.PaletteBounds() is not Rect palette)
            return;
        var screen = overlay.BackdropSize;
        if (lastMeasuredStep == index && palette == lastPalette && screen == lastScreen)
            return;
        if (lastMeasuredStep != index || card.DesiredSize.Height <= 0)
        {
            card.Measure(new Size(card.Width, double.PositiveInfinity));
            lastMeasuredStep = index;
        }
        lastPalette = palette;
        lastScreen = screen;
        double width = card.Width, height = card.DesiredSize.Height, gap = 14;
        double x = palette.Right + gap;
        if (x + width > screen.Width - 8)
            x = palette.Left - gap - width;
        if (x < 8)
            x = Math.Clamp(palette.Left, 8, Math.Max(8, screen.Width - width - 8));
        double y = x >= palette.Right || x + width <= palette.Left
            ? palette.Top
            : palette.Bottom + gap;
        y = Math.Clamp(y, 8, Math.Max(8, screen.Height - height - 8));
        if (Math.Abs(Canvas.GetLeft(card) - x) > .5 || double.IsNaN(Canvas.GetLeft(card)))
            Canvas.SetLeft(card, x);
        if (Math.Abs(Canvas.GetTop(card) - y) > .5 || double.IsNaN(Canvas.GetTop(card)))
            Canvas.SetTop(card, y);
    }
}
