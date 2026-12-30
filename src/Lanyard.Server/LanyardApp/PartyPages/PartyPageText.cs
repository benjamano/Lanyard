using System.Globalization;
using Lanyard.Infrastructure.DTO.Parties;
using Lanyard.Infrastructure.Enum;

namespace Lanyard.App.PartyPages;

public static class PartyPageText
{
    private const string DefaultAccent = "#3b45b5";
    private static readonly CultureInfo Uk = CultureInfo.GetCultureInfo("en-GB");

    public static string Title(string firstName) => firstName.Length == 0 ? "Birthday party" : $"{firstName}'s party";

    public static string Place(PartyPageVenue venue) => venue.Address is null ? venue.Name : $"{venue.Name}, {venue.Address}";

    public static string Day(DateTime utc) => RotaTime.LocalDate(utc).ToString("dddd d MMMM", Uk);

    public static string Time(DateTime utc) => RotaTime.LocalTime(utc).ToString("HH:mm", Uk);

    public static string Directions(PartyPageVenue venue) => $"https://www.google.com/maps/search/?api=1&query={Uri.EscapeDataString(Place(venue))}";

    public static string Phone(string number) => $"tel:{new string([.. number.Where(x => char.IsAsciiDigit(x) || x == '+')])}";

    // The company's colour, the text that reads on it, and the colour itself moved towards black or
    // white until it reads as text on a light or dark page. The same rules as js/statusBarColor.js.
    public static string Style(string? themeColour)
    {
        (int R, int G, int B) accent = Parse(themeColour) ?? Parse(DefaultAccent)!.Value;
        string on = Contrast(accent, (255, 255, 255)) >= Contrast(accent, (22, 22, 26)) ? "#ffffff" : "#16161a";

        return $"--accent:{Hex(accent)};--on-accent:{on};--accent-light:{Hex(Readable(accent, (246, 246, 247), 0))};--accent-dark:{Hex(Readable(accent, (26, 26, 31), 255))}";
    }

    private static (int R, int G, int B) Readable((int R, int G, int B) from, (int R, int G, int B) background, int towards)
    {
        int Mix(int value, int step) => (int)Math.Round(value + ((towards - value) * step / 20d));

        for (int step = 0; step < 20; step++)
        {
            (int R, int G, int B) mixed = (Mix(from.R, step), Mix(from.G, step), Mix(from.B, step));

            if (Contrast(mixed, background) >= 5)
            {
                return mixed;
            }
        }

        return (towards, towards, towards);
    }

    private static (int R, int G, int B)? Parse(string? hex) =>
        hex is { Length: 7 } && hex[0] == '#' && int.TryParse(hex.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int rgb)
            ? (rgb >> 16, (rgb >> 8) & 255, rgb & 255) : null;

    private static string Hex((int R, int G, int B) c) => $"#{c.R:x2}{c.G:x2}{c.B:x2}";

    private static double Contrast((int R, int G, int B) a, (int R, int G, int B) b)
    {
        (double x, double y) = (Luminance(a), Luminance(b));

        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }

    private static double Luminance((int R, int G, int B) c)
    {
        static double Channel(int value)
        {
            double v = value / 255d;

            return v <= 0.03928 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
        }

        return (0.2126 * Channel(c.R)) + (0.7152 * Channel(c.G)) + (0.0722 * Channel(c.B));
    }
}
