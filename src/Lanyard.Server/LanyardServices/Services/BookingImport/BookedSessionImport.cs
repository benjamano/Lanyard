using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;

namespace Lanyard.Application.Services.BookingImport;

// Keeps a location's booked sessions the same as Just Step Online. The totals are replaced each time, so
// reading the same days again changes nothing.
internal static class BookedSessionImport
{
    // Today and tomorrow are always looked at. The rest take turns, so a run only asks for a few days.
    private const int MostPlacesDays = 12;

    // NeedsLook is false for a problem that's only worth a note on the run, such as one booking with no time.
    internal sealed record Outcome(int Seen, int Changed, string? Problem, bool NeedsLook);

    // The days to read places for this run, with the longest since last time first.
    public static async Task<IReadOnlyList<DateOnly>> PlacesDaysAsync(ApplicationDbContext ctx, int locationId, DateOnly today, CancellationToken ct)
    {
        DateOnly tomorrow = today.AddDays(1);
        DateTime after = RotaTime.StartOfDayUtc(tomorrow.AddDays(1));

        var upcoming = await ctx.BookedSessions
            .AsNoTracking()
            .TagWith("When the places of a location's upcoming sessions were last read, to choose which days to read next")
            .TagWithCallSite()
            .Where(x => x.LocationId == locationId && x.IsActive && x.StartUtc >= after)
            .Select(x => new { x.StartUtc, x.PlacesCheckedUtc })
            .ToListAsync(ct);

        return [today, tomorrow, .. upcoming
            .GroupBy(x => RotaTime.LocalDate(x.StartUtc))
            .OrderBy(g => g.Min(x => x.PlacesCheckedUtc ?? DateTime.MinValue))
            .ThenBy(g => g.Key)
            .Select(g => g.Key)
            .Take(MostPlacesDays - 2)];
    }

    // Writes the sessions between two days. One still to come that's no longer in the reports has nobody
    // booked; it goes altogether unless its places are known, as then it was on sale. When so many are missing
    // at once that the report is likely wrong, those are left as they were. So is one that has finished: its
    // bookings can't be cancelled any more, so it being missing says something about the report.
    public static async Task<Outcome> ApplyAsync(ApplicationDbContext ctx, int companyId, int locationId, ExternalSessionsDto fetched,
        DateOnly from, DateOnly to, DateTime now, CancellationToken ct)
    {
        int seen = fetched.Sessions.Sum(x => x.Bookings);
        DateTime fromUtc = RotaTime.StartOfDayUtc(from);
        DateTime toUtc = RotaTime.StartOfDayUtc(to.AddDays(1));

        List<BookedSession> saved = await ctx.BookedSessions
            .TagWith("A location's booked sessions in the days being imported, to update")
            .TagWithCallSite()
            .Where(x => x.LocationId == locationId && x.ExternalSource == BookingImportService.Source && x.StartUtc >= fromUtc && x.StartUtc < toUtc)
            .ToListAsync(ct);

        Dictionary<(string, DateTime, DateTime), ExternalSessionDto> found = fetched.Sessions.Select(x => KeepName(x, saved, fetched.Sessions)).ToDictionary(Key);
        List<BookedSession> gone = [.. saved.Where(x => x.IsActive && !found.ContainsKey(Key(x)))];

        // An empty report is more likely a bad one than every booking being cancelled.
        if (seen == 0 && saved.Any(x => x.IsActive && x.Bookings > 0))
        {
            return new Outcome(0, 0, UnreadProblem(fetched.Unread), fetched.Unread > 0);
        }

        int upcoming = saved.Count(x => x.IsActive && x.Bookings > 0 && x.StartUtc >= now);

        // An event given a new name or time leaves the report and comes back as a new session on the same day.
        HashSet<(string, DateTime, DateTime)> known = [.. saved.Where(x => x.IsActive).Select(Key)];
        List<(string Name, DateTime StartUtc, DateTime EndUtc)> arrived = [.. found.Where(x => x.Value.Bookings > 0 && !known.Contains(x.Key)).Select(x => x.Key)];
        ILookup<DateOnly, DateTime> arrivedByDay = arrived.ToLookup(x => RotaTime.LocalDate(x.StartUtc), x => x.StartUtc);
        HashSet<(DateTime, DateTime)> replaced = [.. arrived.Select(x => (x.StartUtc, x.EndUtc))];

        Dictionary<DateOnly, int> missingByDay = gone.Where(x => x.Bookings > 0 && x.StartUtc >= now)
            .GroupBy(x => RotaTime.LocalDate(x.StartUtc))
            .ToDictionary(g => g.Key, g => Math.Max(0, g.Count() - arrivedByDay[g.Key].Count()));
        int missing = missingByDay.Values.Sum();
        bool tooManyMissing = BookingImportService.IsTooManyMissing(missing, upcoming);

        HashSet<DateOnly> placesRead = [.. fetched.PlacesDays];
        int changed = 0;

        foreach (BookedSession session in gone)
        {
            bool held = session.EndUtc <= now || (tooManyMissing && missingByDay.GetValueOrDefault(RotaTime.LocalDate(session.StartUtc)) > 0);

            if (held && !replaced.Contains((session.StartUtc, session.EndUtc)))
            {
                continue;
            }

            (session.Bookings, session.Children, session.Adults, session.Takings) = (0, 0, 0, 0);
            session.IsActive = session.Places is not null
                && !replaced.Contains((session.StartUtc, session.EndUtc))
                && !(session.StartUtc > now && placesRead.Contains(RotaTime.LocalDate(session.StartUtc)));
        }

        Dictionary<(string, DateTime, DateTime), BookedSession> byKey = saved.ToDictionary(Key);

        foreach ((var key, ExternalSessionDto dto) in found)
        {
            if (!byKey.TryGetValue(key, out BookedSession? session))
            {
                session = new BookedSession
                {
                    Id = Guid.NewGuid(),
                    CompanyId = companyId,
                    LocationId = locationId,
                    ExternalSource = BookingImportService.Source,
                    Name = dto.Name,
                    StartUtc = key.Item2,
                    EndUtc = key.Item3
                };
                ctx.BookedSessions.Add(session);
                saved.Add(session);
            }

            // The adults and takings known from before still hold while the bookings are the same.
            bool same = (session.Bookings, session.Children) == (dto.Bookings, dto.Children);
            (session.Bookings, session.Children, session.Adults) = (dto.Bookings, dto.Children, dto.Adults ?? (same ? session.Adults : null));
            session.Takings = dto.Takings ?? (same ? session.Takings : null);
            session.Places = dto.Places ?? session.Places;
            session.IsActive = true;
        }

        foreach (BookedSession session in saved)
        {
            if (ctx.Entry(session).State is EntityState.Added or EntityState.Modified)
            {
                session.LastImportedUtc = now;
                changed++;
            }

            // Not a change anyone would see, so it isn't counted as one.
            if (placesRead.Contains(RotaTime.LocalDate(session.StartUtc)))
            {
                session.PlacesCheckedUtc = now;
            }
        }

        await ctx.SaveChangesAsync(ct);

        string? tooMany = tooManyMissing
            ? $"{missing} of {upcoming} upcoming sessions are missing from Just Step Online's report, so they were left as they were. "
                + "If they really are off, switch Booked sessions off, then on again."
            : null;
        string? problem = string.Join(" ", new[] { tooMany, UnreadProblem(fetched.Unread) }.OfType<string>()) is { Length: > 0 } text ? text : null;

        return new Outcome(seen, changed, problem, tooManyMissing || BookingImportService.IsTooManyMissing(fetched.Unread, seen + fetched.Unread));
    }

