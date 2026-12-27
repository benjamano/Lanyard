using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;

namespace Lanyard.Application.Services.Parties;

/// <summary>A location's automatic rooms setting. Rooms are its active ones, in their own order. Parties
/// booked before SinceUtc are left alone; null covers them all.</summary>
public record PartyRoomRule(IReadOnlyList<string> Words, string LaserRoom, IReadOnlyList<string> Rooms, DateTime? SinceUtc);

/// <summary>
/// Which room each party goes in when a location's rooms are set automatically. Laser parties go in the
/// laser room, or the next free one if it's taken. Everyone else goes in the other rooms and never in the
/// laser room. A room a person chose is never changed, and on the day itself nothing that has a room moves
/// unless someone changes its time or brings it back.
/// </summary>
public static class PartyRoomRules
{
    // "Shoot & Slide" is a laser party too.
    public const string DefaultWords = "laser, lazer, shoot";

    private record Occupied(string? Room, DateTime StartUtc, DateTime EndUtc);

    public static IReadOnlyList<string> ParseWords(string? words) =>
        [.. (words ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)];

    public static bool IsLaser(PartyBooking booking, IReadOnlyList<string> words) =>
        booking.HireKind is PrivateHireKind kind
            ? kind != PrivateHireKind.PlayOnly
            : words.Any(word => booking.PartyType.Contains(word, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The room for every party the rule looks after on these days, null for one that doesn't fit. A party
    /// that isn't in the result is to be left as it is. <paramref name="moved"/> are the parties whose own
    /// times have just changed: they give way to the ones already in a room. <paramref name="startAgain"/>
    /// forgets where the rule put parties before, for when the setting itself changes.
    /// </summary>
    public static Dictionary<Guid, string?> Plan(PartyRoomRule rule, IReadOnlyCollection<PartyBooking> bookings, IReadOnlySet<DateOnly> days,
        IReadOnlySet<Guid> moved, DateTime nowUtc, bool startAgain = false)
    {
        DateOnly today = RotaTime.Today(nowUtc);
        List<PartyBooking> booked = [.. bookings
            .Where(x => x.Status == PartyBookingStatus.Booked)
            .OrderBy(x => x.StartUtc)
            .ThenBy(x => x.CreateDate)
            .ThenBy(x => x.Id)];

        List<PartyBooking> ours = [.. booked.Where(x => days.Contains(RotaTime.LocalDate(x.StartUtc)) && IsOurs(x, rule, moved, today, nowUtc))];
        List<Occupied> occupied = [.. booked.Except(ours).Where(x => Room(x) is not null || TakesEveryRoom(x)).Select(x => Taking(x, TakesEveryRoom(x) ? null : Room(x)))];
        Dictionary<Guid, string?> plan = ours.ToDictionary(x => x.Id, _ => (string?)null);

        // It already has every room, and giving it one would leave the others looking free.
        List<PartyBooking> wholeVenue = [.. ours.Where(TakesEveryRoom)];
        occupied.AddRange(wholeVenue.Select(x => Taking(x, null)));

        List<PartyBooking> waiting = [.. ours.Except(wholeVenue)];
        List<string> otherRooms = [.. rule.Rooms.Where(x => !PartyRooms.Matches(rule.LaserRoom, x))];

        bool HasRoom(PartyBooking party) => Room(party) is string room && rule.Rooms.Any(x => PartyRooms.Matches(x, room));
        bool Stays(PartyBooking party) => !startAgain && !moved.Contains(party.Id) && HasRoom(party);
        bool Laser(PartyBooking party) => IsLaser(party, rule.Words);
        bool InLaserRoom(PartyBooking party) => Room(party) is string room && PartyRooms.Matches(rule.LaserRoom, room);

        void Place(Func<PartyBooking, bool> which, Func<PartyBooking, IEnumerable<string>> rooms)
        {
            foreach (PartyBooking party in waiting.Where(which).ToList())
            {
                if (rooms(party).FirstOrDefault(room => IsFree(room, party, occupied)) is string free)
                {
                    plan[party.Id] = free;
                    occupied.Add(Taking(party, free));
                    waiting.Remove(party);
                }
            }
        }

        // On the day, a party whose time has changed keeps its room if it can.
        Place(x => HasRoom(x) && RotaTime.LocalDate(x.StartUtc) == today && (Laser(x) || !InLaserRoom(x)), x => [Room(x)!]);
        Place(x => Laser(x) && Stays(x) && InLaserRoom(x), _ => [rule.LaserRoom]);
        Place(Laser, _ => [rule.LaserRoom]);
        Place(x => Stays(x) && (Laser(x) || !InLaserRoom(x)), x => [Room(x)!]);
        Place(Laser, _ => otherRooms);
        Place(x => !Laser(x), _ => otherRooms);

        return plan;
    }

    private static bool IsOurs(PartyBooking party, PartyRoomRule rule, IReadOnlySet<Guid> moved, DateOnly today, DateTime nowUtc)
    {
        if (party.RoomSource == PartyRoomSource.Person || party.StartUtc <= nowUtc)
        {
            return false;
        }

        if (party.RoomSource == PartyRoomSource.NotChosen && (Room(party) is not null || party.CreateDate < rule.SinceUtc))
        {
            return false;
        }

        return Room(party) is null || RotaTime.LocalDate(party.StartUtc) != today || moved.Contains(party.Id) || TakesEveryRoom(party);
    }

    /// <summary>Whether the rule looks after this party and found it no room.</summary>
    public static bool NeedsRoom(PartyBooking party, DateTime? sinceUtc) =>
        party.Status == PartyBookingStatus.Booked && Room(party) is null && !TakesEveryRoom(party)
        && (party.RoomSource == PartyRoomSource.Automatic || (party.RoomSource == PartyRoomSource.NotChosen && !(party.CreateDate < sinceUtc)));

    private static string? Room(PartyBooking party) => PartyRooms.Normalise(party.Room);

    // The same hire the diary draws across every room, before anything automatic gave it one.
    public static bool TakesEveryRoom(PartyBooking party) =>
        party.HireKind == PrivateHireKind.LaserTagAndPlay && (Room(party) is null || party.RoomSource == PartyRoomSource.Automatic);

    private static Occupied Taking(PartyBooking party, string? room) => new(room, party.StartUtc,
        party.EndUtc.AddMinutes(party.DelayStartUtc == party.StartUtc ? party.DelayMinutes : 0));

    private static bool IsFree(string room, PartyBooking party, List<Occupied> occupied)
    {
        TimeSpan gap = TimeSpan.FromMinutes(PartyDayRules.TightRoomMinutes);
        DateTime endUtc = Taking(party, room).EndUtc;

        return !occupied.Any(x => (x.Room is null || PartyRooms.Matches(x.Room, room))
            && party.StartUtc < x.EndUtc + gap && x.StartUtc < endUtc + gap);
    }
}
