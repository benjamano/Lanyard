using System.Globalization;

namespace Lanyard.Shared.Projection.Shows;

/// <summary>
/// Times of day typed as 24-hour text, the way Lanyard shows them everywhere. A browser's own
/// time box follows the browser's language, so on an American-set browser it shows AM/PM.
/// </summary>
public static class TimeOfDayText
{
    public static string Format(TimeOnly time) => time.ToString("HH:mm", CultureInfo.InvariantCulture);

    /// <summary>
    /// Reads "21:30", "21.30", "2130", "930", "9:5" or "9" (whole hours). Null when it isn't a
    /// time of day on the 24-hour clock.
    /// </summary>
    public static TimeOnly? Parse(string? text)
    {
        string value = (text ?? string.Empty).Trim();

        if (value.Length == 0)
        {
            return null;
        }

        string hours;
        string minutes;
        int separator = value.IndexOfAny([':', '.', 'h', ' ']);

        if (separator >= 0)
        {
            hours = value[..separator];
            minutes = value[(separator + 1)..];
        }
        else if (value.Length <= 2)
        {
            hours = value;
            minutes = "0";
        }
        else if (value.Length <= 4)
        {
            hours = value[..^2];
            minutes = value[^2..];
        }
        else
        {
            return null;
        }

        if (hours.Length is < 1 or > 2 || minutes.Length is < 1 or > 2
            || !hours.All(char.IsAsciiDigit) || !minutes.All(char.IsAsciiDigit))
        {
            return null;
        }

        int h = int.Parse(hours, CultureInfo.InvariantCulture);
        int m = int.Parse(minutes, CultureInfo.InvariantCulture);

        return h <= 23 && m <= 59 ? new TimeOnly(h, m) : null;
    }
}
