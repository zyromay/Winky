using System;
using System.IO;
using System.Text.Json;
using System.Windows.Media;

namespace Winky;

// The sliders in Settings, Appearance. They belong to a style as much as its colors.
internal sealed record StyleLook(double Glass, double Tint, double Gradient, double EdgeLight, double Shadow, double Corners)
{
    // As the sliders show it, in whole percents.
    internal bool Same(StyleLook other)
    {
        static bool Near(double a, double b) => Math.Round(a * 100) == Math.Round(b * 100);
        return Near(Glass, other.Glass) && Near(Tint, other.Tint) && Near(Gradient, other.Gradient) && Near(EdgeLight, other.EdgeLight)
            && Near(Shadow, other.Shadow) && Near(Corners, other.Corners);
    }
}

// A style saved by the style creator in Settings: name, background and accent in HEX, and the sliders.
// Look is missing in the presets and in styles saved before 1.1.2: those use the factory look.
internal sealed record SavedStyle(string Name, string Background, string Accent, StyleLook? Look = null);

// UpscaleOnCpu: Upscaling uses the processor instead of the graphics card (chosen in Settings).
// Styles: user-made styles, shown next to the presets.
// AutoClear: files leave the list once their result is saved.
// (The old GlassEnabled and PrismStrength fields in existing theme.json files are ignored.)
internal sealed record WheelTheme(string Background, string Accent, OpeningShortcut? Shortcut = null, bool UpscaleOnCpu = false,
    SavedStyle[]? Styles = null, double GlassStrength = WheelTheme.DefaultGlass,
    bool ShareUsage = false,
    double PaletteSize = 0, bool? CutoutOnCpu = null, bool HideOnBlur = false,
    bool PointerImage = false, bool LargeText = false, bool Speak = false,
    int UsageNotice = 0, DateTimeOffset? UsageChosenAt = null,
    int TermsVersion = 0, DateTimeOffset? TermsAcceptedAt = null, OpeningShortcut? Screenshot = null,
    double Tint = .5, double EdgeLight = .5, double Shadow = .5, double Corners = .5,
    double Gradient = .5, bool AutoClear = false)
{
    // Notice 2: statistics on by default (legitimate interest, switch in the terms window and in Community).
    internal const int CurrentNotice = 2;
    // Terms and privacy notice accepted in PrivacyGate; required to use the app. The number only records which text was
    // accepted: neither an update nor a new run of the setup asks again.
    internal const int CurrentTerms = 2;
    internal bool ChoiceRecorded => UsageNotice == CurrentNotice && UsageChosenAt.HasValue;
    internal bool MayShare => TermsAccepted && ChoiceRecorded && ShareUsage;
    internal bool TermsAccepted => TermsAcceptedAt.HasValue;
    // Statistics after Accept: the earlier choice if there was one, otherwise on.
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
    internal const int MaxStyles = 24;
    // "Glass" slider in Settings: 0 = no glass, .6 = frosted, 1 = clear.
    internal bool HasGlass => GlassStrength > 0;
    // Tint, EdgeLight, Shadow, Corners and Gradient: the other sliders, .5 = the look Winky ships with.

    internal static double CornerScale(double corners) =>
        corners <= .5 ? 2 * Math.Max(0, corners) : 1 + 1.4 * (Math.Min(1, corners) - .5);
    internal const double DefaultGlass = .6;
    internal static readonly WheelTheme Default = new("#190D26", "#C77BFF");
    internal StyleLook Look => new(GlassStrength, Tint, Gradient, EdgeLight, Shadow, Corners);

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
    internal OpeningShortcut EffectiveScreenshot => Screenshot is { IsPaletteKey: true } ? Screenshot : OpeningShortcut.DefaultScreenshot;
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

    // Surfaces are never one flat color: a little lighter at the top left, a little deeper at the bottom right,
    // so even pure black starts from a very dark gray. 0 = flat.
    internal static (Color Top, Color Bottom) Shades(Color color, double amount)
    {
        amount = Math.Clamp(amount, 0, 1);
        bool bright = Ink(color) == Colors.Black;
        return (Blend(color, Colors.White, (bright ? .22 : .11) * amount), Blend(color, Colors.Black, (bright ? .06 : .22) * amount));
    }

    // Same for the accent, which also turns slightly in hue like the Winky icon.
    internal static (Color Top, Color Bottom) AccentShades(Color accent, double amount)
    {
        amount = Math.Clamp(amount, 0, 1);
        if (amount == 0)
            return (accent, accent);
        var (h, s, l) = GlossIcon.ToHsl(accent);
        var ink = Ink(accent);
        return (Readable(GlossIcon.FromHsl(h + 2 * amount, s, Math.Min(.97, l + .06 * amount))),
            Readable(GlossIcon.FromHsl(h - 4 * amount, s, Math.Max(.05, l - .07 * amount))));

        // The label has one color for the whole button: neither end may drift too close to it.
        Color Readable(Color end)
        {
            for (int step = 0; step < 10; step++)
            {
                var candidate = Blend(end, accent, step / 10.0);
                double level = Luminance(candidate);
                if ((ink == Colors.Black ? (level + .05) / .05 : 1.05 / (level + .05)) >= 5.2)
                    return candidate;
            }
            return accent;
        }
    }

    // The tint covers only part of the glass, so its two ends are pulled further apart the thinner it is.
    internal static (Color Top, Color Bottom) GlassShades(Color tint, double amount)
    {
        double reach = Math.Clamp(amount, 0, 1) / Math.Max(.25, tint.A / 255.0);
        bool bright = Ink(Color.FromRgb(tint.R, tint.G, tint.B)) == Colors.Black;
        return (Blend(tint, Colors.White, Math.Min(.5, .07 * reach)), Blend(tint, Colors.Black, Math.Min(.7, (bright ? .05 : .15) * reach)));
    }

    internal static Brush Sweep((Color Top, Color Bottom) shades, byte alpha = 255)
    {
        Color With(Color color) => Color.FromArgb(alpha, color.R, color.G, color.B);
        Brush brush = shades.Top == shades.Bottom ? new SolidColorBrush(With(shades.Top))
            : new LinearGradientBrush(With(shades.Top), With(shades.Bottom), new System.Windows.Point(0, 0), new System.Windows.Point(.45, 1));
        brush.Freeze();
        return brush;
    }

    internal static Color GlassTint(Color background, double strength, double? backdropLight, double amount = .5)
    {
        if (backdropLight is not double light)
            return background;

        bool darkText = Ink(background) == Colors.Black;
        var contrastColor = darkText ? Colors.White : Colors.Black;
        byte gray = (byte)Math.Round(Math.Clamp(light, 0, 1) * 255);
        var backdrop = Color.FromRgb(gray, gray, gray);
        double body = Math.Min(1, strength / OverlayGlass.Frosted);
        double clearing = Math.Clamp((strength - OverlayGlass.Frosted) / (1 - OverlayGlass.Frosted), 0, 1);
        // From a hint of color at 0, so there is always something to see, to almost solid at 100, with no dead
        // stretch in between. Weak glass starts heavier.
        amount = Math.Clamp(amount, 0, 1);
        double cover = Math.Min(.92, .10 + .82 * amount * amount + .24 * (1 - body) * Math.Min(1, 2 * amount));
        // Past frosted, the tint added for readable text fades out: at 100% there is none, by choice of whoever set it.
        double contrast = 4.55 * (1 - clearing) * (amount < .5 ? 2 * Math.Max(0, amount) : 1);
        int minimum = (int)Math.Round(255 * cover);
        int alpha = minimum;

        // Ease the tint towards the contrast colour as coverage rises, so difficult backdrops
        // can still show through without giving up the selected hue.
        Color Face(int coverage) =>
            Blend(background, contrastColor, .28 * (coverage - minimum) / (255 - minimum));

        bool Readable(int coverage)
        {
            double luminance = Luminance(Blend(backdrop, Face(coverage), coverage / 255.0));
            return darkText ? (luminance + .05) / .05 >= contrast : 1.05 / (luminance + .05) >= contrast;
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

