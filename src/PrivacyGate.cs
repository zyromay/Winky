using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace Winky;

// Terms of use and privacy notice, accepted once before Winky can be used. Updates and new runs of the setup don't ask again.
// Accept unlocks only after the text has been scrolled to the end; Decline (or Esc, or closing) quits the app.
// Statistics are stated on their own, above the buttons; the switch is in Settings, Community.
internal sealed class PrivacyGate : SoftWindow
{
    private const string Notice = "https://getwinky.me/privacy.html";
    internal const string Updated = "22 December 2026";

    // Statistics after Accept: on, unless they had been turned off before.
    internal bool Share { get; }

    private readonly Button accept;
    private readonly TextBlock hint;
    private bool readToEnd;

    internal PrivacyGate(WheelTheme theme, bool showSharing) : base(theme, "Winky • Terms & Privacy", 620, 760)
    {
        double scale = Zoom, small = Small;
        var layout = new Grid { Margin = new Thickness(28, 24, 28, 24) };
        foreach (var height in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto, GridLength.Auto })
            layout.RowDefinitions.Add(new RowDefinition { Height = height });
        Content = layout;

        layout.Children.Add(Header("Terms & Privacy", $"Please read before using Winky · Updated {Updated}"));

        // The full text, in a Settings card that scrolls (mouse, PageDown, End, Space).
        var text = new StackPanel { Margin = new Thickness(20, 16, 20, 20) };
        var document = new ScrollViewer
        {
            Content = text, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = true,
            FocusVisualStyle = (Style)Resources["FocusRing"]
        };
        System.Windows.Automation.AutomationProperties.SetName(document, "Winky terms of use and privacy notice");
        var card = new Border
        {
            Background = PanelBrush, BorderBrush = LineBrush, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12), Child = document, ClipToBounds = true
        };
        Grid.SetRow(card, 1);
        layout.Children.Add(card);
        Fill(text, small, MarkBrush, MutedBrush);

        // Statistics start with the app, so they are stated here in plain sight, apart from the terms, with where to turn them off.
        // Whoever had already turned them off stays off.
        Share = theme.SuggestedSharing;
        var statement = new StackPanel { Margin = new Thickness(2, 14, 0, 0), Visibility = showSharing ? Visibility.Visible : Visibility.Collapsed };
        statement.Children.Add(new TextBlock { Text = Share ? "Community statistics are on" : "Community statistics are off", FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        statement.Children.Add(new TextBlock
        {
            Text = Share
                ? "Winky sends a random session code, plus tool, media type and count after saves. Never your files or file names. You can object and turn them off anytime in Settings → Community."
                : "You turned them off, and they stay off. You can change this in Settings → Community.",
            Foreground = InkBrush, FontSize = small, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0), LineHeight = small * 1.4
        });
        Grid.SetRow(statement, 2);
        layout.Children.Add(statement);

        hint = new TextBlock { Text = "Scroll to the end to accept.", Foreground = MutedBrush, FontSize = small, Margin = new Thickness(2, 14, 0, 0), TextWrapping = TextWrapping.Wrap };
        Grid.SetRow(hint, 3);
        layout.Children.Add(hint);

        // Decline quits; Accept is locked until the end of the text.
        var buttons = new UniformGrid { Rows = 1, Margin = new Thickness(-5, 12, -5, 0) };
        Grid.SetRow(buttons, 4);
        layout.Children.Add(buttons);
        var decline = new Button { Content = "Decline", IsCancel = true, Margin = new Thickness(5, 0, 5, 0), Style = (Style)Resources["Choice"], MinHeight = 44 * scale };
        System.Windows.Automation.AutomationProperties.SetName(decline, "Decline and quit Winky");
        decline.Click += (_, _) => DialogResult = false;
        accept = new Button { Content = "Accept", IsEnabled = false, Margin = new Thickness(5, 0, 5, 0), Style = (Style)Resources["Primary"], MinHeight = 44 * scale };
        System.Windows.Automation.AutomationProperties.SetName(accept, "Accept the terms and privacy notice");
        accept.Click += (_, _) => { if (readToEnd) DialogResult = true; };
        buttons.Children.Add(decline);
        buttons.Children.Add(accept);

        document.ScrollChanged += (_, _) => CheckEnd(document);
        document.Loaded += (_, _) => { CheckEnd(document); document.Focus(); };
    }

    private void CheckEnd(ScrollViewer document)
    {
        if (readToEnd || document.ActualHeight <= 0 || document.VerticalOffset < document.ScrollableHeight - 2) return;
        readToEnd = true;
        accept.IsEnabled = true;
        hint.Text = "Thanks for reading. Accept to start using Winky, or Decline to quit.";
    }

    // The text itself. Keep it in step with getwinky.me/privacy.html and raise WheelTheme.CurrentTerms when it changes.
    private void Fill(StackPanel text, double small, Brush mark, Brush muted)
    {
        bool first = true;
        void Heading(string value)
        {
            text.Children.Add(new TextBlock { Text = value, FontSize = FontSize * 1.18, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, first ? 0 : 18, 0, 6) });
            first = false;
        }
        void Section(string value) =>
            text.Children.Add(new TextBlock { Text = value.ToUpperInvariant(), FontSize = small * .92, FontWeight = FontWeights.SemiBold, Foreground = mark,
                Margin = new Thickness(0, 12, 0, 3), TextWrapping = TextWrapping.Wrap });
        void Para(string value) =>
            text.Children.Add(new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap, LineHeight = FontSize * 1.45, Margin = new Thickness(0, 0, 0, 6) });
        void Point(string title, string value)
        {
            var block = new TextBlock { TextWrapping = TextWrapping.Wrap, LineHeight = FontSize * 1.45, Margin = new Thickness(12, 0, 0, 6) };
            block.Inlines.Add(new Run("•  ") { Foreground = mark });
            block.Inlines.Add(new Run(title + " ") { FontWeight = FontWeights.SemiBold });
            block.Inlines.Add(new Run(value));
            text.Children.Add(block);
        }

        Para("Winky edits your photos and videos on your PC. Your files are never uploaded to us. To use Winky, please read these terms and the privacy notice and accept them. If you decline, Winky closes.");

        Heading("Terms of use");
        Section("License");
        Para("Winky is free software released under the MIT License. The WinkyUpscaler models are licensed under Apache 2.0. Other components keep their own licenses, listed in THIRD-PARTY-NOTICES.md next to the app and in Settings → About.");
        Section("No warranty");
        Para("Winky is provided “as is”, without warranty of any kind. Results from compression, conversion, background removal and upscaling can differ from the original. Keep a copy of files that matter to you. To the extent permitted by law, the author is not liable for any loss or damage arising from the use of Winky.");
        Section("Your content");
        Para("You are responsible for the files you open and for what you download with Save from a link. Only process and download content you own or have permission to use, and follow the terms of the website you download from.");
        Section("Third-party tools");
        Para("Video features and Save from a link use FFmpeg (GPL 3) and yt-dlp, downloaded by the setup from their official releases and verified. Winky checks there for a newer yt-dlp when it updates and when a download fails. They run on your PC under their own licenses.");
        Section("Updates");
        Para("Winky checks GitHub for new versions about once a day. Nothing is downloaded or installed until you choose to. When these terms change, Winky shows them again.");

        Heading("Privacy notice");
        Section("Who is responsible");
        Para("Data controller: Luca Castelli, Italy. Contact: privacy@getwinky.me.");
        Section("Your files");
        Para("Compression, conversion, background removal and upscaling run on your device. The files you choose are never sent to Winky or to anyone else.");
        Section("Community statistics (on by default)");
        Para("Winky shows public totals of people using it and of files processed. Unless you turn sharing off:");
        Point("Running copies.", "Every 30 seconds, also from the tray, Winky sends a random code created at each start. The server only keeps it in memory, and it expires after 90 seconds without an update.");
        Point("Files processed.", "After each save Winky sends the tool, the media type (photo, video or audio) and the number of files. Never the session code, file names, file content, your account or device identifiers.");
        Point("Your IP address.", "Our community service on Oracle Cloud receives it to answer and to block abuse. The rate limiter forgets addresses every minute; IPs are not stored with the counts.");
        Point("What is public.", "Only totals: people online now and files processed in the last hour, day, 30 days and all time. Recent counts are grouped in five-minute totals for 30 days; overall totals are kept indefinitely. Individual contributions cannot be singled out.");
        Point("Legal basis.", "Our legitimate interest in showing and understanding how Winky is used (Art. 6(1)(f) GDPR). You can object at any time: open Settings → Community, turn off Share community statistics and select Apply. Turning it off stops future reports and clears counts still waiting to be sent.");
        Section("Network features");
        Para("Some features contact other services even with statistics off: GitHub for update checks, Google for YouTube thumbnails, and the source website and its download servers when you use Save from a link. They receive your IP address and the request, under their own privacy policies.");
        Section("Data on your PC");
        Para("Settings, your choices on this page (with date and version), styles and an error log stay in your Windows user folder until you remove them. Smart import (Beta) is off by default; when on, it reads only what is selected or visible when you press the shortcut. Temporary files are cleaned up automatically.");
        Section("Your rights");
        Para("You can ask for access, correction, deletion, restriction or portability of your data and object to processing, by writing to privacy@getwinky.me. You can also complain to your data protection authority; in Italy, the Garante per la protezione dei dati personali.");
        Section("Full notice");
        var more = new TextBlock { TextWrapping = TextWrapping.Wrap, LineHeight = FontSize * 1.45, Margin = new Thickness(0, 0, 0, 6) };
        more.Inlines.Add(new Run("The website, its cookies and this app are covered in full at "));
        var link = new Hyperlink(new Run("getwinky.me/privacy ↗")) { Foreground = mark, NavigateUri = new Uri(Notice) };
        link.RequestNavigate += (_, args) =>
        {
            try { Process.Start(new ProcessStartInfo(Notice) { UseShellExecute = true }); }
            catch (System.ComponentModel.Win32Exception) { MessageBox.Show(Notice, Title); }
            args.Handled = true;
        };
        more.Inlines.Add(link);
        more.Inlines.Add(new Run("."));
        text.Children.Add(more);
        text.Children.Add(new TextBlock { Text = "End of the terms and privacy notice.", Foreground = muted, FontSize = small, Margin = new Thickness(0, 14, 0, 0) });
    }
}
