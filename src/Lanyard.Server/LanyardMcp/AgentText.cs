using Lanyard.Infrastructure.Enum;
using ModelContextProtocol;

namespace Lanyard.Mcp;

// How dates and times read in a tool's answer: venue time, in the formats the tools accept.
internal static class AgentText
{
    public static string Date(DateOnly date) => date.ToString("yyyy-MM-dd");

    public static string Date(DateTime utc) => Date(RotaTime.LocalDate(utc));

    public static string? Date(DateTime? utc) => utc is DateTime value ? Date(value) : null;

    public static string DateAndTime(DateTime utc) => RotaTime.ToVenueLocal(utc).ToString("yyyy-MM-dd HH:mm");

    public static string? DateAndTime(DateTime? utc) => utc is DateTime value ? DateAndTime(value) : null;

    // For update tools: null leaves the value alone and an empty string clears it.
    public static string? Change(string? passed, string? current) => passed is null ? current : string.IsNullOrWhiteSpace(passed) ? null : passed.Trim();

    public static Guid? ChangeId(string? passed, Guid? current, string name) =>
        passed is null ? current
        : string.IsNullOrWhiteSpace(passed) ? null
        : Guid.TryParse(passed, out Guid id) ? id
        : throw new McpException($"{name} must be an id from one of the list tools.");

    public static List<T> Cap<T>(IEnumerable<T> items, int limit, int most, out bool cut)
    {
        List<T> taken = [.. items.Take(Math.Clamp(limit, 1, most) + 1)];
        cut = taken.Count > Math.Clamp(limit, 1, most);

        if (cut)
        {
            taken.RemoveAt(taken.Count - 1);
        }

        return taken;
    }
}
