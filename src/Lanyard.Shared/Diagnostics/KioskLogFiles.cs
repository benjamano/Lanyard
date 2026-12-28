using System.Globalization;

namespace Lanyard.Shared.Diagnostics;

/// <summary>
/// The kiosk's log on disk: one file for each UTC day, one JSON object per line
/// (<c>{"t":time,"l":level,"c":category,"m":message}</c>). Files are only ever added to, so a line's
/// day and number name it for good, which is what paging relies on.
/// </summary>
public static class KioskLogFiles
{
    public const int KeepDays = 14;

    private const string Prefix = "kiosk-";
    private const string Extension = ".log";
    private const string DayFormat = "yyyyMMdd";

    public static string PathFor(string directory, DateOnly day) =>
        Path.Combine(directory, Prefix + DayText(day) + Extension);

    public static string DayText(DateOnly day) => day.ToString(DayFormat, CultureInfo.InvariantCulture);

    public static bool TryParseDay(string? text, out DateOnly day) =>
        DateOnly.TryParseExact(text, DayFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out day);

    /// <summary>The log files in the folder, oldest first. Anything else in there is left out.</summary>
    public static List<(DateOnly Day, string Path)> List(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return [];
        }

        List<(DateOnly Day, string Path)> files = [];

        foreach (string path in Directory.EnumerateFiles(directory, Prefix + "*" + Extension))
        {
            if (TryParseDay(Path.GetFileNameWithoutExtension(path)[Prefix.Length..], out DateOnly day))
            {
                files.Add((day, path));
            }
        }

        return [.. files.OrderBy(x => x.Day)];
    }
}

/// <summary>One line of the file. The names are short because there are a lot of them.</summary>
internal sealed record KioskLogEntry(DateTime T, string? L, string? C, string? M);
