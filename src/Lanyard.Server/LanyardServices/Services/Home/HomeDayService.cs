using Lanyard.Application.Services.Checklists;
using Lanyard.Application.Services.Features;
using Lanyard.Application.Services.Locations;
using Lanyard.Application.Services.Scheduling;
using Lanyard.Application.Services.Tenancy;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Checklists;
using Lanyard.Infrastructure.DTO.Home;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace Lanyard.Application.Services.Home;

public class HomeDayService(
    IDbContextFactory<ApplicationDbContext> factory,
    ICompanyFeatureService featureService,
    IChecklistRunService checklistRunService,
    ITenantContext tenant,
    IMemoryCache cache,
    TimeProvider timeProvider,
    ILogger<HomeDayService> logger) : IHomeDayService
{
    // Long enough to cover the page's own two loads (prerender, then live) and a few managers
    // opening it together; the page asks for a fresh copy when something changes.
    private static readonly TimeSpan _cacheFor = TimeSpan.FromSeconds(45);

    private static readonly TimeSpan _smallHours = TimeSpan.FromHours(5);

    private const int DefaultLateAfterMinutes = 15;
    private const int DefaultClockInWindowMinutes = 60;
    private const int LookAheadDays = 14;

    private readonly IDbContextFactory<ApplicationDbContext> _factory = factory;
    private readonly ICompanyFeatureService _featureService = featureService;
    private readonly IChecklistRunService _checklistRunService = checklistRunService;
    private readonly ITenantContext _tenant = tenant;
    private readonly IMemoryCache _cache = cache;
    private readonly TimeProvider _timeProvider = timeProvider;
    private readonly ILogger<HomeDayService> _logger = logger;

    private DateTime Now => _timeProvider.GetUtcNow().UtcDateTime;

    private sealed record EffectiveShift(Guid Id, string? UserId, string? FirstName, string? LastName, string? UserName, DateTime StartUtc, DateTime EndUtc, Guid? PositionId);

    public async Task<Result<HomeDay>> GetDayAsync(LocationScope scope, string userId, int locationId, bool fresh = false)
    {
        try
        {
            if (!SchedulingAccess.CanManageLocation(scope, locationId))
            {
                return Result<HomeDay>.Fail("You can only see the day at your own location.");
            }

            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            // Always asked, even when the day itself is cached. Locations have no company filter of
            // their own, so this is what keeps an Admin of one company out of another's.
            int? companyId = _tenant.CompanyId;

            var location = await ctx.Locations
                .AsNoTracking()
                .TagWith("Location name and company, for the Home day board")
                .TagWithCallSite()
                .Where(x => x.Id == locationId && x.IsActive && x.CompanyId == companyId)
                .Select(x => new { x.Name, x.CompanyId })
                .FirstOrDefaultAsync();

            if (location is null)
            {
                return Result<HomeDay>.Fail("Location not found.");
            }

            string key = $"home-day:{locationId}";

            if (!fresh && _cache.TryGetValue(key, out HomeDay? cached) && cached is not null)
            {
                return Result<HomeDay>.Ok(cached);
            }

            HomeDay day = await LoadDayAsync(ctx, scope, userId, locationId, location.CompanyId, location.Name);
            _cache.Set(key, day, _cacheFor);

            return Result<HomeDay>.Ok(day);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load the Home day board for location {LocationId}", locationId);
            return Result<HomeDay>.Fail($"Failed to load today: {ex.Message}");
        }
    }

    public async Task<Result<List<HomeLocation>>> GetLocationsAsync(LocationScope scope)
    {
        try
        {
            if (!scope.IsAdmin)
            {
                return Result<List<HomeLocation>>.Fail("Only admins can switch location.");
            }

            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            // Not the scope's, which is empty for an Admin whose own location is missing.
            int? companyId = _tenant.CompanyId;

            var locations = await ctx.Locations
                .AsNoTracking()
                .TagWith("The company's active locations, for the Home location picker")
                .TagWithCallSite()
                .Where(x => x.IsActive && x.CompanyId == companyId)
                .OrderBy(x => x.Name)
                .Select(x => new { x.Id, x.Name })
                .ToListAsync();

            if (locations.Count < 2)
            {
                return Result<List<HomeLocation>>.Ok([.. locations.Select(x => new HomeLocation(x.Id, x.Name, new HomeOpening(false, null, null, null), 0, 0))]);
            }

            DateTime now = Now;
            DateOnly today = RotaTime.Today(now);
            List<int> ids = [.. locations.Select(x => x.Id)];

            List<LocationOpeningHours> hours = await HoursAsync(ctx, ids);
            List<RotaHoliday> closures = await ClosuresAsync(ctx, ids, today.AddDays(-1));

            Dictionary<int, int> working = await ctx.Shifts
                .AsNoTracking()
                .TagWith("How many people are on a published shift now at each location, for Home")
                .TagWithCallSite()
                .Where(x => ids.Contains(x.LocationId) && x.UserId != null && x.PublishedDateUtc != null && (x.IsActive || x.RemovalPending)
                    && (x.PublishedEndUtc != null ? x.PublishedStartUtc ?? x.StartUtc : x.StartUtc) <= now
                    && (x.PublishedEndUtc ?? x.EndUtc) > now)
                .GroupBy(x => x.LocationId)
                .Select(x => new { LocationId = x.Key, Count = x.Count() })
                .ToDictionaryAsync(x => x.LocationId, x => x.Count);

            Dictionary<int, int> alerts = await ctx.OperationsAlerts
                .AsNoTracking()
                .TagWith("Open alerts at each location, for Home")
                .TagWithCallSite()
                .Where(x => x.LocationId != null && ids.Contains(x.LocationId.Value) && x.Status == OperationsAlertStatus.Open)
                .GroupBy(x => x.LocationId!.Value)
                .Select(x => new { LocationId = x.Key, Count = x.Count() })
                .ToDictionaryAsync(x => x.LocationId, x => x.Count);

            return Result<List<HomeLocation>>.Ok([.. locations.Select(x => new HomeLocation(
                x.Id,
                x.Name,
                Opening([.. hours.Where(h => h.LocationId == x.Id)], [.. closures.Where(h => h.LocationId == x.Id)]),
                working.GetValueOrDefault(x.Id),
                alerts.GetValueOrDefault(x.Id)))]);

            HomeOpening Opening(List<LocationOpeningHours> own, List<RotaHoliday> closed) =>
                HomeDayRules.OpeningOn(HomeDayRules.CurrentDay(now, own, closed), own, closed, LookAheadDays);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load the locations for Home");
            return Result<List<HomeLocation>>.Fail($"Failed to load the locations: {ex.Message}");
        }
    }

    public async Task<Result<List<HomeColleague>>> GetColleaguesAsync(string userId, Guid shiftId)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            var mine = await ctx.Shifts
                .AsNoTracking()
                .TagWith("The person's own published shift, to find who they're working with")
                .TagWithCallSite()
                .Where(x => x.Id == shiftId && x.UserId == userId && x.PublishedDateUtc != null && (x.IsActive || x.RemovalPending))
                .Select(x => new
                {
                    x.LocationId,
                    StartUtc = x.PublishedEndUtc != null ? x.PublishedStartUtc ?? x.StartUtc : x.StartUtc,
                    EndUtc = x.PublishedEndUtc ?? x.EndUtc
                })
                .FirstOrDefaultAsync();

            if (mine is null)
            {
                return Result<List<HomeColleague>>.Fail("That shift isn't yours.");
            }

            List<EffectiveShift> others = await PublishedShiftsAsync(ctx, mine.LocationId, mine.StartUtc, mine.EndUtc);

            return Result<List<HomeColleague>>.Ok([.. others
                .Where(x => x.UserId is not null && x.UserId != userId)
                .OrderBy(x => x.StartUtc)
                .ThenBy(x => x.FirstName)
                .Select(x => new HomeColleague(x.FirstName ?? string.Empty, x.LastName ?? string.Empty, FullName(x), x.StartUtc, x.EndUtc))]);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load who user {UserId} is working with", userId);
            return Result<List<HomeColleague>>.Fail($"Failed to load who you're working with: {ex.Message}");
        }
    }

    private async Task<HomeDay> LoadDayAsync(ApplicationDbContext ctx, LocationScope scope, string userId, int locationId, int companyId, string name)
    {
        bool rota = await _featureService.IsEnabledForLocationAsync(locationId, CompanyFeature.StaffScheduling);
        bool parties = await _featureService.IsEnabledForLocationAsync(locationId, CompanyFeature.Parties);
        bool checklists = await _featureService.IsEnabledForLocationAsync(locationId, CompanyFeature.Checklists);

        List<LocationOpeningHours> hours = await HoursAsync(ctx, [locationId]);
        List<RotaHoliday> closures = await ClosuresAsync(ctx, [locationId], RotaTime.Today(Now).AddDays(-1));
        DateOnly today = await CurrentDayAsync(ctx, locationId, hours, closures);

        List<Guid> kiosks = await ctx.Clients
            .AsNoTracking()
            .TagWith("Kiosks at the location, to match laser games against on Home")
            .TagWithCallSite()
            .Where(x => x.LocationId == locationId)
            .Select(x => x.Id)
            .ToListAsync();

        HomeOpening opening = HomeDayRules.OpeningOn(today, hours, closures, LookAheadDays);
        HomeBoard board = await LoadBoardAsync(ctx, locationId, today, opening.OpensUtc, opening.ClosesUtc, rota, parties);

        if (rota && board.Shifts.Count > 0)
        {
            board = await WithClockInsAsync(ctx, board, locationId, companyId);
        }

        if (kiosks.Count > 0)
        {
            board = board with
            {
                Games = await GamesAsync(ctx, kiosks,
                Later(RotaTime.StartOfDayUtc(today), HomeDayRules.HoursOn(today.AddDays(-1), hours, closures)?.ClosesUtc),
                Later(RotaTime.StartOfDayUtc(today.AddDays(1)), opening.ClosesUtc))
            };
        }

        if (checklists)
        {
            board = board with { Checklists = await ChecklistsAsync(scope, userId, locationId, today) };
        }

        HomeBoard? nextDay = null;

        if (board.IsEmpty && opening is { HoursSet: true, OpensUtc: null, NextOpensUtc: DateTime opensNext })
        {
            DateOnly next = RotaTime.LocalDate(opensNext);
            HomeBoard upcoming = await LoadBoardAsync(ctx, locationId, next, opensNext, HomeDayRules.HoursOn(next, hours, closures)?.ClosesUtc, rota, parties);
            nextDay = upcoming.IsEmpty ? null : upcoming;
        }

        return new HomeDay
        {
            LocationId = locationId,
            LocationName = name,
            Opening = opening,
            ShowsRota = rota,
            ShowsParties = parties,
            ShowsChecklists = checklists,
            Today = board,
            NextOpenDay = nextDay,
            KioskIds = kiosks,
            Setup = rota && board.Shifts.Count == 0 && nextDay is null ? await SetupAsync(ctx, locationId, opening.HoursSet, kiosks.Count > 0) : null
        };
    }

    // The day the location is on: yesterday's until it has closed and the last shift has finished.
    private async Task<DateOnly> CurrentDayAsync(ApplicationDbContext ctx, int locationId, List<LocationOpeningHours> hours, List<RotaHoliday> closures)
    {
        DateTime now = Now;
        DateOnly today = RotaTime.Today(now);
        DateTime midnight = RotaTime.StartOfDayUtc(today);

        if (HomeDayRules.CurrentDay(now, hours, closures) != today)
        {
            return today.AddDays(-1);
        }

        // Only worth asking in the small hours. By morning a night shift is part of the new day.
        bool isStillWorking = now < midnight + _smallHours
            && (await PublishedShiftsAsync(ctx, locationId, now, now.AddMinutes(1))).Any(x => x.StartUtc < midnight);

        return isStillWorking ? today.AddDays(-1) : today;
    }

    private static DateTime Later(DateTime a, DateTime? b) => b > a ? b.Value : a;

    private static async Task<HomeBoard> LoadBoardAsync(ApplicationDbContext ctx, int locationId, DateOnly day, DateTime? opensUtc, DateTime? closesUtc, bool rota, bool parties)
    {
        DateTime from = RotaTime.StartOfDayUtc(day);
        DateTime to = RotaTime.StartOfDayUtc(day.AddDays(1));

        List<HomeShift> shifts = [];
        List<HomeGap> gaps = [];

        if (rota)
        {
            // Only shifts that start on the day, or the tail of last night's would stretch the board
            // back to midnight.
            List<EffectiveShift> rows = [.. (await PublishedShiftsAsync(ctx, locationId, from, to))
                .Where(x => x.StartUtc >= from)];

            List<Guid> positionIds = [.. rows.Select(x => x.PositionId).OfType<Guid>().Distinct()];

            Dictionary<Guid, StaffPosition> positions = positionIds.Count == 0 ? [] : await ctx.StaffPositions
                .AsNoTracking()
                .TagWith("Positions on the day's shifts, for names and order on Home")
                .TagWithCallSite()
                .Where(x => positionIds.Contains(x.Id))
                .ToDictionaryAsync(x => x.Id);

            (string Name, int Order) Position(EffectiveShift shift) =>
                shift.PositionId is Guid id && positions.TryGetValue(id, out StaffPosition? position)
                    ? (position.Name, position.SortOrder)
                    : (HomeDayRules.NoPosition, int.MaxValue);

            shifts = [.. rows.Where(x => x.UserId is not null).OrderBy(x => x.StartUtc).Select(x => new HomeShift(
                x.Id, x.UserId!, x.FirstName ?? string.Empty, x.LastName ?? string.Empty, FullName(x),
                Position(x).Name, Position(x).Order, x.StartUtc, x.EndUtc, HasClockedIn: false))];

            List<EffectiveShift> open = [.. rows.Where(x => x.UserId is null)];
            ILookup<Guid, string> asked = await PickUpRequestsAsync(ctx, [.. open.Select(x => x.Id)]);

            gaps = [.. open.OrderBy(x => x.StartUtc).Select(x => new HomeGap(x.Id, Position(x).Name, Position(x).Order, x.StartUtc, x.EndUtc, [.. asked[x.Id]]))];
        }

        return new HomeBoard
        {
            Date = day,
            OpensUtc = opensUtc,
            ClosesUtc = closesUtc,
            Shifts = shifts,
            Gaps = gaps,
            Parties = parties ? await PartiesAsync(ctx, locationId, from, to) : []
        };
    }

    // What staff were told at the last publish, not a manager's unpublished edits - the same rule as
    // My shifts, the calendar feed and the clock-in terminal.
    private static async Task<List<EffectiveShift>> PublishedShiftsAsync(ApplicationDbContext ctx, int locationId, DateTime fromUtc, DateTime toUtc) =>
        (await ctx.Shifts
            .AsNoTracking()
            .TagWith("Published shifts at one location that overlap a stretch of time, for Home")
            .TagWithCallSite()
            .Where(x => x.LocationId == locationId && x.PublishedDateUtc != null && (x.IsActive || x.RemovalPending)
                && x.UserId != ApplicationDbContext.SystemDeletedUserPlaceholderId
                && (x.PublishedEndUtc != null ? x.PublishedStartUtc ?? x.StartUtc : x.StartUtc) < toUtc
                && (x.PublishedEndUtc ?? x.EndUtc) > fromUtc)
            .Select(x => new
            {
                x.Id,
                x.UserId,
                x.User!.FirstName,
                x.User.LastName,
                x.User.UserName,
                StartUtc = x.PublishedEndUtc != null ? x.PublishedStartUtc ?? x.StartUtc : x.StartUtc,
                EndUtc = x.PublishedEndUtc ?? x.EndUtc,
                PositionId = x.PublishedEndUtc != null ? x.PublishedStaffPositionId : x.StaffPositionId
            })
            .ToListAsync())
            .Select(x => new EffectiveShift(x.Id, x.UserId, x.FirstName, x.LastName, x.UserName, x.StartUtc, x.EndUtc, x.PositionId))
            .ToList();

    private static async Task<ILookup<Guid, string>> PickUpRequestsAsync(ApplicationDbContext ctx, List<Guid> shiftIds)
    {
        if (shiftIds.Count == 0)
        {
            return Array.Empty<(Guid, string)>().ToLookup(x => x.Item1, x => x.Item2);
        }

        var claims = await ctx.ShiftClaims
            .AsNoTracking()
            .TagWith("Pick-up requests waiting on the day's open shifts, for Home")
            .TagWithCallSite()
            .Where(x => shiftIds.Contains(x.ShiftId) && x.Kind == ShiftClaimKind.Pickup && x.Status == ShiftClaimStatus.Pending)
            .OrderBy(x => x.RequestedUtc)
            .Select(x => new { x.ShiftId, x.User!.FirstName, x.User.LastName, x.User.UserName })
            .ToListAsync();

        return claims.ToLookup(x => x.ShiftId, x => FullName(x.FirstName, x.LastName, x.UserName));
    }

    private static async Task<List<HomeParty>> PartiesAsync(ApplicationDbContext ctx, int locationId, DateTime fromUtc, DateTime toUtc)
    {
        var rows = await ctx.PartyBookings
            .AsNoTracking()
            .TagWith("Parties booked at the location on one day, for the Home day board")
            .TagWithCallSite()
            .Where(x => x.LocationId == locationId && x.Status == PartyBookingStatus.Booked && x.StartUtc >= fromUtc && x.StartUtc < toUtc)
            .OrderBy(x => x.StartUtc)
            .Select(x => new
            {
                x.Id,
                x.ChildName,
                x.ChildAgeTurning,
                x.ContactName,
                x.HireKind,
                x.Room,
                x.StartUtc,
                x.EndUtc,
                x.ExpectedChildren,
                x.PartyHostUserId,
                HostFirst = x.PartyHost!.FirstName,
                HostLast = x.PartyHost.LastName,
                HostUserName = x.PartyHost.UserName,
                x.AllergyNotes,
                x.LaserTagTimeUtc
            })
            .ToListAsync();

        return [.. rows.Select(x => new HomeParty(
            x.Id,
            x.HireKind is not null
                ? string.IsNullOrWhiteSpace(x.ContactName) ? "Private hire" : $"Private hire, {x.ContactName}"
                : string.IsNullOrWhiteSpace(x.ChildName) ? "Party"
                : x.ChildAgeTurning is int age ? $"{x.ChildName}, turning {age}" : x.ChildName,
            string.IsNullOrWhiteSpace(x.Room) ? null : x.Room.Trim(),
            x.StartUtc,
            x.EndUtc,
            x.ExpectedChildren,
            x.HireKind is not null,
            x.PartyHostUserId is null ? null : FullName(x.HostFirst, x.HostLast, x.HostUserName),
            string.IsNullOrWhiteSpace(x.AllergyNotes) ? null : x.AllergyNotes.Trim(),
            x.LaserTagTimeUtc))];
    }

    private static async Task<List<HomeGame>> GamesAsync(ApplicationDbContext ctx, List<Guid> kioskIds, DateTime from, DateTime to)
    {
        var games = await ctx.GameResults
            .AsNoTracking()
            .TagWith("Laser games finished today at the location, for the Home day board")
            .TagWithCallSite()
            .Where(x => kioskIds.Contains(x.ClientId) && x.PlayedAtUtc >= from && x.PlayedAtUtc < to)
            .OrderBy(x => x.PlayedAtUtc)
            .Select(x => new { x.StartedAtUtc, x.PlayedAtUtc, x.DurationSeconds })
            .ToListAsync();

        return [.. games.Select(x => new HomeGame(x.StartedAtUtc ?? x.PlayedAtUtc.AddSeconds(-x.DurationSeconds), x.PlayedAtUtc))];
    }

    private async Task<List<HomeChecklist>> ChecklistsAsync(LocationScope scope, string userId, int locationId, DateOnly today)
    {
        Result<ChecklistDayView> day = await _checklistRunService.GetDayBoardAsync(scope, userId, locationId, today);

        if (!day.IsSuccess || day.Data is null)
        {
            _logger.LogWarning("Failed to load the checklists for Home at location {LocationId}: {Error}", locationId, day.Error);
            return [];
        }

        return [.. day.Data.Runs
            .Where(x => x.DueUtc is not null)
            .OrderBy(x => x.DueUtc)
            .Select(x => new HomeChecklist(x.Name, x.DueUtc!.Value, x.Done, x.Total))];
    }

    private static async Task<HomeBoard> WithClockInsAsync(ApplicationDbContext ctx, HomeBoard board, int locationId, int companyId)
    {
        bool hasTerminal = await ctx.ClockInTerminals
            .AsNoTracking()
            .TagWith("Whether the location has a clock-in terminal in use, for Home")
            .TagWithCallSite()
            .AnyAsync(x => x.LocationId == locationId && x.IsActive && x.RevokedDateUtc == null);

        if (!hasTerminal)
        {
            return board;
        }

        var settings = await ctx.CompanySchedulingSettings
            .AsNoTracking()
            .TagWith("The company's clock-in settings, for who is late on Home")
            .TagWithCallSite()
            .Where(x => x.CompanyId == companyId)
            .Select(x => new { x.MissedClockInAlertMinutes, x.ClockInWindowMinutes })
            .FirstOrDefaultAsync();

        int lateAfter = settings?.MissedClockInAlertMinutes ?? DefaultLateAfterMinutes;

        if (lateAfter <= 0)
        {
            return board;
        }

        TimeSpan window = TimeSpan.FromMinutes(settings?.ClockInWindowMinutes ?? DefaultClockInWindowMinutes);
        DateTime from = board.Shifts.Min(x => x.StartUtc) - window;
        List<string> userIds = [.. board.Shifts.Select(x => x.UserId).Distinct()];

        var entries = await ctx.TimeEntries
            .AsNoTracking()
            .TagWith("Today's clock-ins of the people on the rota, for who is late on Home")
            .TagWithCallSite()
            .Where(x => x.IsActive && x.LocationId == locationId && userIds.Contains(x.UserId) && x.ClockInUtc >= from)
            .Select(x => new { x.UserId, x.ClockInUtc })
            .ToListAsync();

        // The rule the missed clock-in alert uses, so the board and the alert never disagree.
        bool HasClockedIn(HomeShift shift) => entries.Any(x => x.UserId == shift.UserId && x.ClockInUtc >= shift.StartUtc - window);

        return board with
        {
            LateAfterMinutes = lateAfter,
            Shifts = [.. board.Shifts.Select(x => x with { HasClockedIn = HasClockedIn(x) })]
        };
    }

    // Null once anything has ever been published here: only a location still being set up gets the list.
    private static async Task<HomeSetup?> SetupAsync(ApplicationDbContext ctx, int locationId, bool hasHours, bool hasKiosk)
    {
        bool everPublished = await ctx.Shifts
            .AsNoTracking()
            .TagWith("Whether the location has ever published a shift, for the Home set-up list")
            .TagWithCallSite()
            .AnyAsync(x => x.LocationId == locationId && x.PublishedDateUtc != null);

        if (everPublished)
        {
            return null;
        }

        int members = await ctx.UserLocationMemberships
            .AsNoTracking()
            .TagWith("How many people work at the location, for the Home set-up list")
            .TagWithCallSite()
            .Where(x => x.LocationId == locationId)
            .Take(2)
            .CountAsync();

        return new HomeSetup(hasHours, members > 1, hasKiosk);
    }

    private static Task<List<LocationOpeningHours>> HoursAsync(ApplicationDbContext ctx, List<int> locationIds) =>
        ctx.LocationOpeningHours
            .AsNoTracking()
            .TagWith("Opening hours of the locations shown on Home")
            .TagWithCallSite()
            .Where(x => locationIds.Contains(x.LocationId) && x.IsActive)
            .ToListAsync();

    private static Task<List<RotaHoliday>> ClosuresAsync(ApplicationDbContext ctx, List<int> locationIds, DateOnly from)
    {
        DateOnly last = from.AddDays(LookAheadDays + 1);

        return ctx.RotaHolidays
            .AsNoTracking()
            .TagWith("Closed days over the next two weeks at the locations shown on Home")
            .TagWithCallSite()
            .Where(x => locationIds.Contains(x.LocationId) && x.IsActive && x.Kind == RotaHolidayKind.Closed && x.StartDate <= last && x.EndDate >= from)
            .ToListAsync();
    }

    private static string FullName(EffectiveShift shift) => FullName(shift.FirstName, shift.LastName, shift.UserName);

    private static string FullName(string? first, string? last, string? userName)
    {
        string name = $"{first} {last}".Trim();
        return name.Length == 0 ? userName ?? "Unknown" : name;
    }
}
