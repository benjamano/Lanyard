using System.Globalization;
using System.Text;
using System.Text.Json;
using Lanyard.Shared.DTO;
using Microsoft.Extensions.Logging;

namespace Lanyard.Shared.Diagnostics;

/// <summary>
/// Searches the files <see cref="KioskLogWriter"/> keeps. Gives the newest lines that match, oldest
/// first, and a place to carry on from for the ones before them. Reads whole files, so call it on a
/// background thread.
/// </summary>
public static class KioskLogReader
{
    public const int DefaultLines = 200;
    public const int MaxLines = 500;

    /// <summary>The reply is one hub message, and the hub refuses any over 256 KB.</summary>
    public const int MaxBytes = 150 * 1024;

    // What a line costs in the reply beyond its own JSON.
    private const int PerLineOverheadBytes = 8;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <param name="keepGoing">Asked before each file after the first; false gives what's been found so far.</param>
    public static KioskLogPageDTO Search(string directory, KioskLogSearchDTO search, Func<bool>? keepGoing = null)
    {
        int maxLines = search.MaxLines <= 0 ? DefaultLines : Math.Min(search.MaxLines, MaxLines);
        LogLevel minimum = System.Enum.TryParse(search.MinimumLevel, ignoreCase: true, out LogLevel level) ? level : LogLevel.Trace;
        (DateOnly Day, int Line)? before = ParsePlace(search.Before);

        List<(DateOnly Day, string Path)> files = KioskLogFiles.List(directory);
        KioskLogPageDTO page = new() { KeptSinceUtc = files.Count == 0 ? null : files[0].Day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc) };

        List<ClientLogLineDTO> newestFirst = [];
        int usedBytes = 0;
        bool readOne = false;

        foreach ((DateOnly day, string path) in Enumerable.Reverse(files))
        {
            if (IsOutside(day, search) || day > before?.Day)
            {
                continue;
            }

            if (readOne && keepGoing?.Invoke() == false)
            {
                page.Before = Place(day.AddDays(1), 0);
                break;
            }

            readOne = true;

            int stopAt = before is { } place && place.Day == day ? place.Line : int.MaxValue;

            // One more than fits, which is enough to know there is more.
            foreach ((int number, ClientLogLineDTO line) in Matching(path, search, minimum, stopAt, maxLines - newestFirst.Count + 1))
            {
                int bytes = JsonSerializer.SerializeToUtf8Bytes(line, Json).Length + PerLineOverheadBytes;

                if (newestFirst.Count == maxLines || (newestFirst.Count > 0 && usedBytes + bytes > MaxBytes))
                {
                    page.Before = Place(day, number + 1);
                    break;
                }

                usedBytes += bytes;
                newestFirst.Add(line);
            }

            if (page.Before != null)
            {
                break;
            }
        }

        newestFirst.Reverse();
        page.Lines = newestFirst;

        return page;
    }

    // The last matching lines of one file, newest first.
    private static IEnumerable<(int Number, ClientLogLineDTO Line)> Matching(string path, KioskLogSearchDTO search, LogLevel minimum, int stopAt, int take)
    {
        Queue<(int, ClientLogLineDTO)> last = new();

        using FileStream file = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.SequentialScan);
        using StreamReader reader = new(file, Encoding.UTF8);

        for (int number = 0; number < stopAt && reader.ReadLine() is string text; number++)
        {
            if (Parse(text) is not ClientLogLineDTO line
                || line.TimestampUtc < search.FromUtc
                || line.TimestampUtc > search.ToUtc
                || (System.Enum.TryParse(line.Level, out LogLevel level) && level < minimum)
                || (!string.IsNullOrEmpty(search.Contains)
                    && !line.Message.Contains(search.Contains, StringComparison.OrdinalIgnoreCase)
                    && !line.Category.Contains(search.Contains, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            last.Enqueue((number, line));

            if (last.Count > take)
            {
                last.Dequeue();
            }
        }

        return last.Reverse();
    }

    // Null for a line a crash or a power cut left unreadable.
    private static ClientLogLineDTO? Parse(string text)
    {
        try
        {
            return JsonSerializer.Deserialize<KioskLogEntry>(text, Json) is { } entry
                ? new ClientLogLineDTO { TimestampUtc = entry.T.ToUniversalTime(), Level = entry.L ?? string.Empty, Category = entry.C ?? string.Empty, Message = entry.M ?? string.Empty }
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsOutside(DateOnly day, KioskLogSearchDTO search) =>
        (search.FromUtc is DateTime from && day < DateOnly.FromDateTime(from))
        || (search.ToUtc is DateTime to && day > DateOnly.FromDateTime(to));

    private static string Place(DateOnly day, int line) => $"{KioskLogFiles.DayText(day)}-{line.ToString(CultureInfo.InvariantCulture)}";

    public static bool IsPlace(string? text) => ParsePlace(text) != null;

    private static (DateOnly Day, int Line)? ParsePlace(string? text)
    {
        string[] parts = (text ?? string.Empty).Split('-');

        return parts.Length == 2
            && KioskLogFiles.TryParseDay(parts[0], out DateOnly day)
            && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int line)
                ? (day, line)
                : null;
    }
}
