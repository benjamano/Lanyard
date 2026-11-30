namespace Lanyard.Shared.Projection.Shows;

/// <summary>Days of the week as flags, for a channel's schedule slots. Matches DayOfWeek's order.</summary>
[Flags]
public enum ShowDays
{
    None = 0,
    Sunday = 1 << 0,
    Monday = 1 << 1,
    Tuesday = 1 << 2,
    Wednesday = 1 << 3,
    Thursday = 1 << 4,
    Friday = 1 << 5,
    Saturday = 1 << 6,
    Weekdays = Monday | Tuesday | Wednesday | Thursday | Friday,
    Weekends = Saturday | Sunday,
    Every = Weekdays | Weekends,
}

/// <summary>One daypart on a channel, as the schedule rules see it.</summary>
public sealed record ShowChannelSlot(Guid ShowId, ShowDays Days, TimeOnly Start, TimeOnly End);

/// <summary>
/// Which show a display's channel plays at a moment: the first slot (in order) covering it, or
/// the channel's default show. Times are venue time. A slot whose end is before its start runs past
/// midnight: 22:00-02:00 on Friday covers Friday 22:00 to Saturday 02:00. Equal start and end mean
/// the whole day. Pure, so the runner, the editor's "now playing" line and tests agree.
/// </summary>
public static class ShowChannel
{
    public static ShowDays DayFlag(DayOfWeek day) => (ShowDays)(1 << (int)day);

    public static bool Covers(ShowChannelSlot slot, DateTime local)
    {
        TimeOnly time = TimeOnly.FromDateTime(local);

        if (slot.Start == slot.End)
        {
            return slot.Days.HasFlag(DayFlag(local.DayOfWeek));
        }

        if (slot.Start < slot.End)
        {
            return slot.Days.HasFlag(DayFlag(local.DayOfWeek)) && time >= slot.Start && time < slot.End;
        }

        // Past midnight: the evening part belongs to today, the early-morning part to yesterday's slot.
        return (time >= slot.Start && slot.Days.HasFlag(DayFlag(local.DayOfWeek)))
            || (time < slot.End && slot.Days.HasFlag(DayFlag(local.AddDays(-1).DayOfWeek)));
    }

    public static Guid Resolve(Guid defaultShowId, IEnumerable<ShowChannelSlot> slots, DateTime local) =>
        slots.FirstOrDefault(s => Covers(s, local))?.ShowId ?? defaultShowId;

    /// <summary>
    /// When the channel next plays something other than what it plays at <paramref name="local"/>,
    /// and what, within the next 8 days; null if it never changes.
    /// </summary>
    public static (DateTime At, Guid ShowId)? NextChange(Guid defaultShowId, IReadOnlyList<ShowChannelSlot> slots, DateTime local)
    {
        Guid now = Resolve(defaultShowId, slots, local);

        // A change can only happen where some slot starts or ends, or at midnight.
        List<DateTime> boundaries = [];

        for (int day = 0; day <= 8; day++)
        {
            DateTime date = local.Date.AddDays(day);

            // A whole-day slot (equal start and end) starts and ends at midnight.
            boundaries.Add(date);

            foreach (ShowChannelSlot slot in slots)
            {
                boundaries.Add(date + slot.Start.ToTimeSpan());
                boundaries.Add(date + slot.End.ToTimeSpan());
            }
        }

        foreach (DateTime at in boundaries.Where(b => b > local).Distinct().Order())
        {
            Guid show = Resolve(defaultShowId, slots, at);

            if (show != now)
            {
                return (at, show);
            }
        }

        return null;
    }
}
