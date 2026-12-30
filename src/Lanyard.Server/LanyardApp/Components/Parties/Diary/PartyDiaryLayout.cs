using Lanyard.App.Components.WhatsOn;
using Lanyard.Application.Services.Parties;
using Lanyard.Infrastructure.DTO.Scheduling;
using Lanyard.Infrastructure.DTO.WhatsOn;
using Lanyard.Infrastructure.Enum;

namespace Lanyard.App.Components.Parties.Diary;

public enum PartyDiaryColumnKind
{
    // Kids' parties nobody has given a room yet.
    Unplaced,

    // One of the location's rooms, or a room typed on a booking that day.
    Room,

    // Hires that have no room of their own and aren't drawn across the whole day.
    Hire,

    // Parties that take the whole venue on a day something else overlaps one.
    WholeVenue
}

// Where everything on one day of the Parties diary goes: the hours down the side, a column for each
// room, side-by-side lanes for what overlaps, and the gaps that can still be booked. Pure, so the
// rules can be tested without rendering.
public static class PartyDiaryLayout
{
    // The hours always shown, so an empty day still has something to book into.
    public const int DefaultStartHour = 10;
    public const int DefaultEndHour = 18;

    // The shortest gap worth offering.
    public const int MinimumGapMinutes = 60;

    // Two parties this far apart can be drawn one over the other on a phone and still both be read.
    public const int InsetMinutes = 60;

    public record Block(WhatsOnItem Item, int Start, int End, int Lane, int Lanes, bool Overlaps, bool Inset);

    public record Gap(int Start, int End);

    public record Column(PartyDiaryColumnKind Kind, string? Room, List<Block> Blocks, List<Gap> Gaps)
    {
        public int Lanes => Blocks.Count == 0 ? 1 : Blocks.Max(x => x.Lanes);

        public int Count => Blocks.Count(x => !x.Item.IsCancelled);
    }

    public record Clash(WhatsOnItem First, WhatsOnItem Second, string? Room, DateTime FromUtc, DateTime ToUtc);

    // Whole: hires that take the whole venue, drawn across every column.
    public record Day(DateOnly Date, TimelineLayout.Window Window, List<Column> Columns, List<Block> Whole, List<Clash> Clashes, int? NowMinute = null, bool Past = false)
    {
        // Coming parties the room rules found nowhere for. One that's on with a whole-venue hire has a clash that says so.
        public IEnumerable<WhatsOnItem> NeedRoom => Columns
            .SelectMany(x => x.Blocks)
            .Where(x => x.Item.NeedsRoom && !x.Overlaps && !Past && !(x.Start <= NowMinute))
            .Select(x => x.Item)
            .OrderBy(x => x.StartUtc);
    }

