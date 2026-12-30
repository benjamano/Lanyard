using Lanyard.Application.Services.Insights;
using Lanyard.Infrastructure.DTO.Parties;
using Lanyard.Infrastructure.DTO.Scheduling;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;

namespace Lanyard.Application.Services.Parties;

/// <summary>A finished game, as far as working out who played it goes.</summary>
public record LaserGameTime(Guid Id, DateTime StartUtc);

/// <summary>Which laser games a party probably played, worked out from its booking and when each game started.</summary>
public static class PartyLaserRules
{
    /// <summary>GameResultService corrects a game's scores for this long after it ends, and never again.</summary>
    public static readonly TimeSpan ScoresFinalAfter = TimeSpan.FromSeconds(30);

    /// <summary>Parties arrive early and leave late, so games this far either side of one can still be added to it.</summary>
    public static readonly TimeSpan AroundVisit = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Nobody checks a game Lanyard adds by itself, so it takes less before the laser time than a
    /// suggestion does: a game that starts well before it is as likely to be the public's.
    /// </summary>
    public static readonly TimeSpan AutomaticLeadIn = TimeSpan.FromMinutes(3);

    /// <summary>Staff mark laser tag once the first game is under way, or later still.</summary>
    private static readonly TimeSpan MarkedLate = TimeSpan.FromMinutes(20);

    /// <summary>How late the party is running. It doesn't count once the party has been booked for another time.</summary>
    public static TimeSpan Delay(PartyBooking party) =>
        party.DelayStartUtc == party.StartUtc ? TimeSpan.FromMinutes(party.DelayMinutes) : TimeSpan.Zero;

    /// <summary>When a game can have started and still be offered to the party.</summary>
    public static (DateTime FromUtc, DateTime UntilUtc) Around(PartyBooking party) =>
        (party.StartUtc - AroundVisit, party.EndUtc + Delay(party) + AroundVisit);

    /// <summary>Whether a game added to a party still belongs to it. Not once the party has moved to another day.</summary>
    public static bool Counts(PartyBooking party, DateTime gameStartUtc)
    {
        DateOnly day = RotaTime.LocalDate(party.StartUtc);
        (DateTime fromUtc, DateTime untilUtc) = Around(party);
        DateTime dayStartUtc = RotaTime.StartOfDayUtc(day), dayEndUtc = RotaTime.StartOfDayUtc(day.AddDays(1));

        return gameStartUtc >= (fromUtc < dayStartUtc ? fromUtc : dayStartUtc) && gameStartUtc < (untilUtc > dayEndUtc ? untilUtc : dayEndUtc);
    }

    /// <summary>Nobody else is in the arena while the party is here, so every game is its own.</summary>
    public static bool HasArena(PartyBooking party) =>
        party.TakesWholeVenue || party.HireKind is PrivateHireKind.LaserTagOnly or PrivateHireKind.LaserTagAndPlay;

    /// <summary>Whether a type of party plays laser tag, by the location's own words. With no words, any type may.</summary>
    public static bool MayPlay(string? partyType, string? words)
    {
        IReadOnlyList<string> any = PartyRoomRules.ParseWords(words);

        return any.Count == 0 || any.Any(x => partyType?.Contains(x, StringComparison.OrdinalIgnoreCase) == true);
    }

    /// <summary>
    /// The games a party probably played, oldest first. All of them when it has the arena; otherwise as many as
    /// the location's parties play, from the first to start around its laser time. <paramref name="laserMarkedUtc"/>
    /// is when staff marked laser tag as started. Leave games that staff removed from the party out of <paramref name="games"/>.
    /// </summary>
    public static List<Guid> Match(PartyBooking party, PartyLocationSettings? settings, DateTime? laserMarkedUtc, IEnumerable<LaserGameTime> games) =>
        Match(party, settings, laserMarkedUtc, games, automatic: false);

