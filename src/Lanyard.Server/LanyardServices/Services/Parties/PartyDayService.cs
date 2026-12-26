using Lanyard.Application.Services.Features;
using Lanyard.Application.Services.Locations;
using Lanyard.Application.Services.VideoStreaming;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Parties;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Lanyard.Application.Services.Parties;

public class PartyDayService(
    IDbContextFactory<ApplicationDbContext> factory,
    ICompanyFeatureService features,
    IPartyDayEventBus events,
    IVideoStreamTokenService tokens,
    TimeProvider timeProvider,
    ILogger<PartyDayService> logger) : IPartyDayService
{
    private const string NoAccess = "You can only see parties at your own location.";
    private const string NotFound = "Party not found.";
    private const string NotToday = "That party isn't today.";
    private const string NoLocation = "Choose a location for this screen.";
    private const string SwitchedOff = "Parties are switched off at this location.";

    private DateTime NowUtc => timeProvider.GetUtcNow().UtcDateTime;

    public async Task<Result<PartyDayBoard>> GetTodayAsync(LocationScope scope, int locationId)
    {
        try
        {
            if (await RefusalAsync(scope, locationId) is string refusal)
            {
                return Result<PartyDayBoard>.Fail(refusal);
            }

            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync();

            return Result<PartyDayBoard>.Ok(await LoadAsync(ctx, locationId));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to load today's parties at location {LocationId}", locationId);

            return Result<PartyDayBoard>.Fail($"Failed to load today's parties: {ex.Message}");
        }
    }

    public async Task<Result<PartyDayScreen>> GetScreenAsync(LocationScope? viewer, PartyDayKiosk? kiosk, int companyId, int? locationId, bool showNames, bool showAllergies)
    {
        try
        {
            if (viewer?.CompanyId == companyId)
            {
                locationId ??= viewer.LocationId;
            }

            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync();

            List<Location> locations = await ctx.Locations
                .AsNoTracking()
                .TagWith("The location a Party day screen shows, among its own company's")
                .TagWithCallSite()
                .Where(x => x.CompanyId == companyId && x.IsActive && (locationId == null || x.Id == locationId))
                .OrderBy(x => x.Id)
                .Take(2)
                .ToListAsync();

            if (locations is not [Location location])
            {
                return Result<PartyDayScreen>.Fail(NoLocation);
            }

            if (!await features.IsEnabledForLocationAsync(location.Id, CompanyFeature.Parties))
            {
                return Result<PartyDayScreen>.Fail(SwitchedOff);
            }

            PartyDayBoard board = await LoadAsync(ctx, location.Id);

            if (viewer is null)
            {
                (bool names, bool allergies) = await AllowedOnKioskAsync(ctx, kiosk, companyId, location.Id);
                showNames &= names;
                showAllergies &= allergies;
            }
            else if (!WorksAt(viewer, companyId, location.Id))
            {
                showNames = showAllergies = false;
            }

            return Result<PartyDayScreen>.Ok(new PartyDayScreen(location.Name,
                board with { Parties = [.. board.Parties.Select(x => PartyDayRules.ForScreen(x, showNames, showAllergies))] }));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to load the Party day screen for company {CompanyId}, location {LocationId}", companyId, locationId);

            return Result<PartyDayScreen>.Fail(IPartyDayService.ScreenNotLoaded);
        }
    }

    // An Admin who signed in without a location has no company on their scope.
    private static bool WorksAt(LocationScope viewer, int companyId, int locationId) =>
        viewer.IsAdmin ? viewer.CompanyId is null || viewer.CompanyId == companyId
        : viewer.CompanyId == companyId && viewer.LocationId == locationId;

    // Read from what's saved, never from what the page says. Every doubt means neither. The same rule
    // as names on What's on today: the kiosk and the widget are both set to this location, or have
    // none set and it's the company's only one.
    private async Task<(bool Names, bool Allergies)> AllowedOnKioskAsync(ApplicationDbContext ctx, PartyDayKiosk? kiosk, int companyId, int locationId)
    {
        if (kiosk is null || !tokens.ValidateViewerToken(kiosk.ClientId, kiosk.ViewerToken))
        {
            return (false, false);
        }

        PartyDayWidget? widget = await ctx.DashboardWidgets
            .OfType<PartyDayWidget>()
            .AsNoTracking()
            .TagWith("The Party day widget on a kiosk, if its dashboard belongs to this company, for what it may show")
            .TagWithCallSite()
            .FirstOrDefaultAsync(x => x.Id == kiosk.WidgetId && x.IsActive && x.Dashboard!.IsActive && x.Dashboard.CompanyId == companyId);

        Client? client = await ctx.Clients
            .AsNoTracking()
            .TagWith("The kiosk asking for names on Party day, if it belongs to this company")
            .TagWithCallSite()
            .FirstOrDefaultAsync(x => x.Id == kiosk.ClientId && x.CompanyId == companyId);

        if (widget is null || client is null)
        {
            return (false, false);
        }

        int? only = null;

        if (widget.LocationId is null || client.LocationId is null)
        {
            List<int> locations = await ctx.Locations
                .AsNoTracking()
                .TagWith("Whether a company has only one active location, for names on Party day")
                .TagWithCallSite()
                .Where(x => x.CompanyId == companyId && x.IsActive)
                .OrderBy(x => x.Id)
                .Select(x => x.Id)
                .Take(2)
                .ToListAsync();

            only = locations is [int one] ? one : null;
        }

        return (widget.LocationId ?? only) == locationId && (client.LocationId ?? only) == locationId
            ? (widget.ShowNames, widget.ShowAllergies)
            : (false, false);
    }

    // Says nothing about who may see it: callers check that first.
    private async Task<PartyDayBoard> LoadAsync(ApplicationDbContext ctx, int locationId)
    {
        DateTime now = NowUtc;
        DateOnly today = RotaTime.Today(now);
        DateTime fromUtc = RotaTime.StartOfDayUtc(today);
        DateTime yesterdayUtc = RotaTime.StartOfDayUtc(today.AddDays(-1));
        DateTime toUtc = RotaTime.StartOfDayUtc(today.AddDays(1));

        List<PartyBooking> bookings = await ctx.PartyBookings
            .AsNoTracking()
            .TagWith("Today's parties at a location with their hosts, and yesterday's in case one is still going, for Party day")
            .TagWithCallSite()
            .Include(x => x.PartyHost)
            .Where(x => x.LocationId == locationId && x.Status == PartyBookingStatus.Booked && x.StartUtc >= yesterdayUtc && x.StartUtc < toUtc)
            .OrderBy(x => x.StartUtc)
            .ThenBy(x => x.ChildName)
            .ToListAsync();

        List<PartyDayStep> marks = await ctx.PartyDaySteps
            .AsNoTracking()
            .TagWith("What has been marked at today's parties at a location")
            .TagWithCallSite()
            .Where(x => x.IsActive && x.Day >= today.AddDays(-1) && x.PartyBooking!.LocationId == locationId)
            .ToListAsync();

        List<string> rooms = await ctx.PartyRooms
            .AsNoTracking()
            .TagWith("A location's party rooms in order, for Party day")
            .TagWithCallSite()
            .Where(x => x.LocationId == locationId && x.IsActive)
            .OrderBy(x => x.SortOrder)
            .ThenBy(x => x.Name)
            .Select(x => x.Name)
            .ToListAsync();

        PartyLocationSettings? settings = await SettingsAsync(ctx, locationId);

        List<PartyDayParty> parties = [.. bookings
            .Select(x => PartyDayRules.Describe(x, settings, marks, now))
            .Where(x => x.StartUtc >= fromUtc || PartyDayRules.IsStillOn(x, now))];

        DateTime? next = parties.Count > 0 ? null : await ctx.PartyBookings
            .AsNoTracking()
            .TagWith("When a location's next party is, for a day without any")
            .TagWithCallSite()
            .Where(x => x.LocationId == locationId && x.Status == PartyBookingStatus.Booked && x.StartUtc >= toUtc)
            .MinAsync(x => (DateTime?)x.StartUtc);

        return new PartyDayBoard(locationId, today, rooms, parties, next);
    }

    public Task<Result<PartyDayParty>> MarkAsync(LocationScope scope, Guid bookingId, PartyDayStepKind step, string actingUserId) =>
        ChangeAsync(scope, bookingId, "mark that", async (ctx, booking, party, day) =>
        {
            if (party.Step(step) is not PartyDayStepView wanted)
            {
                return "That isn't part of this party.";
            }

            if (wanted.DoneUtc is not null)
            {
                return null;
            }

            if (party.Next?.Kind != step)
            {
                return "Mark what comes before it first.";
            }

            ctx.PartyDaySteps.Add(new PartyDayStep
            {
                Id = Guid.NewGuid(),
                CompanyId = booking.CompanyId,
                PartyBookingId = booking.Id,
                Day = day,
                Step = step,
                DoneUtc = NowUtc,
                DoneByUserId = actingUserId
            });

            try
            {
                await ctx.SaveChangesAsync();
            }
            catch (DbUpdateException) when (ctx.PartyDaySteps
                .AsNoTracking()
                .TagWith("Whether somebody else marked the same step first")
                .TagWithCallSite()
                .Any(x => x.IsActive && x.PartyBookingId == booking.Id && x.Day == day && x.Step == step))
            {
                // Two people pressed it at once. It's marked, which is what both wanted.
                ctx.ChangeTracker.Clear();
            }

            return null;
        });

    public Task<Result<PartyDayParty>> UndoAsync(LocationScope scope, Guid bookingId, PartyDayStepKind step, string actingUserId) =>
        ChangeAsync(scope, bookingId, "undo that", async (ctx, booking, party, day) =>
        {
            if (party.Step(step)?.DoneUtc is null)
            {
                return null;
            }

            if (party.LastDone?.Kind != step)
            {
                return "Undo what came after it first.";
            }

            List<PartyDayStep> marks = await ctx.PartyDaySteps
                .TagWith("The mark being undone at a party")
                .TagWithCallSite()
                .Where(x => x.IsActive && x.PartyBookingId == booking.Id && x.Day == day && x.Step == step)
                .ToListAsync();

            foreach (PartyDayStep mark in marks)
            {
                mark.IsActive = false;
                mark.UndoneUtc = NowUtc;
                mark.UndoneByUserId = actingUserId;
            }

            await ctx.SaveChangesAsync();

            return null;
        });

    public Task<Result<PartyDayParty>> SetDelayAsync(LocationScope scope, Guid bookingId, int minutes, string actingUserId) =>
        ChangeAsync(scope, bookingId, "move the party", async (ctx, booking, _, _) =>
        {
            if (minutes is < 0 or > PartyDayRules.MaxDelayMinutes)
            {
                return $"A party can be moved by up to {PartyDayRules.MaxDelayMinutes / 60} hours.";
            }

            booking.DelayMinutes = minutes;
            booking.DelayStartUtc = minutes == 0 ? null : booking.StartUtc;
            booking.UpdateDate = NowUtc;
            booking.UpdateByUserId = actingUserId;
            await ctx.SaveChangesAsync();

            return null;
        });

    // Loads the party, checks it's theirs and today, makes the change, and answers with the party as it is after.
    private async Task<Result<PartyDayParty>> ChangeAsync(LocationScope scope, Guid bookingId, string action,
        Func<ApplicationDbContext, PartyBooking, PartyDayParty, DateOnly, Task<string?>> change)
    {
        try
        {
            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync();

            PartyBooking? booking = await ctx.PartyBookings
                .TagWith("The party being marked on the day, by id")
                .TagWithCallSite()
                .Include(x => x.PartyHost)
                .FirstOrDefaultAsync(x => x.Id == bookingId && x.Status == PartyBookingStatus.Booked);

            if (booking is null)
            {
                return Result<PartyDayParty>.Fail(NotFound);
            }

            if (await RefusalAsync(scope, booking.LocationId) is string refusal)
            {
                return Result<PartyDayParty>.Fail(refusal);
            }

            PartyLocationSettings? settings = await SettingsAsync(ctx, booking.LocationId);
            DateOnly day = RotaTime.LocalDate(booking.StartUtc);
            PartyDayParty before = PartyDayRules.Describe(booking, settings, await MarksAsync(ctx, booking.Id, day), NowUtc);
            DateOnly today = RotaTime.Today(NowUtc);

            if (day != today && !(day == today.AddDays(-1) && PartyDayRules.IsStillOn(before, NowUtc)))
            {
                return Result<PartyDayParty>.Fail(NotToday);
            }

            if (await change(ctx, booking, before, day) is string error)
            {
                return Result<PartyDayParty>.Fail(error);
            }

            events.Publish(booking.LocationId);

            return Result<PartyDayParty>.Ok(PartyDayRules.Describe(booking, settings, await MarksAsync(ctx, booking.Id, day), NowUtc));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to {Action} at party {PartyBookingId}", action, bookingId);

            return Result<PartyDayParty>.Fail($"Failed to {action}: {ex.Message}");
        }
    }

    private async Task<string?> RefusalAsync(LocationScope scope, int locationId) =>
        !scope.IsAdmin && scope.LocationId != locationId ? NoAccess
        : await features.IsEnabledForLocationAsync(locationId, CompanyFeature.Parties) ? null
        : SwitchedOff;

    private static Task<List<PartyDayStep>> MarksAsync(ApplicationDbContext ctx, Guid bookingId, DateOnly day) =>
        ctx.PartyDaySteps
            .AsNoTracking()
            .TagWith("What has been marked at one party today")
            .TagWithCallSite()
            .Where(x => x.IsActive && x.PartyBookingId == bookingId && x.Day == day)
            .ToListAsync();

    private static Task<PartyLocationSettings?> SettingsAsync(ApplicationDbContext ctx, int locationId) =>
        ctx.PartyLocationSettings
            .AsNoTracking()
            .TagWith("A location's usual party food time, for parties booked without one")
            .TagWithCallSite()
            .FirstOrDefaultAsync(x => x.LocationId == locationId);
}