    // nowMinute is null unless Date is today; past is true for a day that's over. Neither offers a
    // gap that has already gone.
    public static Day Build(DateOnly date, IReadOnlyList<WhatsOnItem> items, IReadOnlyList<string> rooms, int? nowMinute, bool past)
    {
        TimelineLayout.Window window = WindowFor(items, date);
        List<Clash> clashes = ClashesIn(items);
        HashSet<Guid> clashing = [.. clashes.SelectMany(x => new[] { x.First.Id, x.Second.Id })];

        // Across every column only while nothing else is on: anything underneath would be hidden.
        List<WhatsOnItem> whole = [.. items.Where(x => x.TakesWholeVenue && !items.Any(other => other.Id != x.Id && Overlap(x, other, date)))];
        List<WhatsOnItem> loose = [.. items.Where(x => PartyRooms.Normalise(x.Room) is null && !x.TakesWholeVenue)];
        List<WhatsOnItem> beside = [.. items.Where(x => x.TakesWholeVenue && !whole.Contains(x))];
        List<WhatsOnItem> unplaced = [.. loose.Where(x => !x.CountsGuests)];
        List<WhatsOnItem> hires = [.. loose.Where(x => x.CountsGuests)];
        List<string> named = AllRooms(rooms, items);

        // What takes up every room: a live hire of the whole venue, or a cancelled one drawn across them.
        List<WhatsOnItem> everywhere = [.. items.Where(x => x.TakesWholeVenue && (!x.IsCancelled || whole.Contains(x)))];

        List<Column> columns = [];

        // Without any rooms the day still needs somewhere to book into, so the one column gets the gaps.
        if (unplaced.Count > 0 || named.Count == 0)
        {
            columns.Add(new Column(PartyDiaryColumnKind.Unplaced, null, Blocks(unplaced, date, clashing),
                named.Count == 0 ? GapsIn([.. items.Where(x => !x.IsCancelled || unplaced.Contains(x)), .. everywhere], date, window, nowMinute, past) : []));
        }

        if (beside.Count > 0)
        {
            columns.Add(new Column(PartyDiaryColumnKind.WholeVenue, null, Blocks(beside, date, clashing), []));
        }

        if (hires.Count > 0)
        {
            columns.Add(new Column(PartyDiaryColumnKind.Hire, null, Blocks(hires, date, clashing), []));
        }

        foreach (string room in named)
        {
            List<WhatsOnItem> inRoom = [.. items.Where(x => IsIn(room, x))];

            columns.Add(new Column(PartyDiaryColumnKind.Room, room, Blocks(inRoom, date, clashing),
                GapsIn([.. inRoom, .. everywhere], date, window, nowMinute, past)));
        }

        return new Day(date, window, columns, Blocks(whole, date, clashing), clashes, nowMinute, past);
    }

    // The location's rooms in their own order, then any others typed on these bookings.
    public static List<string> AllRooms(IReadOnlyList<string> rooms, IEnumerable<WhatsOnItem> items) =>
        [.. rooms, .. items
            .Select(x => PartyRooms.Normalise(x.Room))
            .OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(x => !rooms.Any(room => PartyRooms.Matches(room, x)))
            .Order(StringComparer.OrdinalIgnoreCase)];

    public static bool IsIn(string room, WhatsOnItem item) =>
        PartyRooms.Normalise(item.Room) is not null && PartyRooms.Matches(room, item.Room);

    public record Availability(bool IsFree, string Text);

    // What a room's button says for a party that would have it between these times: "Free until 15:00",
    // "Taken until 14:00".
    public static Availability ForRoom(string room, DateTime startUtc, DateTime endUtc, IEnumerable<WhatsOnItem> items, Guid? except = null)
    {
        List<WhatsOnItem> blocking = [.. items
            .Where(x => !x.IsCancelled && x.Id != except && (x.TakesWholeVenue || IsIn(room, x)))
            .OrderBy(x => x.InRoomFromUtc)];

        List<WhatsOnItem> taken = [.. blocking.Where(x => x.InRoomFromUtc < endUtc && x.InRoomUntilUtc > startUtc)];

        if (taken.Count > 0)
        {
            DateTime until = taken.Max(x => x.InRoomUntilUtc);

            // Straight on to the next one, if that starts before there would be time for a gap.
            while (blocking.FirstOrDefault(x => x.InRoomUntilUtc > until && x.InRoomFromUtc <= until) is WhatsOnItem next)
            {
                until = next.InRoomUntilUtc;
            }

            return new Availability(false, $"Taken until {RotaFormat.LocalTime(until)}");
        }

        DateOnly day = RotaTime.LocalDate(startUtc);

        return blocking.FirstOrDefault(x => x.InRoomFromUtc >= endUtc && x.LocalDate == day) is WhatsOnItem later
            ? new Availability(true, $"Free until {RotaFormat.LocalTime(later.InRoomFromUtc)}")
            : new Availability(true, "Free");
    }

