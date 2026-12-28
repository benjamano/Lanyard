using Lanyard.Infrastructure.DTO.Parties;
using Lanyard.Infrastructure.DTO.Scheduling;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;

namespace Lanyard.Application.Services.Parties;

/// <summary>What happens at a party and when, worked out from its booking and what staff have marked.</summary>
public static class PartyDayRules
{
    public const int ClearRoomMinutes = 10;
    public const int MaxDelayMinutes = 240;

    // A party nobody marked leaves the list this long after it was due to be cleared, or a venue that
    // forgets one ends the day with a list of late parties that went home hours ago.
    public const int ForgottenAfterMinutes = 60;

    // Less than this between one party leaving a room and the next one needing it is worth a warning.
    public const int TightRoomMinutes = 20;

    // How soon something counts as next rather than later.
    public const int NextWithinMinutes = 40;

    public static PartyDayParty Describe(PartyBooking booking, PartyLocationSettings? settings, IEnumerable<PartyDayStep> marks, DateTime nowUtc, PartyRoomSetup? rooms = null)
    {
        // Its own day, which is yesterday for one still going after midnight.
        DateOnly day = RotaTime.LocalDate(booking.StartUtc);
        int delay = booking.DelayStartUtc == booking.StartUtc ? booking.DelayMinutes : 0;
        Dictionary<PartyDayStepKind, DateTime> done = marks
            .Where(x => x.IsActive && x.Day == day && x.PartyBookingId == booking.Id)
            .GroupBy(x => x.Step)
            .ToDictionary(x => x.Key, x => x.Min(y => y.DoneUtc));

        List<PartyDayStepView> steps = [.. Plan(booking, settings)
            .Select(x => new PartyDayStepView(x.Kind, x.AtUtc, x.AtUtc.AddMinutes(delay), done.TryGetValue(x.Kind, out DateTime at) ? at : null))];

        // Only while they might still come, not for the rest of the day if nobody marked them in.
        bool lateToArrive = steps[0].IsLate(nowUtc) && nowUtc < booking.EndUtc.AddMinutes(delay);
        string name = booking.IsPrivateHire ? booking.ContactName.Trim() : booking.ChildName.Trim();

        (DateTime roomFromUtc, DateTime roomUntilUtc) = rooms is null || booking.TakesWholeVenue
            ? (booking.StartUtc, booking.EndUtc)
            : PartyRoomRules.RoomTimes(booking, PartyRoomRules.RuleFor(booking, rooms.Rules));

        return new PartyDayParty
        {
            Id = booking.Id,
            LocationId = booking.LocationId,
            Title = booking.IsPrivateHire
                ? name.Length == 0 ? "Private hire" : $"Private hire · {name}"
                : LongTitle(name, booking.ChildAgeTurning),
            ShortTitle = booking.IsPrivateHire
                ? name.Length == 0 ? "Private hire" : name
                : BriefTitle(name, booking.ChildAgeTurning),
            ChildName = booking.IsPrivateHire ? null : Blank(name),
            ChildAge = booking.IsPrivateHire ? null : booking.ChildAgeTurning,
            PartyType = booking.HireKind is PrivateHireKind kind ? kind.Label() : Blank(booking.PartyType),
            IsPrivateHire = booking.IsPrivateHire,
            IsProvisional = booking.ExternalIsProvisional,
            Guests = booking.ExpectedChildren,
            Adults = booking.ExpectedAdults,
            Room = PartyRooms.Normalise(booking.Room),
            TakesWholeVenue = booking.TakesWholeVenue,
            HostUserId = booking.PartyHostUserId,
            HostName = booking.PartyHost is null ? null : RotaNames.For(booking.PartyHost),
            MenuType = booking.IsPrivateHire ? null : booking.MenuType,
            AllergyNotes = Blank(booking.AllergyNotes),
            HasAllergies = Blank(booking.AllergyNotes) is not null,
            Notes = Blank(booking.Notes),
            Phone = lateToArrive ? Blank(booking.ContactPhone) : null,
            StartUtc = booking.StartUtc,
            EndUtc = booking.EndUtc,
            RoomFromUtc = roomFromUtc,
            RoomUntilUtc = roomUntilUtc,
            DelayMinutes = delay,
            Steps = steps
        };
    }

    private static string LongTitle(string? name, int? age) =>
        string.IsNullOrEmpty(name) ? "Party" : age is int turning ? $"{name}, turning {turning}" : name;

    private static string BriefTitle(string? name, int? age) =>
        string.IsNullOrEmpty(name) ? "Party" : age is int turning ? $"{name}, {turning}" : name;

    /// <summary>The party as a screen on a wall may show it. Whoever hired the venue is never named.</summary>
    public static PartyDayParty ForScreen(PartyDayParty party, bool showNames, bool showAllergies)
    {
        string? name = showNames ? PartyScreen.FirstName(party.ChildName) : null;
        int? age = name is null ? null : party.ChildAge;

        return party with
        {
            Title = party.IsPrivateHire ? "Private hire" : LongTitle(name, age),
            ShortTitle = party.IsPrivateHire ? "Private hire" : BriefTitle(name, age),
            ChildName = name,
            ChildAge = age,
            HostUserId = null,
            HostName = PartyScreen.FirstName(party.HostName),
            AllergyNotes = null,
            HasAllergies = showAllergies && party.HasAllergies,
            Notes = null,
            Phone = null
        };
    }

