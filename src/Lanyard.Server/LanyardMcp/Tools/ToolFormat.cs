using System.Globalization;
using Lanyard.Infrastructure.Enum;
using ModelContextProtocol;

namespace Lanyard.Mcp.Tools;

// How dates, times and ranges are read and written, the same in every people and rota tool.
internal static class ToolFormat
{
    public static string Date(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public static string Date(DateTime utc) => Date(RotaTime.LocalDate(utc));

    public static string? OptionalDate(DateOnly? date) => date is DateOnly value ? Date(value) : null;

    public static string? OptionalDate(DateTime? utc) => utc is DateTime value ? Date(value) : null;

    public static string Time(TimeOnly time) => time.ToString("HH:mm", CultureInfo.InvariantCulture);

    public static string Time(DateTime utc) => Time(RotaTime.LocalTime(utc));

    public static string? OptionalTime(DateTime? utc) => utc is DateTime value ? Time(value) : null;

    public static string? OptionalDateTime(DateTime? utc) => utc is DateTime value ? $"{Date(value)} {Time(value)}" : null;

    // Null leaves the current value, an empty string clears it.
    public static string? Text(string? value, string? current) =>
        value is null ? current : string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    public static DateOnly? OptionalDay(string? value, DateOnly? current, string name) =>
        value is null ? current : string.IsNullOrWhiteSpace(value) ? null : AgentCaller.ParseDate(value, name);

    public static (DateOnly From, DateOnly To) Range(string from, string? to, int maxDays)
    {
        DateOnly first = AgentCaller.ParseDate(from, nameof(from));

        return Range(first, to is null ? first : AgentCaller.ParseDate(to, nameof(to)), maxDays);
    }

    public static (DateOnly From, DateOnly To) Range(DateOnly from, DateOnly to, int maxDays) =>
        to >= from && to.DayNumber - from.DayNumber < maxDays
            ? (from, to)
            : throw new McpException($"Ask for up to {maxDays} days, with the last day on or after the first.");

    // An end at or before the start is the next day, as it is in the shift dialog.
    public static (DateTime StartUtc, DateTime EndUtc) Times(DateOnly day, TimeOnly start, TimeOnly end) =>
        (RotaTime.ToUtc(day, start), RotaTime.ToUtc(end <= start ? day.AddDays(1) : day, end));
}
