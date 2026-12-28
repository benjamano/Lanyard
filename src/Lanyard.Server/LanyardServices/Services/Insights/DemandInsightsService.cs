using Lanyard.Application.Services.Features;
using Lanyard.Application.Services.Locations;
using Lanyard.Application.Services.Scheduling;
using Lanyard.Application.Services.Tenancy;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Insights;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Lanyard.Application.Services.Insights;

// Demand (games played on the location's kiosks, booked parties and booked sessions) against staffing (clocked and
// rota hours) for one location, bucketed by UK venue hour. The sums live in InsightsRules; this class only decides who
// may ask and loads the facts.
//
// Same access shape as ComplianceService: the widget that calls this can sit on a kiosk dashboard,
// and a signed-out kiosk is the "system" tenant that sees every company, so system callers are
// refused before any query runs. Aggregates hide a cross-company leak well (there are no names to
// look wrong), so every query is pinned to the caller's company or to a location already checked
// to belong to it, rather than leaning on the global tenant filter.
public class DemandInsightsService(
    IDbContextFactory<ApplicationDbContext> factory,
    ITenantContext tenant,
    TimeProvider timeProvider,
    ILogger<DemandInsightsService> logger) : IDemandInsightsService
{
    private readonly IDbContextFactory<ApplicationDbContext> _factory = factory;
    private readonly ITenantContext _tenant = tenant;
    private readonly TimeProvider _timeProvider = timeProvider;
    private readonly ILogger<DemandInsightsService> _logger = logger;

    // Shifts are never longer than a day, so a shift that reaches into the range started at most
    // this long before it - keeps the (LocationId, StartUtc) index usable.
    private static readonly TimeSpan LongestShift = TimeSpan.FromHours(24);

    public async Task<Result<InsightsSummary>> GetSummaryAsync(LocationScope scope, InsightsQuery query, CancellationToken cancellationToken = default)
    {
        Result<Loaded> loaded = await LoadAsync(scope, query, compare: false, cancellationToken);

        return loaded.IsSuccess && loaded.Data is not null
            ? Result<InsightsSummary>.Ok(loaded.Data.Summary)
            : Result<InsightsSummary>.Fail(loaded.Error ?? "Failed to load insights.");
    }

    public async Task<Result<InsightsReport>> GetReportAsync(LocationScope scope, InsightsQuery query, CancellationToken cancellationToken = default)
    {
        Result<Loaded> loaded = await LoadAsync(scope, query, compare: true, cancellationToken);

        return loaded.IsSuccess && loaded.Data is { Previous: not null, Comparison: not null } data
            ? Result<InsightsReport>.Ok(new InsightsReport(data.Summary, data.Previous, data.Comparison, data.Bookings))
            : Result<InsightsReport>.Fail(loaded.Error ?? "Failed to load insights.");
    }

    private sealed record Loaded(InsightsSummary Summary, InsightsFigures? Previous = null, InsightsComparison? Comparison = null, InsightsBookings? Bookings = null);

    // With compare, the same queries reach back over the period before as well, and both periods are
    // worked out from what they return.
    private async Task<Result<Loaded>> LoadAsync(LocationScope scope, InsightsQuery query, bool compare, CancellationToken cancellationToken)
    {
        try
        {
            if (_tenant.IsSystem)
            {
                _logger.LogWarning("Refused demand insights for a signed-out (system) caller");
                return Result<Loaded>.Fail("Insights are only shown to a signed-in Admin or Manager.");
            }

            if (!scope.IsAdmin && !scope.IsManager)
            {
                return Result<Loaded>.Fail("Only Admins and Managers can see insights.");
            }

            if (_tenant.CompanyId is not int companyId)
            {
                return Result<Loaded>.Fail("Your company couldn't be worked out. Please sign in again.");
            }

            DateTime now = _timeProvider.GetUtcNow().UtcDateTime;
            DateOnly today = RotaTime.Today(now);

            if (query.From > query.To)
            {
                return Result<Loaded>.Fail("The start date must be on or before the end date.");
            }

            if (query.Days > InsightsQuery.MaxRangeDays)
            {
                return Result<Loaded>.Fail($"Pick a range of at most {InsightsQuery.MaxRangeDays} days.");
            }

            if (query.To > today)
            {
                return Result<Loaded>.Fail("The range can't end in the future.");
            }

            // A Manager is pinned to the location they signed in to, whatever was asked for.
            int? requestedLocationId = scope.IsAdmin ? query.LocationId ?? scope.LocationId : scope.LocationId;

            if (!scope.IsAdmin && requestedLocationId is null)
            {
                return Result<Loaded>.Fail("No location is set for this session. Please sign in again.");
            }

            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync(cancellationToken);

            // Admins keep every feature, as on the page itself; a Manager whose location has
            // Insights switched off is refused here too, so a saved dashboard widget can't reach it.
            // Switches are per location: one location's figures follow that location's switches,
            // and the whole company's follow whether any location has the feature.
            HashSet<CompanyFeature> disabled = requestedLocationId is int switchLocationId
                ? await CompanyFeatureQueries.GetDisabledForLocationAsync(ctx, switchLocationId, cancellationToken)
                : await CompanyFeatureQueries.GetDisabledAsync(ctx, companyId);

            if (!scope.IsAdmin && disabled.Contains(CompanyFeature.Insights))
            {
                return Result<Loaded>.Fail("Insights is switched off for your location.");
            }

            // Party figures follow the switch for everyone, Admins included, the same way the rota
            // auto-build only adds party staff for a location using Parties.
            bool partiesEnabled = !disabled.Contains(CompanyFeature.Parties);

            List<Location> companyLocations = await ctx.Locations
                .AsNoTracking()
                .TagWith("Active locations of the company with their company, to pick the insights location")
                .TagWithCallSite()
                .Include(x => x.Company)
                .Where(x => x.CompanyId == companyId && x.IsActive)
                .OrderBy(x => x.Name)
                .ToListAsync(cancellationToken);

            // An Admin with no location of their own and none asked for gets the first one.
            Location? location = requestedLocationId is int id
                ? companyLocations.FirstOrDefault(x => x.Id == id)
                : companyLocations.FirstOrDefault();

            if (location is null)
            {
                _logger.LogWarning("Demand insights asked for location {LocationId}, which isn't an active location of company {CompanyId}",
                    requestedLocationId, companyId);
                return Result<Loaded>.Fail(requestedLocationId is null ? "There are no locations to show." : "That location isn't available.");
            }

            DateOnly loadFrom = compare ? InsightsHeadlines.PreviousFrom(query.From, query.To) : query.From;
            DateTime rangeStartUtc = RotaTime.StartOfDayUtc(loadFrom);
            DateTime rangeEndUtc = RotaTime.StartOfDayUtc(query.To.AddDays(1));

            // Games reach a location only through the kiosk they were played on.
            List<(Guid Id, int? LocationId)> clients = [.. (await ctx.Clients
                .AsNoTracking()
                .TagWith("Kiosk ids and locations for the company, to tie games to a location")
                .TagWithCallSite()
                .Where(x => x.CompanyId == companyId)
                .Select(x => new { x.Id, x.LocationId })
                .ToListAsync(cancellationToken))
                .Select(x => (x.Id, x.LocationId))];

            List<Guid> clientIds = [.. clients.Where(x => x.LocationId == location.Id).Select(x => x.Id)];
            int unassignedKioskCount = clients.Count(x => x.LocationId is null);

            // A game is recorded when it ends, so one that started on the last evening of the
            // range can be recorded just after it; InsightsRules buckets by the estimated start.
            DateTime gamesUntilUtc = rangeEndUtc + InsightsRules.MaxGameLength;

            List<GameFact> games = clientIds.Count == 0 ? [] : [.. (await ctx.GameResults
                .AsNoTracking()
                .TagWith("Laser games played on the location's kiosks in the range, for demand insights")
                .TagWithCallSite()
                .Where(x => x.CompanyId == companyId
                    && clientIds.Contains(x.ClientId)
                    && x.PlayedAtUtc >= rangeStartUtc
                    && x.PlayedAtUtc < gamesUntilUtc)
                .Select(x => new { x.PlayedAtUtc, x.DurationSeconds, Players = x.PlayerScores.Count })
                .ToListAsync(cancellationToken))
                .Select(x => new GameFact(x.PlayedAtUtc, x.DurationSeconds, x.Players))];

            DateTime entriesFromUtc = rangeStartUtc - TimeEntryService.StaleOpenEntry;

            List<WorkSpan> clocked = [.. (await ctx.TimeEntries
                .AsNoTracking()
                .TagWith("Clock-in spans at the location overlapping the range, for demand insights")
                .TagWithCallSite()
                .Where(x => x.LocationId == location.Id
                    && x.IsActive
                    && x.ClockInUtc >= entriesFromUtc
                    && x.ClockInUtc < rangeEndUtc
                    && (x.ClockOutUtc == null || x.ClockOutUtc > rangeStartUtc))
                .Select(x => new { x.ClockInUtc, x.ClockOutUtc })
                .ToListAsync(cancellationToken))
                .Select(x => new WorkSpan(x.ClockInUtc,
                    InsightsRules.EffectiveClockOutUtc(x.ClockInUtc, x.ClockOutUtc, now, TimeEntryService.StaleOpenEntry)))];

            DateTime shiftsFromUtc = rangeStartUtc - LongestShift;

            // Published shifts only, at their current times; open (unassigned) shifts still count
            // because they're cover the manager planned for.
            List<WorkSpan> rota = [.. (await ctx.Shifts
                .AsNoTracking()
                .TagWith("Published shifts at the location overlapping the range, for demand insights")
                .TagWithCallSite()
                .Where(x => x.LocationId == location.Id
                    && x.IsActive
                    && x.PublishedDateUtc != null
                    && x.StartUtc >= shiftsFromUtc
                    && x.StartUtc < rangeEndUtc
                    && x.EndUtc > rangeStartUtc)
                .Select(x => new { x.StartUtc, x.EndUtc, x.BreakMinutes })
                .ToListAsync(cancellationToken))
                .Select(x => InsightsRules.RotaSpan(x.StartUtc, x.EndUtc, x.BreakMinutes))];

            List<LocationOpeningHours> openingHours = await ctx.LocationOpeningHours
                .AsNoTracking()
                .TagWith("Active opening hours at the location, for demand insights")
                .TagWithCallSite()
                .Where(x => x.LocationId == location.Id && x.IsActive)
                .ToListAsync(cancellationToken);

            // From the day before, because a late night can run on into the range.
            DateOnly closedFrom = loadFrom.AddDays(-1);

            var closures = await ctx.RotaHolidays
                .AsNoTracking()
                .TagWith("Days the location was marked closed in the range, for demand insights")
                .TagWithCallSite()
                .Where(x => x.LocationId == location.Id
                    && x.IsActive
                    && x.Kind == RotaHolidayKind.Closed
                    && x.StartDate <= query.To
                    && x.EndDate >= closedFrom)
                .Select(x => new { x.StartDate, x.EndDate })
                .ToListAsync(cancellationToken);

            HashSet<DateOnly> closedDays = [.. Enumerable.Range(0, query.To.DayNumber - closedFrom.DayNumber + 1)
                .Select(closedFrom.AddDays)
                .Where(day => closures.Any(x => day >= x.StartDate && day <= x.EndDate))];

            List<MusicDaypart> dayparts = await ctx.MusicDayparts
                .AsNoTracking()
                .TagWith("Active music dayparts at the location, for demand insights")
                .TagWithCallSite()
                .Where(x => x.MusicSchedule!.LocationId == location.Id && x.IsActive)
                .ToListAsync(cancellationToken);

            List<PartyFact> parties = [];
            List<SessionFact> sessions = [];
            DateOnly? sessionsSince = null;
            int? laserTagOffsetMinutes = null;

            if (partiesEnabled)
            {
                // Booked only: cancelling is a party's soft delete. Provisional imports still count;
                // Just Step cancels a hold that's dropped. Only times, hire kind and the number of
                // children are read - never the child, contact, allergy or price columns.
                parties = await ctx.PartyBookings
                    .AsNoTracking()
                    .TagWith("Booked parties at the location overlapping the range, for demand insights")
                    .TagWithCallSite()
                    .Where(x => x.CompanyId == companyId
                        && x.LocationId == location.Id
                        && x.Status == PartyBookingStatus.Booked
                        && x.StartUtc >= shiftsFromUtc
                        && x.StartUtc < rangeEndUtc
                        && x.EndUtc > rangeStartUtc)
                    .Select(x => new PartyFact(x.StartUtc, x.EndUtc, x.LaserTagTimeUtc, x.HireKind, x.ExpectedChildren))
                    .ToListAsync(cancellationToken);

                // The location's default laser tag time is only needed for kids' parties without one.
                if (parties.Any(x => x.LaserTagTimeUtc is null && x.HireKind is null))
                {
                    laserTagOffsetMinutes = await ctx.PartyLocationSettings
                        .AsNoTracking()
                        .TagWith("The location's default laser tag time offset, for parties without a laser tag time")
                        .TagWithCallSite()
                        .Where(x => x.LocationId == location.Id)
                        .Select(x => x.LaserTagOffsetMinutes)
                        .FirstOrDefaultAsync(cancellationToken);
                }

                // Sessions come from the same booking import, and like What's on they follow the Parties switch.
                sessions = await ctx.BookedSessions
                    .AsNoTracking()
                    .TagWith("Sessions people booked tickets for at the location overlapping the range, for demand insights")
                    .TagWithCallSite()
                    .Where(x => x.CompanyId == companyId
                        && x.LocationId == location.Id
                        && x.IsActive
                        && x.StartUtc >= shiftsFromUtc
                        && x.StartUtc < rangeEndUtc
                        && x.EndUtc > rangeStartUtc)
                    .Select(x => new SessionFact(x.StartUtc, x.EndUtc, x.Children + (x.Adults ?? 0)))
                    .ToListAsync(cancellationToken);

                DateTime? firstSessionUtc = await ctx.BookedSessions
                    .AsNoTracking()
                    .TagWith("The location's first booked session, to know if insights has sessions to show and compare")
                    .TagWithCallSite()
                    .Where(x => x.CompanyId == companyId && x.LocationId == location.Id && x.IsActive)
                    .MinAsync(x => (DateTime?)x.StartUtc, cancellationToken);

                sessionsSince = firstSessionUtc is DateTime firstSession ? RotaTime.LocalDate(firstSession) : null;
            }

            InsightsFigures Figures(DateOnly from, DateOnly to) => InsightsRules.Calculate(from, to, games, clocked, rota,
                openingHours, dayparts, parties, laserTagOffsetMinutes, closedDays, sessions, sessionsSince);

            InsightsSummary summary = new(
                location.Id,
                location.GetDisplayName(),
                query.From,
                query.To,
                clientIds.Count,
                unassignedKioskCount,
                openingHours.Count > 0,
                dayparts.Count > 0,
                Figures(query.From, query.To),
                partiesEnabled,
                sessionsSince);

            if (!compare)
            {
                return Result<Loaded>.Ok(new Loaded(summary));
            }

            DateTime? firstGameUtc = clientIds.Count == 0 ? null : await ctx.GameResults
                .AsNoTracking()
                .TagWith("When the location's kiosks first recorded a game, to know if insights can compare with the period before")
                .TagWithCallSite()
                .Where(x => x.CompanyId == companyId && clientIds.Contains(x.ClientId))
                .MinAsync(x => (DateTime?)x.PlayedAtUtc, cancellationToken);

            DateTime? firstPartyUtc = !partiesEnabled ? null : await ctx.PartyBookings
                .AsNoTracking()
                .TagWith("The location's first booked party, to know if insights can compare with the period before")
                .TagWithCallSite()
                .Where(x => x.CompanyId == companyId && x.LocationId == location.Id && x.Status == PartyBookingStatus.Booked)
                .MinAsync(x => (DateTime?)x.StartUtc, cancellationToken);

            InsightsFigures previous = Figures(loadFrom, loadFrom.AddDays(query.Days - 1));
            InsightsComparison comparison = InsightsHeadlines.Compare(query.From, query.To, summary.Figures, previous, closedDays,
                firstGameUtc is DateTime game ? RotaTime.LocalDate(game) : null,
                firstPartyUtc is DateTime party ? RotaTime.LocalDate(party) : null,
                today, summary.HasOpeningHours);

            InsightsBookings? bookings = partiesEnabled
                ? await LoadBookingsAsync(ctx, companyId, location.Id, query, rangeStartUtc, rangeEndUtc, now, cancellationToken) : null;

            return Result<Loaded>.Ok(new Loaded(summary, previous, comparison, bookings));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load demand insights for location {LocationId}", query.LocationId);
            return Result<Loaded>.Fail($"Failed to load insights: {ex.Message}");
        }
    }

    // Times, takings and totals only, as above: nothing about who booked is read.
    private static async Task<InsightsBookings> LoadBookingsAsync(ApplicationDbContext ctx, int companyId, int locationId, InsightsQuery query,
        DateTime fromUtc, DateTime toUtc, DateTime now, CancellationToken ct)
    {
        IQueryable<PartyBooking> parties = ctx.PartyBookings
            .AsNoTracking()
            .TagWith("Parties at the location, for when they were booked in insights")
            .TagWithCallSite()
            .Where(x => x.CompanyId == companyId && x.LocationId == locationId);

        // One entered here was booked when it was entered. An imported one can still be waiting for its date.
        List<PartyMadeFact> made = [.. (await parties
            .Where(x => x.Status == PartyBookingStatus.Booked)
            .Select(x => new { BookedAtUtc = x.ExternalSource == null ? x.CreateDate : x.ExternalBookedAtUtc, x.StartUtc })
            .Where(x => (x.BookedAtUtc >= fromUtc && x.BookedAtUtc < toUtc) || (x.BookedAtUtc == null && x.StartUtc >= fromUtc))
            .ToListAsync(ct))
            .Select(x => new PartyMadeFact(x.BookedAtUtc, x.StartUtc))];

        IQueryable<BookedSession> sessions = ctx.BookedSessions
            .AsNoTracking()
            .TagWith("Booked sessions at the location, for takings and how full they were in insights")
            .TagWithCallSite()
            .Where(x => x.CompanyId == companyId && x.LocationId == locationId && x.IsActive);

        List<SessionSalesFact> sales = await sessions
            .Where(x => x.StartUtc >= fromUtc && x.StartUtc < toUtc)
            .Select(x => new SessionSalesFact(x.StartUtc, x.Takings, x.Children + (x.Adults ?? 0), x.Places))
            .ToListAsync(ct);

        static DateOnly? Day(DateTime? utc) => utc is DateTime at ? RotaTime.LocalDate(at) : null;

        // A party typed in here can be from long before the import began.
        BookingsKnownFrom known = new(
            Day(await parties.Where(x => x.ExternalSource != null).MinAsync(x => (DateTime?)x.StartUtc, ct) ?? await parties.MinAsync(x => (DateTime?)x.StartUtc, ct)),
            Day(await sessions.Where(x => x.Takings != null).MinAsync(x => (DateTime?)x.StartUtc, ct)),
            Day(await sessions.Where(x => x.Places != null).MinAsync(x => (DateTime?)x.StartUtc, ct)));

        return InsightsBookingRules.Calculate(query.From, query.To, made, sales, known, now);
    }

    public async Task<Result<InsightsExportFile>> ExportCsvAsync(LocationScope scope, InsightsQuery query, CancellationToken cancellationToken = default)
    {
        Result<InsightsSummary> summary = await GetSummaryAsync(scope, query, cancellationToken);

        if (!summary.IsSuccess || summary.Data is null)
        {
            return Result<InsightsExportFile>.Fail(summary.Error ?? "Failed to load insights.");
        }

        try
        {
            _logger.LogInformation("Exported demand insights for location {LocationId} from {From} to {To}",
                summary.Data.LocationId, query.From, query.To);

            return Result<InsightsExportFile>.Ok(new InsightsExportFile(
                InsightsExportBuilder.FileName(summary.Data),
                "text/csv",
                InsightsExportBuilder.Build(summary.Data)));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to export demand insights for location {LocationId}", summary.Data.LocationId);
            return Result<InsightsExportFile>.Fail($"Failed to export insights: {ex.Message}");
        }
    }
}