    // Arrival first and finish then clearing up last, with laser tag and food by their times between.
    private static List<(PartyDayStepKind Kind, DateTime AtUtc)> Plan(PartyBooking booking, PartyLocationSettings? settings)
    {
        List<(PartyDayStepKind Kind, DateTime AtUtc)> between = [];

        if (booking.LaserTagTimeUtc is DateTime laser)
        {
            between.Add((PartyDayStepKind.LaserTag, laser));
        }

        // Just Step sends no food time, so those parties eat when the location's parties usually do.
        DateTime? eat = booking.EatTimeUtc
            ?? (!booking.IsPrivateHire && settings?.EatTimeOffsetMinutes is int offset && booking.StartUtc.AddMinutes(offset) < booking.EndUtc
                ? booking.StartUtc.AddMinutes(offset)
                : null);

        if (eat is DateTime food)
        {
            between.Add((PartyDayStepKind.Food, food));
        }

        return
        [
            (PartyDayStepKind.Arrival, booking.StartUtc),
            .. between.OrderBy(x => x.AtUtc),
            (PartyDayStepKind.Finish, booking.EndUtc),
            (PartyDayStepKind.ClearRoom, booking.EndUtc.AddMinutes(ClearRoomMinutes))
        ];
    }

    /// <summary>Whether the party still has something to do, and hasn't simply been forgotten.</summary>
    public static bool IsOnList(PartyDayParty party, DateTime nowUtc) =>
        party.Next is not null && IsStillOn(party, nowUtc);

    /// <summary>Whether it's before the time a party is given up on. One that runs past midnight is still today's until then.</summary>
    public static bool IsStillOn(PartyDayParty party, DateTime nowUtc) =>
        nowUtc < party.Steps[^1].DueUtc.AddMinutes(ForgottenAfterMinutes);

    /// <summary>A location's rooms, with who is in each and who has it next.</summary>
    public static List<PartyDayRoom> Rooms(PartyDayBoard board, DateTime nowUtc)
    {
        List<PartyDayParty> parties = [.. board.Parties.Where(x => IsOnList(x, nowUtc))];

        // Rooms typed on a booking but not in the location's list still count.
        IEnumerable<string> names = board.Rooms
            .Concat(parties.Select(x => x.Room).OfType<string>())
            .Distinct(StringComparer.OrdinalIgnoreCase);

        return [.. names.Select(name =>
        {
            List<PartyDayParty> here = [.. parties.Where(x => x.TakesWholeVenue || string.Equals(x.Room, name, StringComparison.OrdinalIgnoreCase))];
            // Whoever is in it, or failing that whoever left it to be cleared.
            List<PartyDayParty> been = [.. here.Where(x => x.HasArrived && !x.IsWaitingForRoom(nowUtc) && !x.IsDoneWithRoom(nowUtc))];
            PartyDayParty? current = been.FirstOrDefault(x => !x.HasLeft) ?? been.FirstOrDefault();
            PartyDayParty? next = here.OrderBy(x => x.NeedsRoomUtc).FirstOrDefault(x => x.IsWaitingForRoom(nowUtc) && (current is null || IsAfter(x, current)));
            bool tight = current is not null && next is not null
                && (next.NeedsRoomUtc - current.LeavesRoomUtc).TotalMinutes < TightRoomMinutes;

            return new PartyDayRoom(name, current, next, tight);
        })];
    }

    /// <summary>The party that needs the same room, or any of them when one has the whole venue, before this one would be out of it, if what's left of this one moved.</summary>
    public static PartyDayParty? RoomClash(PartyDayBoard board, PartyDayParty party, int delayMinutes, DateTime nowUtc)
    {
        if ((party.Room is null && !party.TakesWholeVenue) || party.HasLeft || party.IsDoneWithRoom(nowUtc))
        {
            return null;
        }

        DateTime leavesUtc = party.RoomUntilUtc.AddMinutes(delayMinutes);

        return board.Parties.OrderBy(x => x.NeedsRoomUtc).FirstOrDefault(x => x.Id != party.Id && x.IsWaitingForRoom(nowUtc) && IsOnList(x, nowUtc)
            && (party.TakesWholeVenue || x.TakesWholeVenue || string.Equals(x.Room, party.Room, StringComparison.OrdinalIgnoreCase))
            && IsAfter(x, party) && x.NeedsRoomUtc < leavesUtc && x.LeavesRoomUtc > party.NeedsRoomUtc);
    }

    // Booked to arrive later, or to have its room later.
    private static bool IsAfter(PartyDayParty party, PartyDayParty other) => party.StartUtc >= other.StartUtc || party.RoomFromUtc >= other.RoomFromUtc;

    private static string? Blank(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
}
