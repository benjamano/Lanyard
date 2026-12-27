using Lanyard.Infrastructure.Models;
using ModelContextProtocol;

namespace Lanyard.Mcp.Tools;

// Days as agents write them ("Monday") and as schedules store them (AutomationScheduleDays).
internal static class Weekdays
{
    private static readonly DayOfWeek[] WeekOrder =
        [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday];

    public static string EveryDay { get; } = AutomationScheduleDays.Serialize(WeekOrder);

    public static List<string> Names(string? stored) =>
        AutomationScheduleDays.TryParse(stored, out List<DayOfWeek> days) ? [.. WeekOrder.Where(days.Contains).Select(x => x.ToString())] : [];

    public static string Parse(string[] days) => days.Length == 0
        ? throw new McpException("Give at least one day.")
        : AutomationScheduleDays.Serialize(days.Select(x => AgentCaller.ParseEnum<DayOfWeek>(x, "days")));
}
