using Lanyard.Application.Services.Features;
using Lanyard.Application.Services.Locations;
using Lanyard.Application.Services.Scheduling;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Scheduling;
using Lanyard.Infrastructure.DTO.WhatsOn;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Lanyard.Application.Services.WhatsOn;

public class WhatsOnService(
    IDbContextFactory<ApplicationDbContext> factory,
    IEnumerable<IWhatsOnSource> sources,
    IKioskPlaceService kioskPlace,
    ILogger<WhatsOnService> logger) : IWhatsOnService
{
    private const string NoAccess = "You can only see what's on at your own location.";

    // The page asks for a day or a week; the widget for a day. Anything longer is a mistake.
    public const int MaxDays = 62;

    private readonly IDbContextFactory<ApplicationDbContext> _factory = factory;
    private readonly List<IWhatsOnSource> _sources = sources.ToList();
    private readonly IKioskPlaceService _kioskPlace = kioskPlace;
    private readonly ILogger<WhatsOnService> _logger = logger;

    public async Task<Result<WhatsOnRange>> GetRangeAsync(LocationScope scope, int locationId, DateOnly from, DateOnly to, bool includeCancelled = false)
    {
        try
        {
            if (!SchedulingAccess.CanManageLocation(scope, locationId))
            {
                return Result<WhatsOnRange>.Fail(NoAccess);
            }

            if (to < from || to.DayNumber - from.DayNumber + 1 > MaxDays)
            {
                return Result<WhatsOnRange>.Fail($"Pick a range of 1 to {MaxDays} days.");
            }

            WhatsOnRange? range = await LoadAsync(scope, locationId, from, to, includeCancelled);

            return range is null
                ? Result<WhatsOnRange>.Fail("That location doesn't exist.")
                : Result<WhatsOnRange>.Ok(range);
        }
        catch (Exception ex)
        {
            return Result<WhatsOnRange>.Fail($"Failed to load what's on: {ex.Message}");
        }
    }

    public Task<Result<WhatsOnDay>> GetDashboardDayAsync(LocationScope? viewer, int companyId, int locationId, DateOnly day)
    {
        // An Admin who signed in without a location has no company on their scope.
        bool isPublic = viewer is null || (viewer.CompanyId is int own ? own != companyId : !viewer.IsAdmin);

        return LoadDashboardDayAsync(companyId, locationId, day, x => isPublic ? PublicWhatsOn.For(x) : x);
    }

    public async Task<Result<WhatsOnDay>> GetKioskDayAsync(WhatsOnScreen screen, int companyId, int locationId, DateOnly day)
    {
        bool showNames = await MayShowNamesAsync(screen, companyId, locationId);

        return await LoadDashboardDayAsync(companyId, locationId, day, x => PublicWhatsOn.For(x, showNames));
    }

    // Read from what's saved, never from what the page says. Every doubt means no names.
    private async Task<bool> MayShowNamesAsync(WhatsOnScreen screen, int companyId, int locationId)
    {
        if (!screen.StaffMaySee)
        {
            return false;
        }

        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            WhatsOnTodayWidget? widget = await ctx.DashboardWidgets
                .OfType<WhatsOnTodayWidget>()
                .AsNoTracking()
                .TagWith("The whats-on widget on a kiosk, if its dashboard belongs to this company and it may show names")
                .TagWithCallSite()
                .FirstOrDefaultAsync(x => x.Id == screen.WidgetId && x.IsActive && x.ShowNames == true
                    && x.Dashboard!.IsActive && x.Dashboard.CompanyId == companyId);

            return widget is not null
                && await _kioskPlace.IsAtAsync(screen.ClientId, screen.ViewerToken, companyId, widget.LocationId, locationId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Couldn't check whether kiosk {ClientId} may show names on widget {WidgetId}", screen.ClientId, screen.WidgetId);

            return false;
        }
    }

    private async Task<Result<WhatsOnDay>> LoadDashboardDayAsync(int companyId, int locationId, DateOnly day, Func<WhatsOnDay, WhatsOnDay> cutDown)
    {
        try
        {
            bool inCompany;

            // Named company, not the tenant: kiosk dashboards run signed out (unfiltered).
            await using (ApplicationDbContext ctx = await _factory.CreateDbContextAsync())
            {
                inCompany = await ctx.Locations
                    .AsNoTracking()
                    .TagWith("Whether the location is active and belongs to the dashboards company")
                    .TagWithCallSite()
                    .AnyAsync(x => x.Id == locationId && x.CompanyId == companyId && x.IsActive);
            }

            if (!inCompany)
            {
                return Result<WhatsOnDay>.Fail("That location isn't available.");
            }

            // The sources check the scope, so the read goes in as the dashboard's own company.
            LocationScope dashboardScope = new(IsAdmin: true, LocationId: locationId, CompanyId: companyId, LocationDisplayName: null);
            WhatsOnRange? range = await LoadAsync(dashboardScope, locationId, day, day, includeCancelled: false);

            return range?.Day(day) is WhatsOnDay result
                ? Result<WhatsOnDay>.Ok(cutDown(result))
                : Result<WhatsOnDay>.Fail("That location isn't available.");
        }
        catch (Exception ex)
        {
            return Result<WhatsOnDay>.Fail($"Failed to load what's on: {ex.Message}");
        }
    }

    // Null when the location doesn't exist.
    private async Task<WhatsOnRange?> LoadAsync(LocationScope scope, int locationId, DateOnly from, DateOnly to, bool includeCancelled)
    {
        int? companyId;
        List<WhatsOnStaff> staff;
        List<WhatsOnSession> sessions;

        await using (ApplicationDbContext ctx = await _factory.CreateDbContextAsync())
        {
            companyId = await ctx.Locations
                .AsNoTracking()
                .TagWith("Company that owns a location, for the whats-on page")
                .TagWithCallSite()
                .Where(x => x.Id == locationId)
                .Select(x => (int?)x.CompanyId)
                .FirstOrDefaultAsync();

            if (companyId is null)
            {
                return null;
            }

            staff = await GetStaffAsync(ctx, locationId, from, to);

            // They come in with the parties, so without Parties nothing keeps them right.
            sessions = await CompanyFeatureQueries.IsEnabledForLocationAsync(ctx, locationId, CompanyFeature.Parties)
                ? await GetSessionsAsync(ctx, locationId, from, to) : [];
        }

        List<WhatsOnItem> items = [];
        List<string> warnings = [];

        // Sources run one after another: each opens its own DbContext, and a page load is a
        // handful of small queries.
        foreach (IWhatsOnSource source in _sources)
        {
            Result<List<WhatsOnItem>> result = await source.GetItemsAsync(scope, companyId.Value, locationId, from, to, includeCancelled);

            if (result.IsSuccess && result.Data is not null)
            {
                items.AddRange(result.Data);
            }
            else
            {
                _logger.LogWarning("What's on source {Source} failed for {LocationId}: {Error}", source.GetType().Name, locationId, result.Error);
                warnings.Add(result.Error ?? "Something couldn't be loaded.");
            }
        }

        return Build(locationId, from, to, items, staff, warnings, sessions);
    }

    // Buckets entries and shifts into every venue-local day of the range, earliest first.
    public static WhatsOnRange Build(int locationId, DateOnly from, DateOnly to, IEnumerable<WhatsOnItem> items, IEnumerable<WhatsOnStaff> staff, List<string> warnings,
        IEnumerable<WhatsOnSession>? sessions = null)
    {
        ILookup<DateOnly, WhatsOnItem> itemsByDay = items.ToLookup(x => x.LocalDate);
        ILookup<DateOnly, WhatsOnStaff> staffByDay = staff.ToLookup(x => RotaTime.LocalDate(x.StartUtc));

        ILookup<DateOnly, WhatsOnSession> sessionsByDay = (sessions ?? []).ToLookup(x => RotaTime.LocalDate(x.StartUtc));

        List<WhatsOnDay> days = [];

        for (DateOnly day = from; day <= to; day = day.AddDays(1))
        {
            List<WhatsOnItem> dayItems = itemsByDay[day].OrderBy(x => x.StartUtc).ThenBy(x => x.Title).ToList();
            List<WhatsOnStaff> dayStaff = staffByDay[day].OrderBy(x => x.StartUtc).ThenBy(x => x.Name).ToList();

            days.Add(new WhatsOnDay(day, dayItems, dayStaff, WhatsOnTotals.For(dayItems))
            {
                Sessions = [.. sessionsByDay[day].OrderBy(x => x.StartUtc).ThenBy(x => x.Name)]
            });
        }

        return new WhatsOnRange(locationId, from, to, days, warnings);
    }

    private static async Task<List<WhatsOnSession>> GetSessionsAsync(ApplicationDbContext ctx, int locationId, DateOnly from, DateOnly to)
    {
        DateTime fromUtc = RotaTime.StartOfDayUtc(from);
        DateTime toUtc = RotaTime.StartOfDayUtc(to.AddDays(1));

        return await ctx.BookedSessions
            .AsNoTracking()
            .TagWith("Booked sessions at a location in a date range, for whats-on")
            .TagWithCallSite()
            .Where(x => x.LocationId == locationId && x.IsActive && x.StartUtc >= fromUtc && x.StartUtc < toUtc)
            .Select(x => new WhatsOnSession(x.Id, x.Name, x.StartUtc, x.EndUtc, x.Bookings, x.Children, x.Adults, x.Places))
            .ToListAsync();
    }

    // The rota as staff were last told it (the Published* snapshot, like the calendar feed), so a
    // manager's unpublished draft doesn't show people who don't know they're working. Open
    // shifts have nobody on them, so they're left out.
    private static async Task<List<WhatsOnStaff>> GetStaffAsync(ApplicationDbContext ctx, int locationId, DateOnly from, DateOnly to)
    {
        DateTime fromUtc = RotaTime.StartOfDayUtc(from);
        DateTime toUtc = RotaTime.StartOfDayUtc(to.AddDays(1));

        List<Shift> shifts = await ctx.Shifts
            .AsNoTracking()
            .TagWith("Published shifts with staff at a location in a date range, for whats-on")
            .TagWithCallSite()
            .Include(x => x.User)
            .Where(x => x.LocationId == locationId
                && x.UserId != null
                && x.PublishedDateUtc != null
                && (x.IsActive || x.RemovalPending)
                && (x.PublishedStartUtc ?? x.StartUtc) >= fromUtc
                && (x.PublishedStartUtc ?? x.StartUtc) < toUtc)
            .ToListAsync();

        List<Guid> positionIds = shifts
            .Select(PositionId)
            .OfType<Guid>()
            .Distinct()
            .ToList();

        Dictionary<Guid, StaffPosition> positions = await ctx.StaffPositions
            .AsNoTracking()
            .TagWith("Staff positions for the shifts shown on whats-on")
            .TagWithCallSite()
            .Where(x => positionIds.Contains(x.Id))
            .ToDictionaryAsync(x => x.Id);

        return shifts.Select(shift =>
        {
            bool hasSnapshot = shift.PublishedEndUtc is not null;
            StaffPosition? position = PositionId(shift) is Guid id && positions.TryGetValue(id, out StaffPosition? found) ? found : null;

            return new WhatsOnStaff(
                shift.UserId!,
                RotaNames.For(shift.User),
                position?.Name,
                position?.ColorIndex,
                hasSnapshot ? shift.PublishedStartUtc ?? shift.StartUtc : shift.StartUtc,
                hasSnapshot ? shift.PublishedEndUtc!.Value : shift.EndUtc);
        }).ToList();
    }

    private static Guid? PositionId(Shift shift) =>
        shift.PublishedEndUtc is null ? shift.StaffPositionId : shift.PublishedStaffPositionId;
}
