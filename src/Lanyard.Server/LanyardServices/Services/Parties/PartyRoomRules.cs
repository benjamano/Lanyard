using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;

namespace Lanyard.Application.Services.Parties;

/// <summary>A location's automatic rooms, ready to plan with. Rules are in order, highest priority first.
/// Rooms are its active ones. Parties booked before SinceUtc stay as they are; null covers them all. Holds is how
/// many children each room takes; a room that isn't in it takes any number.</summary>
public record PartyRoomSetup(IReadOnlyList<PartyRoomPick> Rules, IReadOnlyList<string> Rooms, int ClearMinutes, DateTime? SinceUtc,
    IReadOnlyDictionary<string, int>? Holds = null);

/// <summary>One rule: the parties it matches, and either the whole venue or the rooms to try, first choice first.</summary>
public record PartyRoomPick(IReadOnlyList<string> Words, bool AnyPrivateHire, bool AllOthers, bool WholeVenue, IReadOnlyList<string> Rooms,
    int FromMinutes = 0, int? ForMinutes = null);

/// <summary>Where a party goes. With no room and not the whole venue, nothing was free.</summary>
public record PartyPlace(string? Room, bool WholeVenue = false);

/// <summary>
/// Which room each party goes in when a location's rooms are set automatically. The first of the location's
/// rules to match a party is the one for it, and a higher rule gets its first choice before a lower one. No party
/// is put in a room that's too small for it: one that only fits in one room gets it before any other, and under
/// the same rule the party with the most children goes first. A
/// room a person chose is only changed when the party's rule gives it the whole venue, and on the day itself
/// nothing that has a room moves unless someone changes its time or brings it back.
/// </summary>
public static class PartyRoomRules
{
    private record Occupied(string? Room, DateTime StartUtc, DateTime EndUtc);

