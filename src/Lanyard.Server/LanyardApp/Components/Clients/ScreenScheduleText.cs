using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Projection.Shows;

namespace Lanyard.App.Components.Clients;

/// <summary>When a kiosk screen plays something other than its usual show, in a few words.</summary>
public static class ScreenScheduleText
{
    private const int MostListed = 2;

    private static readonly (ShowDays Day, string Name)[] Week =
    [
        (ShowDays.Monday, "Mon"), (ShowDays.Tuesday, "Tue"), (ShowDays.Wednesday, "Wed"), (ShowDays.Thursday, "Thu"),
        (ShowDays.Friday, "Fri"), (ShowDays.Saturday, "Sat"), (ShowDays.Sunday, "Sun")
    ];

    public static string Describe(IEnumerable<ClientProjectionScheduleSlot> slots)
    {
        List<ClientProjectionScheduleSlot> active = [.. slots.Where(x => x.IsActive).OrderBy(x => x.SortOrder)];

        return active.Count switch
        {
            0 => "No set times",
            > MostListed => $"{active.Count} set times",
            _ => string.Join("; ", active.Select(x => $"{Days((ShowDays)x.Days)} {x.StartTime:HH\\:mm} to {x.EndTime:HH\\:mm}"))
        };
    }

    private static string Days(ShowDays days)
    {
        switch (days)
        {
            case ShowDays.Every: return "Every day";
            case ShowDays.Weekdays: return "Mon to Fri";
        }

        string[] names = [.. Week.Where(x => days.HasFlag(x.Day)).Select(x => x.Name)];

        return names.Length < 2 ? string.Concat(names) : $"{string.Join(", ", names[..^1])} and {names[^1]}";
    }
}