    /// <summary>
    /// Whether Lanyard may add a game to a party without a person. <paramref name="added"/> is how many the party
    /// has. The caller still has to check that no other party could have played it.
    /// </summary>
    public static bool MayAddAutomatically(PartyBooking party, PartyLocationSettings settings, DateTime? laserMarkedUtc, IEnumerable<LaserGameTime> games, int added, Guid gameId)
    {
        if (party.HireKind == PrivateHireKind.PlayOnly)
        {
            return false;
        }

        // Without words any type of party might be the one playing, which isn't enough to go on.
        if (!HasArena(party) && (added >= settings.LaserGamesPerParty || PartyRoomRules.ParseWords(settings.LaserPartyWords).Count == 0))
        {
            return false;
        }

        return Match(party, settings, laserMarkedUtc, games, automatic: true).Contains(gameId);
    }

    /// <summary>What a location's settings do with the games of a type of party.</summary>
    public static PartyLaserUse Use(PartyLaserType type, string? words, bool automatic)
    {
        if (!type.HasArena && (type.HireKind is not null || !MayPlay(type.Name, words)))
        {
            return PartyLaserUse.None;
        }

        return automatic && type.HireKind != PrivateHireKind.PlayOnly && (type.HasArena || PartyRoomRules.ParseWords(words).Count > 0)
            ? PartyLaserUse.Automatic
            : PartyLaserUse.Suggested;
    }

    private static List<Guid> Match(PartyBooking party, PartyLocationSettings? settings, DateTime? laserMarkedUtc, IEnumerable<LaserGameTime> games, bool automatic)
    {
        List<LaserGameTime> inOrder = [.. games.OrderBy(x => x.StartUtc)];
        TimeSpan delay = Delay(party);

        if (HasArena(party))
        {
            return [.. inOrder.Where(x => x.StartUtc >= party.StartUtc && x.StartUtc < party.EndUtc + delay).Select(x => x.Id)];
        }

        if (party.IsPrivateHire || !MayPlay(party.PartyType, settings?.LaserPartyWords))
        {
            return [];
        }

        DateTime laser = party.LaserTagTimeUtc ?? party.StartUtc.AddMinutes(settings?.LaserTagOffsetMinutes ?? 0);
        DateTime earliestUtc = laser + delay - (automatic ? AutomaticLeadIn : InsightsRules.PartyLaserLeadIn);
        DateTime fromUtc = laserMarkedUtc is DateTime marked ? FromMark(marked, earliestUtc, inOrder, automatic) : earliestUtc;
        DateTime firstByUtc = (laserMarkedUtc ?? laser + delay) + InsightsRules.PartyFirstGameWithin;
        int limit = settings?.LaserGamesPerParty ?? InsightsRules.PartyGamesPerParty;
        List<Guid> matched = [];
        DateTime nextByUtc = firstByUtc;

        foreach (LaserGameTime game in inOrder.Where(x => x.StartUtc >= fromUtc))
        {
            if (matched.Count == limit || game.StartUtc >= nextByUtc)
            {
                break;
            }

            matched.Add(game.Id);
            nextByUtc = game.StartUtc + InsightsRules.PartyNextGameWithin;
        }

        return matched;
    }

    // Where to look from once staff have marked laser tag as started. A mark near the expected time never reaches
    // further back than that time does. One well before it, or too long after it to add games unchecked, only
    // vouches for the game under way when it was made.
    private static DateTime FromMark(DateTime marked, DateTime earliestUtc, List<LaserGameTime> inOrder, bool automatic)
    {
        DateTime backTo = marked - MarkedLate;

        if (marked >= earliestUtc && !(automatic && backTo > earliestUtc))
        {
            return backTo > earliestUtc ? backTo : earliestUtc;
        }

        return inOrder.LastOrDefault(x => x.StartUtc >= backTo && x.StartUtc <= marked)?.StartUtc ?? marked;
    }
}