    public static IReadOnlyList<string> ParseWords(string? words) =>
        [.. (words ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>The setup for a location's active rules and rooms. A rule skips a room that has been removed.</summary>
    public static PartyRoomSetup Setup(PartyLocationSettings settings, IEnumerable<PartyRoomRule> rules, IReadOnlyCollection<PartyRoom> rooms) => new(
        [.. rules
            .OrderBy(x => x.AllOthers)
            .ThenBy(x => x.SortOrder)
            .Select(x => new PartyRoomPick(ParseWords(x.Words), x.AnyPrivateHire, x.AllOthers, x.WholeVenue,
                [.. x.RoomIds.Select(id => rooms.FirstOrDefault(room => room.Id == id)?.Name).OfType<string>()], x.FromMinutes, x.ForMinutes))],
        [.. rooms.Select(x => x.Name)],
        settings.AutoRoomClearMinutes,
        settings.AutoRoomSinceUtc,
        Holds(rooms));

    /// <summary>How many children each room takes, without the rooms that have no limit.</summary>
    public static Dictionary<string, int> Holds(IEnumerable<PartyRoom> rooms) =>
        rooms.Where(x => x.MaxChildren is not null)
            .GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(x => x.Key, x => x.First().MaxChildren!.Value);

    /// <summary>Whether a room takes all of a party's children. No number on either is no limit.</summary>
    public static bool IsBigEnough(string room, PartyBooking party, PartyRoomSetup setup) =>
        HoldsFewerThan(party.ExpectedChildren, room, setup.Holds) is null;

    /// <summary>How many a room takes when that's fewer than are coming, otherwise null.</summary>
    public static int? HoldsFewerThan(int children, string room, IReadOnlyDictionary<string, int>? holds) => holds?
        .Where(x => PartyRooms.Matches(x.Key, room) && children > x.Value)
        .Select(x => (int?)x.Value)
        .FirstOrDefault();

    /// <summary>The rooms a party's rule would give it that are too small for its children.</summary>
    public static List<string> TooBigFor(PartyBooking party, PartyRoomSetup setup) =>
        [.. (RuleFor(party, setup.Rules)?.Rooms ?? []).Where(x => !IsBigEnough(x, party, setup))];

    /// <summary>Whether a party has more children than any room at the location takes.</summary>
    public static bool NoRoomIsBigEnough(PartyBooking party, PartyRoomSetup setup) =>
        setup.Rooms.Count > 0 && setup.Rooms.All(x => !IsBigEnough(x, party, setup));

    /// <summary>The rule for a party: the first that matches its type, or null when none does.</summary>
    public static PartyRoomPick? RuleFor(PartyBooking party, IReadOnlyList<PartyRoomPick> rules) => rules.FirstOrDefault(x => Matches(x, party));

    private static bool Matches(PartyRoomPick rule, PartyBooking party) => rule.AllOthers || Matches(rule, party.PartyType, party.HireKind);

    /// <summary>Whether the rule's own words or its private hire box match a type of party.</summary>
    public static bool Matches(PartyRoomPick rule, string partyType, PrivateHireKind? hireKind) =>
        (rule.AnyPrivateHire && hireKind is not null)
        || rule.Words.Any(word => partyType.Contains(word, StringComparison.OrdinalIgnoreCase)
            || hireKind?.Label().Contains(word, StringComparison.OrdinalIgnoreCase) == true);

    /// <summary>Whether a type of party takes every room: its rule says so, or it's a Laser tag + Play hire.</summary>
    public static bool GivesWholeVenue(string partyType, PrivateHireKind? hireKind, IReadOnlyList<PartyRoomPick> rules) =>
        hireKind == PrivateHireKind.LaserTagAndPlay || rules.FirstOrDefault(x => x.AllOthers || Matches(x, partyType, hireKind))?.WholeVenue == true;

    /// <summary>The type a booking is saved with. A hire has none, but one from Just Step keeps the type it came with.</summary>
    public static string SavedType(string? partyType, PrivateHireKind? hireKind, PartyBooking? saved) =>
        hireKind is null ? partyType?.Trim() ?? string.Empty : saved is { ExternalRef: not null } ? saved.PartyType : string.Empty;

    /// <summary>
    /// Whether a party being booked or changed will have the whole venue whatever room is picked for it, so there's
    /// none to offer. <paramref name="saved"/> is the party as it was, or null for a new one.
    /// </summary>
    public static bool WillTakeWholeVenue(string? partyType, PrivateHireKind? hireKind, int locationId, DateTime startUtc, DateTime endUtc, PartyBooking? saved, PartyRoomSetup? setup, DateTime nowUtc)
    {
        string type = SavedType(partyType, hireKind, saved);

        if (setup is null || !GivesWholeVenue(type, hireKind, setup.Rules))
        {
            return false;
        }

        if (saved?.TakesWholeVenue == true)
        {
            return true;
        }

        // A party that's moved is placed again, even on the day.
        bool moved = saved is not null && (saved.StartUtc != startUtc || saved.EndUtc != endUtc || saved.LocationId != locationId);

        return startUtc > nowUtc
            && (saved is null || saved.PartyType != type || saved.HireKind != hireKind
                || (!(saved.CreateDate < setup.SinceUtc) && (moved || RotaTime.LocalDate(startUtc) != RotaTime.Today(nowUtc))));
    }

    /// <summary>Whether the rules look after this party and found it no room.</summary>
    public static bool NeedsRoom(PartyBooking party, PartyRoomSetup setup) =>
        party.Status == PartyBookingStatus.Booked && Room(party) is null && !party.TakesWholeVenue && RuleFor(party, setup.Rules) is not null
        && (party.RoomSource == PartyRoomSource.Automatic || (party.RoomSource == PartyRoomSource.NotChosen && !(party.CreateDate < setup.SinceUtc)));

    /// <summary>
    /// The place for every party the rules look after on these days. A party that isn't in the result is to be
    /// left as it is. <paramref name="moved"/> are the parties whose own times have just changed: they give way
    /// to the ones already in a room. <paramref name="retyped"/> are the ones that are now another type.
    /// </summary>
    public static Dictionary<Guid, PartyPlace> Plan(PartyRoomSetup setup, IReadOnlyCollection<PartyBooking> bookings, IReadOnlySet<DateOnly> days,
        IReadOnlySet<Guid> moved, IReadOnlySet<Guid> retyped, DateTime nowUtc)
    {
        DateOnly today = RotaTime.Today(nowUtc);
        List<PartyBooking> booked = [.. bookings
            .Where(x => x.Status == PartyBookingStatus.Booked)
            .OrderBy(x => x.StartUtc)
            .ThenBy(x => x.CreateDate)
            .ThenBy(x => x.Id)];
        Dictionary<Guid, PartyRoomPick?> rules = booked.ToDictionary(x => x.Id, x => RuleFor(x, setup.Rules));

        // Placed before the rules changed for new bookings only, so it keeps what it has while it can.
        bool Settled(PartyBooking party) => party.CreateDate < setup.SinceUtc && !retyped.Contains(party.Id)
            && (Room(party) is not null || party.RoomSource == PartyRoomSource.WholeVenue);

        // Its rule comes before the room somebody picked, unless it was booked before the rules or it's the day itself.
        bool LosesPersonsRoom(PartyBooking party) =>
            (party.RoomSource == PartyRoomSource.Person || (party.RoomSource == PartyRoomSource.NotChosen && Room(party) is not null))
            && GivesWholeVenue(party.PartyType, party.HireKind, setup.Rules)
            && (retyped.Contains(party.Id)
                || (!(party.CreateDate < setup.SinceUtc) && (moved.Contains(party.Id) || RotaTime.LocalDate(party.StartUtc) != today)));

        bool GetsWholeVenue(PartyBooking party) => TakesEveryRoom(party) || LosesPersonsRoom(party)
            || (Settled(party) ? party.TakesWholeVenue : rules[party.Id]!.WholeVenue);

        bool IsOurs(PartyBooking party)
        {
            if (!days.Contains(RotaTime.LocalDate(party.StartUtc)) || party.StartUtc <= nowUtc)
            {
                return false;
            }

            if (LosesPersonsRoom(party))
            {
                return true;
            }

            if ((rules[party.Id] is null && !TakesEveryRoom(party)) || party.RoomSource == PartyRoomSource.Person)
            {
                return false;
            }

            if (party.RoomSource == PartyRoomSource.NotChosen && (Room(party) is not null || party.CreateDate < setup.SinceUtc))
            {
                return false;
            }

            return Room(party) is null || RotaTime.LocalDate(party.StartUtc) != today || moved.Contains(party.Id)
                || TakesEveryRoom(party) || (retyped.Contains(party.Id) && rules[party.Id]!.WholeVenue);
        }

        Occupied Taking(PartyBooking party, string? room)
        {
            (DateTime startUtc, DateTime endUtc) = room is null ? (party.StartUtc, party.EndUtc) : RoomTimes(party, rules[party.Id]);

            return new Occupied(room, startUtc, endUtc.AddMinutes(party.DelayStartUtc == party.StartUtc ? party.DelayMinutes : 0));
        }

        List<PartyBooking> ours = [.. booked.Where(IsOurs)];
        List<PartyBooking> wholeVenue = [.. ours.Where(GetsWholeVenue)];
        List<PartyBooking> others = [.. booked.Except(ours)];
        List<Occupied> everyRoom = [.. wholeVenue.Concat(others.Where(x => x.TakesWholeVenue || TakesEveryRoom(x))).Select(x => Taking(x, null))];
        List<Occupied> occupied = [.. others.Where(x => Room(x) is not null && !TakesEveryRoom(x)).Select(x => Taking(x, Room(x)))];

        Dictionary<Guid, PartyPlace> plan = ours.ToDictionary(x => x.Id, _ => new PartyPlace(null));
        wholeVenue.ForEach(x => plan[x.Id] = new PartyPlace(null, WholeVenue: true));

        List<PartyBooking> waiting = [.. ours.Except(wholeVenue)];

        bool IsRoomFree(string room, PartyBooking party, List<Occupied> taken)
        {
            TimeSpan gap = TimeSpan.FromMinutes(setup.ClearMinutes);
            Occupied wanted = Taking(party, room);

            return !taken.Any(x => (x.Room is null || PartyRooms.Matches(x.Room, room))
                && wanted.StartUtc < x.EndUtc + gap && x.StartUtc < wanted.EndUtc + gap);
        }

        // Until a room the rules use has a limit, size has no part in any of this.
        bool sized = setup.Holds?.Keys.Any(x => setup.Rules.Any(rule => rule.Rooms.Any(room => PartyRooms.Matches(room, x)))) == true;
        List<int> sizes = sized ? [.. waiting.Select(x => x.ExpectedChildren).Distinct().OrderDescending()] : [];

        List<string> Options(PartyBooking party) => [.. rules[party.Id]!.Rooms.Where(x => IsBigEnough(x, party, setup))];

        // It's in a room its rule still gives it, or was settled in one before the rules changed. On the day it stays
        // in one it has outgrown.
        bool Fits(PartyBooking party) => Room(party) is string room && setup.Rooms.Any(x => PartyRooms.Matches(x, room))
            && (Settled(party) || (rules[party.Id]!.Rooms.Any(x => PartyRooms.Matches(x, room))
                && (IsBigEnough(room, party, setup) || RotaTime.LocalDate(party.StartUtc) == today)));

        bool Keeps(PartyBooking party) => Settled(party) && Fits(party) && (!sized || IsRoomFree(Room(party)!, party, Taken()));
        bool Stays(PartyBooking party) => !moved.Contains(party.Id) && Fits(party);
        bool InFirstChoice(PartyBooking party) => Options(party).FirstOrDefault() is string first && PartyRooms.Matches(first, Room(party));
        List<Occupied> Taken() => [.. occupied, .. everyRoom];

        // The rooms already given out, and the ones other rules' parties are staying in. Not one this rule's own would take first.
        List<Occupied> TakenOrStaying(Func<PartyBooking, bool> isUnder)
        {
            List<Occupied> first = [.. Taken(), .. waiting.Where(x => sized && isUnder(x) && Stays(x)).Select(x => Taking(x, Room(x)))];

            return [.. Taken(), .. waiting.Where(x => !isUnder(x) && Stays(x) && IsRoomFree(Room(x)!, x, first)).Select(x => Taking(x, Room(x)))];
        }

        // Whether that's its size or its rule, it has nowhere else to go.
        bool OnlyFitsOne(PartyBooking party) => sized && Options(party).Count == 1;

        void BySize(Action<Func<PartyBooking, bool>> place)
        {
            if (!sized)
            {
                place(_ => true);
            }

            foreach (int size in sizes)
            {
                place(x => x.ExpectedChildren == size);
            }
        }

        void Place(Func<PartyBooking, bool> which, Func<PartyBooking, IEnumerable<string>> rooms, Func<List<Occupied>>? taken = null)
        {
            foreach (PartyBooking party in waiting.Where(which).ToList())
            {
                if (rooms(party).FirstOrDefault(room => IsRoomFree(room, party, (taken ?? Taken)())) is string free)
                {
                    plan[party.Id] = new PartyPlace(free);
                    occupied.Add(Taking(party, free));
                    waiting.Remove(party);
                }
            }
        }

        // On the day, a party whose time has changed keeps its room if it can.
        Place(x => Fits(x) && RotaTime.LocalDate(x.StartUtc) == today, x => [Room(x)!]);

        // Settled in a room its rule wouldn't give it now: one it has outgrown, or any at all when the rule is the whole venue.
        Place(x => sized && Keeps(x) && Stays(x) && !Options(x).Any(room => PartyRooms.Matches(room, Room(x))), x => [Room(x)!]);

        // A party with only one room to go in comes before every rule.
        foreach (PartyRoomPick rule in setup.Rules)
        {
            bool IsUnder(PartyBooking party) => ReferenceEquals(rules[party.Id], rule) && OnlyFitsOne(party);

            Place(x => IsUnder(x) && Keeps(x) && Stays(x), Options);

            BySize(isSize =>
            {
                Place(x => IsUnder(x) && isSize(x) && Stays(x), Options);
                Place(x => IsUnder(x) && isSize(x), Options);
            });
        }

        foreach (PartyRoomPick rule in setup.Rules)
        {
            bool IsUnder(PartyBooking party) => ReferenceEquals(rules[party.Id], rule);

            Place(x => sized && IsUnder(x) && Keeps(x) && Stays(x), x => [Room(x)!]);

            BySize(isSize =>
            {
                bool Mine(PartyBooking party) => IsUnder(party) && isSize(party);

                Place(x => Mine(x) && Stays(x) && InFirstChoice(x), x => [Room(x)!]);
                Place(x => Mine(x) && !Keeps(x), x => Options(x).Take(1));
                Place(x => Mine(x) && Stays(x), x => [Room(x)!]);

                // It only takes its first choice from a lower rule's party, never one of the others.
                Place(Mine, x => Keeps(x) ? [Room(x)!, .. Options(x)] : Options(x), () => TakenOrStaying(IsUnder));

                // One that was settled and couldn't be kept in its room is like any other now.
                Place(x => sized && Mine(x), x => Options(x).Take(1));
            });
        }

        // A room somebody was staying in may have come free since, when they moved to another.
        foreach (PartyRoomPick rule in setup.Rules)
        {
            BySize(isSize => Place(x => sized && ReferenceEquals(rules[x.Id], rule) && isSize(x), Options));
        }

        // A party already in a room when the whole venue goes to another stays there. The diary shows the clash.
        Place(x => !moved.Contains(x.Id) && Fits(x), x => [Room(x)!], () => occupied);

        return plan;
    }

    private static string? Room(PartyBooking party) => PartyRooms.Normalise(party.Room);

    // The same hire the diary draws across every room, before anything automatic gave it one.
    private static bool TakesEveryRoom(PartyBooking party) =>
        party.HireKind == PrivateHireKind.LaserTagAndPlay && (Room(party) is null || party.RoomSource == PartyRoomSource.Automatic);

    /// <summary>The part of its time a party has its room for. A part that would be empty is the whole of it.</summary>
    public static (DateTime StartUtc, DateTime EndUtc) RoomTimes(PartyBooking party, PartyRoomPick? rule)
    {
        if (rule is null || rule.WholeVenue)
        {
            return (party.StartUtc, party.EndUtc);
        }

        DateTime startUtc = party.StartUtc.AddMinutes(rule.FromMinutes);
        DateTime endUtc = rule.ForMinutes is int minutes && startUtc.AddMinutes(minutes) < party.EndUtc ? startUtc.AddMinutes(minutes) : party.EndUtc;

        return startUtc < endUtc ? (startUtc, endUtc) : (party.StartUtc, party.EndUtc);
    }
}
