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
    public static string ResolveAccentColor(string? companyThemeColorHex) =>
        string.IsNullOrWhiteSpace(companyThemeColorHex) ? PrimaryColorHex : companyThemeColorHex;
}