    private static TimelineLayout.Window WindowFor(IEnumerable<WhatsOnItem> items, DateOnly date)
    {
        int start = DefaultStartHour;
        int end = DefaultEndHour;

        foreach (WhatsOnItem item in items)
        {
            (int from, int to) = TimelineLayout.Minutes(item, date);
            start = Math.Min(start, from / 60);
            end = Math.Max(end, (to + 59) / 60);
        }

        return new TimelineLayout.Window(start, Math.Min(24, end));
    }

    private static bool Overlap(WhatsOnItem a, WhatsOnItem b, DateOnly date)
    {
        (int aStart, int aEnd) = TimelineLayout.Minutes(a, date);
        (int bStart, int bEnd) = TimelineLayout.Minutes(b, date);

        return aStart < bEnd && bStart < aEnd;
    }

    private static List<Block> Blocks(IReadOnlyList<WhatsOnItem> items, DateOnly date, HashSet<Guid> clashing)
    {
        List<TimelineLayout.Block> laid = TimelineLayout.Layout(items, date);

        return [.. laid.Select(x => new Block(x.Item, x.StartMinute, x.EndMinute, x.Lane, x.Lanes, clashing.Contains(x.Item.Id),
            Inset: x.Lanes == 2 && laid
                .Where(other => other.Item.Id != x.Item.Id && other.StartMinute < x.EndMinute && x.StartMinute < other.EndMinute)
                .All(other => Math.Abs(other.StartMinute - x.StartMinute) >= InsetMinutes)))];
    }

    private static List<Gap> GapsIn(IEnumerable<WhatsOnItem> taking, DateOnly date,
        TimelineLayout.Window window, int? nowMinute, bool past)
    {
        if (past)
        {
            return [];
        }

        // Cancelled parties count too when they're shown, or the button would sit underneath one.
        IEnumerable<(int Start, int End)> busy = taking
            .Select(x => TimelineLayout.Minutes(x, date))
            .OrderBy(x => x.Start);

        // The next quarter of an hour: nobody books a party for 14:07.
        int from = nowMinute is int now ? Math.Max(window.StartMinute, (now + 14) / 15 * 15) : window.StartMinute;
        List<Gap> gaps = [];

        foreach ((int start, int end) in busy.Append((window.EndMinute, window.EndMinute)))
        {
            if (start - from >= MinimumGapMinutes)
            {
                gaps.Add(new Gap(from, start));
            }

            from = Math.Max(from, end);
        }

        return gaps;
    }

    private static DateTime Earlier(DateTime a, DateTime b) => a < b ? a : b;

    private static DateTime Later(DateTime a, DateTime b) => a > b ? a : b;

    // Two live bookings in one room at once, or anything else on while the whole venue is hired out.
    private static List<Clash> ClashesIn(IEnumerable<WhatsOnItem> items)
    {
        // The one being booked says which rooms are taken itself.
        List<WhatsOnItem> live = [.. items.Where(x => !x.IsCancelled && x.Id != Guid.Empty).OrderBy(x => x.StartUtc).ThenBy(x => x.Title)];
        List<Clash> clashes = [];

        for (int i = 0; i < live.Count; i++)
        {
            for (int j = i + 1; j < live.Count; j++)
            {
                (WhatsOnItem first, WhatsOnItem second) = (live[i], live[j]);
                string? room = PartyRooms.Normalise(first.Room);
                bool sameRoom = room is not null && IsIn(room, second);

                if (!sameRoom && !first.TakesWholeVenue && !second.TakesWholeVenue)
                {
                    continue;
                }

                // Two parties can be on at once and still have the same room one after the other.
                (DateTime fromUtc, DateTime toUtc) = sameRoom
                    ? (Later(first.InRoomFromUtc, second.InRoomFromUtc), Earlier(first.InRoomUntilUtc, second.InRoomUntilUtc))
                    : (second.StartUtc, Earlier(first.EndUtc, second.EndUtc));

                if (fromUtc < toUtc)
                {
                    clashes.Add(new Clash(first, second, sameRoom ? room : null, fromUtc, toUtc));
                }
            }
        }

        return clashes;
    }
}