    private static string? UnreadProblem(int unread) => unread switch
    {
        0 => null,
        1 => "1 session booking has no time that could be read, so it isn't counted.",
        _ => $"{unread} session bookings have no time that could be read, so they aren't counted."
    };

    // The ones still to come stop showing, as nothing keeps them right any more. The past stays.
    public static async Task HideUpcomingAsync(ApplicationDbContext ctx, int locationId, DateTime now, CancellationToken ct) =>
        (await ctx.BookedSessions
            .TagWith("Upcoming booked sessions at a location, to hide because they or the import are switched off")
            .TagWithCallSite()
            .Where(x => x.LocationId == locationId && x.IsActive && x.EndUtc >= now)
            .ToListAsync(ct))
        .ForEach(x => x.IsActive = false);

    // An event taken off the venue's list keeps the name it was saved under, unless that one is in the report too.
    private static ExternalSessionDto KeepName(ExternalSessionDto session, List<BookedSession> saved, IReadOnlyList<ExternalSessionDto> fetched)
    {
        if (session.Name != JustStepSessionParser.UnlistedEvent)
        {
            return session;
        }

        (_, DateTime start, DateTime end) = Key(session);
        List<BookedSession> then = [.. saved.Where(x => x.IsActive && x.StartUtc == start && x.EndUtc == end)];

        return then.Count == 1 && !fetched.Any(x => Key(x) == Key(then[0])) ? session with { Name = then[0].Name } : session;
    }

    private static (string, DateTime, DateTime) Key(BookedSession x) => (x.Name, x.StartUtc, x.EndUtc);

    private static (string, DateTime, DateTime) Key(ExternalSessionDto x) =>
        (x.Name, RotaTime.ToUtc(x.Date, x.Start), RotaTime.ToUtc(x.End > x.Start ? x.Date : x.Date.AddDays(1), x.End));
}
