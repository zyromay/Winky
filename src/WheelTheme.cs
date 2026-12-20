using System;
using System.IO;
using System.Text.Json;
using System.Windows.Media;

namespace Winky;

// A style saved by the style creator in Settings: name, background and accent in HEX.
internal sealed record SavedStyle(string Name, string Background, string Accent);

// UpscaleOnCpu: Upscaling uses the processor instead of the graphics card (chosen in Settings).
// Styles: user-made styles, shown next to the presets.
// (The old GlassEnabled field in existing theme.json files is ignored: the glass is always on.)
internal sealed record WheelTheme(string Background, string Accent, OpeningShortcut? Shortcut = null, bool UpscaleOnCpu = false,
    SavedStyle[]? Styles = null, double GlassStrength = WheelTheme.DefaultGlass,
    double PrismStrength = WheelTheme.DefaultPrism, bool ShareUsage = false,
    double PaletteSize = 0, bool? CutoutOnCpu = null, bool HideOnBlur = false,
    bool PointerImage = false, bool LargeText = false, bool Speak = false,
    int UsageNotice = 0, DateTimeOffset? UsageChosenAt = null,
    int TermsVersion = 0, DateTimeOffset? TermsAcceptedAt = null)
{
    // Notice 2: statistics on by default (legitimate interest, switch in the terms window and in Community).
    internal const int CurrentNotice = 2;
    // Terms and privacy notice accepted in PrivacyGate; required to use the app. Raise it when the text changes.
    internal const int CurrentTerms = 1;
    internal bool ChoiceRecorded => UsageNotice == CurrentNotice && UsageChosenAt.HasValue;
    internal bool MayShare => ChoiceRecorded && ShareUsage;
    internal bool TermsAccepted => TermsVersion == CurrentTerms && TermsAcceptedAt.HasValue;
    // What the statistics switch shows first: the earlier choice if there was one, otherwise on.
    internal bool SuggestedSharing => UsageChosenAt.HasValue ? ShareUsage : true;
    internal WheelTheme ChooseSharing(bool allow) => this with
    {
        ShareUsage = allow, UsageNotice = CurrentNotice, UsageChosenAt = DateTimeOffset.UtcNow
    };
    internal WheelTheme AcceptTerms(bool share) => ChooseSharing(share) with
    {
        TermsVersion = CurrentTerms, TermsAcceptedAt = DateTimeOffset.UtcNow
    };

    // Settings never touch the terms acceptance; the Community switch records a new statistics choice.
    internal WheelTheme PreserveChoice(WheelTheme previous) =>
        (ShareUsage == previous.MayShare
            ? this with { UsageNotice = previous.UsageNotice, UsageChosenAt = previous.UsageChosenAt }
            : ChooseSharing(ShareUsage)) with { TermsVersion = previous.TermsVersion, TermsAcceptedAt = previous.TermsAcceptedAt };

    // Older themes stored a single device for both tools.
    internal bool EffectiveCutoutOnCpu => CutoutOnCpu ?? UpscaleOnCpu;
    internal const int MaxStyles = 8;
    // Glass strength (0–1), "Glass effect" slider in Settings.
    internal const double DefaultGlass = .6;
    // Rainbow on the glass edge (0–1), "Prism" slider in Settings.
    internal const double DefaultPrism = .5;
    internal static readonly WheelTheme Default = new("#190D26", "#C77BFF");

    // Ready-made themes in Settings: dark or light background and an accent that keeps text readable on top.
    internal static readonly SavedStyle[] Presets =
    {
        new("Winky", "#190D26", "#C77BFF"),
        new("Graphite", "#27292B", "#CBFA43"),
        new("Daylight", "#F7F3FB", "#7444D0"),
        new("Midnight", "#142139", "#62D8F5"),
        new("Ember", "#1E1311", "#FF8A57"),
        new("Moss", "#111A15", "#7EDB98"),
        new("Rose", "#24111D", "#FF85BE"),
        new("Cream", "#FCF2E6", "#B4542A"),
    };
    internal OpeningShortcut EffectiveShortcut => Shortcut is { IsValid: true } ? Shortcut : OpeningShortcut.Default;
    private static string FilePath => AppPaths.LocalFile("theme.json");

    internal static bool TryColor(string? text, out Color color)
    {
        if (text is { Length: 7 } && text[0] == '#' &&
            uint.TryParse(text.AsSpan(1), System.Globalization.NumberStyles.AllowHexSpecifier, null, out uint rgb))
        {
            color = Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
            return true;
        }
        color = default;
        return false;
    }

    internal static WheelTheme Load()
    {
        try
        {
            var theme = JsonSerializer.Deserialize<WheelTheme>(File.ReadAllText(FilePath));
            if (theme?.Background is { } background && theme.Accent is { } accent &&
                TryColor(background, out _) && TryColor(accent, out _))
            {
                if (theme.Styles is not null)
                {
                    var valid = Array.FindAll(theme.Styles, s =>
                        s is not null && !string.IsNullOrWhiteSpace(s.Name) &&
                        TryColor(s.Background, out _) && TryColor(s.Accent, out _));
                    if (valid.Length != theme.Styles.Length)
                        theme = theme with { Styles = valid };
                }
                // An older recorded choice keeps its value for the terms window; MayShare stays off until then.
                return theme.ChoiceRecorded || theme.UsageChosenAt.HasValue ? theme : theme with { ShareUsage = false };
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
        return Default;
    }

    internal void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        string temporary = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        bool moved = false;
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(this));
            File.Move(temporary, FilePath, overwrite: true);
            moved = true;
        }
        finally
        {
            if (!moved)
                try { File.Delete(temporary); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    internal static Color Ink(Color color)
        => Luminance(color) > 0.179 ? Colors.Black : Colors.White;

    internal static double Luminance(Color color)
    {
        static double Linear(byte value)
        {
            double channel = value / 255.0;
            return channel <= 0.04045 ? channel / 12.92 : Math.Pow((channel + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Linear(color.R) + 0.7152 * Linear(color.G) + 0.0722 * Linear(color.B);
    }

    internal static Color GlassTint(Color background, double strength, double? backdropLight)
    {
        if (backdropLight is not double light)
            return background;

        bool darkText = Ink(background) == Colors.Black;
        var contrastColor = darkText ? Colors.White : Colors.Black;
        byte gray = (byte)Math.Round(Math.Clamp(light, 0, 1) * 255);
        var backdrop = Color.FromRgb(gray, gray, gray);
        int minimum = (int)Math.Round(255 * (.52 - .33 * Math.Clamp(strength, 0, 1)));
        int alpha = minimum;

        // Ease the tint towards the contrast colour as coverage rises, so difficult backdrops
        // can still show through without giving up the selected hue.
        Color Face(int coverage) =>
            Blend(background, contrastColor, .28 * (coverage - minimum) / (255 - minimum));

        bool Readable(int coverage)
        {
            double luminance = Luminance(Blend(backdrop, Face(coverage), coverage / 255.0));
            return darkText ? (luminance + .05) / .05 >= 4.55 : 1.05 / (luminance + .05) >= 4.55;
        }

        if (!Readable(alpha))
        {
            int upper = 255;
            while (alpha < upper)
            {
                int middle = (alpha + upper) / 2;
                if (Readable(middle))
                    upper = middle;
                else
                    alpha = middle + 1;
            }
        }
        var face = Face(alpha);
        return Color.FromArgb((byte)alpha, face.R, face.G, face.B);
    }

    private static Color Blend(Color from, Color toward, double amount) => Color.FromRgb(
        (byte)Math.Round(from.R + (toward.R - from.R) * amount),
        (byte)Math.Round(from.G + (toward.G - from.G) * amount),
        (byte)Math.Round(from.B + (toward.B - from.B) * amount));
}

