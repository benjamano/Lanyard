namespace Lanyard.Infrastructure.Branding;

public static class BrandConstants
{
    // Lanyard's own colour, used wherever no company colour applies (sign-in, companies without
    // one). Lanyard's wordmark itself is drawn in ink (the text colour), so the colour reads as the
    // company's rather than Lanyard's.
    public const string PrimaryColorHex = "#3b45b5";
    public const string PrimaryColorName = "Indigo";

    // Slot 6 of the chart palettes: the green that used to be the brand colour, kept as it was
    // because the palettes' colour-blind checks were done with it.
    private const string ChartGreenHex = "#167a47";
    public const string? LogoUrl = null; // reserved for future branding work

    // Categorical chart palette - 8 slots, fixed order, colorblind-safe (validated via
    // the dataviz skill's validate_palette.js against both light and dark surfaces).
    // The hues keep series visually distinct and must stay in this order - reordering breaks
    // the safety checks.
    public static readonly string[] ChartCategoricalLight =
    [
        "#2a78d6", // 1 blue
        "#eb6834", // 2 orange
        "#1baf7a", // 3 aqua
        "#eda100", // 4 yellow
        "#e87ba4", // 5 magenta
        ChartGreenHex, // 6 green
        "#4a3aa7", // 7 violet
        "#e34948", // 8 red
    ];

    public static readonly string[] ChartCategoricalDark =
    [
        "#3987e5", "#d95926", "#199e70", "#c98500",
        "#d55181", ChartGreenHex, "#9085e9", "#e66767",
    ];

    // Shared by every call site that resolves a company's accent color (live UI theme,
    // invite emails, recurrence reminder emails) so the fallback rule lives in one place.
    // Anything that isn't a #rgb or #rrggbb colour falls back too: the result is written into inline
    // styles (the public sign-in page among them), so it must never carry anything but a colour.
    public static string ResolveAccentColor(string? companyThemeColorHex) =>
        IsHexColour(companyThemeColorHex) ? companyThemeColorHex!.Trim() : PrimaryColorHex;

    private static bool IsHexColour(string? value) =>
        value is not null
        && System.Text.RegularExpressions.Regex.IsMatch(value.Trim(), "^#([0-9A-Fa-f]{3}|[0-9A-Fa-f]{6})$");

    /// <summary>Near-black used for text on a pale company colour, where white would be unreadable.</summary>
    public const string DarkTextOnColourHex = "#16161a";

    /// <summary>
    /// White or near-black, whichever reads better on <paramref name="backgroundHex"/>: the WCAG
    /// contrast ratio of each is compared and the higher one wins, white on a tie. The same rule and
    /// dark as statusBarColor.js's onColor, so the server and the browser agree. Anything that isn't
    /// a 6-digit hex colour gets white, the right answer for Lanyard's own indigo.
    /// </summary>
    public static string ReadableTextOn(string? backgroundHex)
    {
        if (RelativeLuminance(backgroundHex) is not double background)
        {
            return "#ffffff";
        }

        double darkLuminance = RelativeLuminance(DarkTextOnColourHex)!.Value;
        double onWhite = 1.05 / (background + 0.05);
        double onDark = (background + 0.05) / (darkLuminance + 0.05);
        return onWhite >= onDark ? "#ffffff" : DarkTextOnColourHex;
    }

    /// <summary>
    /// True when white text on <paramref name="backgroundHex"/> falls below 3:1 contrast, the WCAG
    /// minimum for large text: the company set-up form warns, and Lanyard puts dark text on it instead.
    /// </summary>
    public static bool IsTooPaleForWhiteText(string? backgroundHex) =>
        RelativeLuminance(backgroundHex) is double luminance && 1.05 / (luminance + 0.05) < 3;

    /// <summary>
    /// A company's initials for a tile with no logo: the first letters of up to three words
    /// ("Starlight Leisure" is SL), or one word's capitals and digits ("Play2Day" is P2D), else its
    /// first two letters.
    /// </summary>
    public static string CompanyInitials(string? name)
    {
        // Letters and digits only, read as whole characters, so an emoji or symbol in the name never
        // ends up as half a character on the tile.
        List<List<System.Text.Rune>> words = (name ?? string.Empty)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(w => w.EnumerateRunes().Where(System.Text.Rune.IsLetterOrDigit).ToList())
            .Where(w => w.Count > 0)
            .ToList();

        if (words.Count == 0)
        {
            return "?";
        }

        if (words.Count > 1)
        {
            return string.Concat(words.Take(3).Select(w => System.Text.Rune.ToUpperInvariant(w[0]).ToString()));
        }

        List<System.Text.Rune> word = words[0];
        List<System.Text.Rune> marks = word.Where((r, i) => i == 0 || System.Text.Rune.IsUpper(r) || System.Text.Rune.IsDigit(r)).Take(3).ToList();
        IEnumerable<System.Text.Rune> chosen = marks.Count > 1 ? marks : word.Take(2);

        return string.Concat(chosen.Select(r => System.Text.Rune.ToUpperInvariant(r).ToString()));
    }

    /// <summary>WCAG relative luminance (0 = black, 1 = white) of a #rrggbb colour, or null if it can't be read.</summary>
    public static double? RelativeLuminance(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex))
        {
            return null;
        }

        string value = hex.Trim().TrimStart('#');
        if (value.Length == 3)
        {
            value = string.Concat(value.Select(c => new string(c, 2)));
        }

        if (value.Length != 6 || !int.TryParse(value, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out int rgb))
        {
            return null;
        }

        static double Channel(int c)
        {
            double s = c / 255.0;
            return s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Channel((rgb >> 16) & 0xff) + 0.7152 * Channel((rgb >> 8) & 0xff) + 0.0722 * Channel(rgb & 0xff);
    }
}
